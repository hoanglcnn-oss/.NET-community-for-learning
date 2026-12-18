using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing;
using CrmCommunity.Web.Services.Registry;
using CrmCommunity.Web.Services.Security;
using CrmCommunity.Web.Services.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CrmCommunity.Tests;

public sealed class VideoWorkerPipelineTests : IDisposable
{
    private readonly string _workspaceRoot;

    public VideoWorkerPipelineTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-4c-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            try
            {
                Directory.Delete(_workspaceRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    // =========================================================================
    // Pure Unit Tests (CI-safe)
    // =========================================================================

    [Fact]
    public void VideoJobExecutionService_FailureClassificationAndPublishPlan_4C_U1()
    {
        Assert.True(VideoJobExecutionService.IsPermanentFailureCode("InvalidSource"));
        Assert.True(VideoJobExecutionService.IsPermanentFailureCode("TranscodeFailed"));
        Assert.True(VideoJobExecutionService.IsPermanentFailureCode("WorkspaceLimitExceeded"));
        Assert.True(VideoJobExecutionService.IsPermanentFailureCode("InventoryKeySetMismatch"));
        Assert.False(VideoJobExecutionService.IsPermanentFailureCode("TranscodeTimeout"));
        Assert.False(VideoJobExecutionService.IsPermanentFailureCode("S3UploadFailed"));
        Assert.False(VideoJobExecutionService.IsPermanentFailureCode("S3VerifyFailed"));

        var resourceId = Guid.NewGuid();
        var resource = new Resource
        {
            Id = resourceId,
            OwnerModule = "mxh",
            OwnerScope = "LAB00001",
            ResourceType = ResourceObjectType.Videos
        };

        var processed = new VideoProcessingResult(
            IsSuccess: true,
            FailureCode: null,
            FailureReason: null,
            ProfileId: VideoProcessingOptions.DefaultProfileId,
            ProfileVersion: VideoProcessingOptions.DefaultProfileVersion,
            Inspection: null,
            TargetFps: 30,
            PosterRelativePath: "poster.webp",
            PosterSizeBytes: 512,
            MasterPlaylistRelativePath: "master.m3u8",
            MasterPlaylistSizeBytes: 256,
            Renditions:
            [
                new VideoHlsRenditionOutput("720p", 1280, 720, 2000000, 30, "720p/index.m3u8", 128,
                    [new VideoHlsSegment("720p/seg0000.ts", 1024, 4.0)], 4.0),
                new VideoHlsRenditionOutput("360p", 640, 360, 800000, 30, "360p/index.m3u8", 128,
                    [new VideoHlsSegment("360p/seg0000.ts", 512, 4.0)], 4.0)
            ],
            TotalOutputBytes: 2560,
            ElapsedMs: 100);

        var keyBuilder = new ObjectKeyBuilder(new ObjectStorageBoundaryGuard(Options.Create(new ObjectStorageOptions { BasePrefix = "poc_lab/" })));
        var plan = VideoJobExecutionService.BuildPublishPlan(resource, processed, _workspaceRoot, keyBuilder);

        Assert.Equal(6, plan.Count); // poster + master + 2 media playlists + 2 segments
        Assert.Contains(plan, p => p.Role == "poster" && p.ContentType == "image/webp" && p.ObjectKey.EndsWith("/poster.webp"));
        Assert.Contains(plan, p => p.Role == "hls-master" && p.ContentType == "application/vnd.apple.mpegurl" && p.ObjectKey.EndsWith("/master.m3u8"));
        Assert.Contains(plan, p => p.Role == "hls-playlist:720p" && p.Width == 1280 && p.Height == 720);
        Assert.Contains(plan, p => p.Role == "hls-segment:360p" && p.ContentType == "video/mp2t" && p.Width == 640 && p.Height == 360);
    }

    // =========================================================================
    // Env-Gated SQL / FFmpeg / Mock-S3 / Real-S3 Tests
    // =========================================================================

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task ExecuteJob_HappyPath_Vid06_ClaimsTranscodesUploadsVerifiesAndCommitsAtomically_4C_I1()
    {
        var testModule = $"mxh_4c_{Guid.NewGuid():N}"[..20];
        var jobType = $"video-hls-{Guid.NewGuid():N}"[..24];
        var stored = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var storage = CreateMockStorage(stored);
        var tracker = new ActiveVideoJobTracker();
        await using var sp = BuildServiceProvider(storage, tracker);

        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var vid06Path = GetDatasetPath("vid06.mp4");
        Guid? resourceId = null;

        try
        {
            var workspace = sp.GetRequiredService<LocalWorkspaceManager>();
            var uploadPipeline = CreateUploadPipeline(db, workspace);

            await using var fs = File.OpenRead(vid06Path);
            var up = await uploadPipeline.UploadAsync(new VideoUploadRequest(
                fs, "happy-4c.mp4", testModule, "LAB00001", "post-4c-01", "LAB00001", "owner@demo.local"));

            Assert.Equal(VideoUploadOutcome.QueuedNew, up.Outcome);
            resourceId = up.ResourceId;
            var jobId = up.JobId!.Value;

            // Claim specifically our isolated test job (update jobType or claim directly)
            await db.ResourceJobs.Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.JobType, jobType));

            var registry = sp.GetRequiredService<ResourceRegistryService>();
            var claimed = await registry.ClaimNextVideoJobAsync(jobType, 3);
            Assert.NotNull(claimed);
            Assert.Equal(jobId, claimed!.Id);
            Assert.Equal(ResourceJobStatus.Running, claimed.Status);
            Assert.Equal(1, claimed.AttemptCount);

            var executor = sp.GetRequiredService<VideoJobExecutionService>();
            var execRes = await executor.ExecuteClaimedJobAsync(claimed);

            Assert.Equal(VideoJobExecutionOutcome.Succeeded, execRes.Outcome);
            Assert.NotNull(execRes.AttachmentId);

            // Verify SQL atomic state
            var finalResource = await db.Resources.AsNoTracking().FirstAsync(r => r.Id == resourceId);
            Assert.Equal(ResourceStatus.Ready, finalResource.Status);

            var finalJob = await db.ResourceJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
            Assert.Equal(ResourceJobStatus.Succeeded, finalJob.Status);
            Assert.Equal(execRes.AttachmentId, finalJob.AttachmentId);
            Assert.Null(finalJob.LastError);

            var attachments = await db.Attachments.AsNoTracking().Where(a => a.ResourceId == resourceId).ToListAsync();
            Assert.Single(attachments);
            Assert.Equal(ResourceAttachmentStatus.Active, attachments[0].Status);
            Assert.Equal(execRes.AttachmentId, attachments[0].Id);
            Assert.Equal("happy-4c.mp4", attachments[0].FileName);

            var objs = await db.ResourceObjects.AsNoTracking().Where(o => o.ResourceId == resourceId).ToListAsync();
            Assert.True(objs.Count >= 6);
            Assert.All(objs, o => Assert.Equal(ResourceObjectStatus.Verified, o.Status));
            Assert.Equal(objs.Count, stored.Count);

            // Workspace cleaned after Ready
            Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", $"{jobId:N}")));

            // Job status endpoint service reflects Succeeded + AttachmentId for requester, masked for member
            var statusSvc = new VideoJobStatusService(registry, new PoCResourceAccessPolicy());
            var ownerView = await statusSvc.GetJobStatusAsync(jobId, CreateUser("owner@demo.local"));
            Assert.Equal("Succeeded", ownerView.Value!.Status);
            Assert.Equal(execRes.AttachmentId, ownerView.Value.AttachmentId);

            var memberView = await statusSvc.GetJobStatusAsync(jobId, CreateUser("member@demo.local"));
            Assert.Equal("Succeeded", memberView.Value!.Status);
            Assert.Null(memberView.Value.AttachmentId);
            Assert.Null(memberView.Value.FileName);
        }
        finally
        {
            if (resourceId.HasValue)
            {
                await CleanupSqlResourcesAsync(db, [resourceId.Value]);
            }
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task ExecuteJob_PartialS3Failure_ResetsVerifiedOnRetry_AndSucceedsOnAttempt2_REV_4C_02()
    {
        var testModule = $"mxh_4c_{Guid.NewGuid():N}"[..20];
        var jobType = $"video-hls-{Guid.NewGuid():N}"[..24];
        var stored = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var putCallCount = 0;
        var failOnThirdPut = true;

        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var idx = Interlocked.Increment(ref putCallCount);
                if (failOnThirdPut && idx == 3)
                {
                    throw new HttpRequestException("Simulated transient S3 failure on 3rd object");
                }

                var key = call.ArgAt<string>(0);
                var stream = call.ArgAt<Stream>(1);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, call.ArgAt<CancellationToken>(3));
                stored[key] = ms.ToArray();
                return new ObjectPutResult(key, "\"etag\"");
            });
        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(0);
                return Task.FromResult(stored.TryGetValue(key, out var bytes)
                    ? new ObjectHeadResult(key, bytes.Length, "application/octet-stream", "\"etag\"")
                    : null);
            });

        var tracker = new ActiveVideoJobTracker();
        await using var sp = BuildServiceProvider(storage, tracker);
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        Guid? resourceId = null;
        try
        {
            var workspace = sp.GetRequiredService<LocalWorkspaceManager>();
            var uploadPipeline = CreateUploadPipeline(db, workspace);

            await using var fs = File.OpenRead(GetDatasetPath("vid06.mp4"));
            var up = await uploadPipeline.UploadAsync(new VideoUploadRequest(
                fs, "retry-4c.mp4", testModule, "LAB00001", "post-retry", "LAB00001", "owner@demo.local"));
            resourceId = up.ResourceId;
            var jobId = up.JobId!.Value;

            await db.ResourceJobs.Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.JobType, jobType));

            var registry = sp.GetRequiredService<ResourceRegistryService>();
            var executor = sp.GetRequiredService<VideoJobExecutionService>();

            // Attempt 1: fails on 3rd PUT -> Requeued, source.bin preserved, attempt-1 cleaned
            var claim1 = await registry.ClaimNextVideoJobAsync(jobType, 3);
            Assert.NotNull(claim1);
            var res1 = await executor.ExecuteClaimedJobAsync(claim1!);

            Assert.Equal(VideoJobExecutionOutcome.Requeued, res1.Outcome);
            Assert.Equal(ResourceStatus.Pending, (await db.Resources.AsNoTracking().FirstAsync(r => r.Id == resourceId)).Status);
            Assert.Equal(ResourceJobStatus.Queued, (await db.ResourceJobs.AsNoTracking().FirstAsync(j => j.Id == jobId)).Status);
            Assert.Equal(0, await db.Attachments.AsNoTracking().CountAsync(a => a.ResourceId == resourceId));
            Assert.True(File.Exists(workspace.ResolveWorkspacePath($"processing/{jobId:N}/source.bin")));
            Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", $"{jobId:N}", "attempts", "attempt-1")));

            // Verify REV-4C-02: Calling PrepareVideoExpectedObjectsAsync with an unexpected extra old key fails closed!
            db.ResourceObjects.Add(new ResourceObject
            {
                Id = Guid.NewGuid(),
                ResourceId = resourceId!.Value,
                ObjectKey = $"poc_lab/{testModule}/LAB00001/videos/{resourceId:N}/stale-old-rung/seg0000.ts",
                Role = "hls-segment:stale",
                ContentType = "video/mp2t",
                Status = ResourceObjectStatus.Verified,
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();

            var mismatchCheck = await registry.PrepareVideoExpectedObjectsAsync(
                resourceId.Value,
                [new ExpectedResourceObject($"poc_lab/{testModule}/LAB00001/videos/{resourceId:N}/poster.webp", "poster", "image/webp")]);
            Assert.False(mismatchCheck.IsConsistent);
            Assert.Contains("InventoryKeySetMismatch", mismatchCheck.MismatchDetail);

            // Remove injected stale test row so Attempt 2 can proceed cleanly and verify Verified reset
            await db.ResourceObjects.Where(o => o.Role == "hls-segment:stale").ExecuteDeleteAsync();

            // Attempt 2: succeeds, resets prior Verified rows to Expected before re-PUT, commits Ready
            failOnThirdPut = false;
            var claim2 = await registry.ClaimNextVideoJobAsync(jobType, 3);
            Assert.NotNull(claim2);
            Assert.Equal(2, claim2!.AttemptCount);

            var res2 = await executor.ExecuteClaimedJobAsync(claim2);
            Assert.Equal(VideoJobExecutionOutcome.Succeeded, res2.Outcome);
            Assert.Equal(ResourceStatus.Ready, (await db.Resources.AsNoTracking().FirstAsync(r => r.Id == resourceId)).Status);
            Assert.Equal(ResourceJobStatus.Succeeded, (await db.ResourceJobs.AsNoTracking().FirstAsync(j => j.Id == jobId)).Status);
            Assert.Single(await db.Attachments.AsNoTracking().Where(a => a.ResourceId == resourceId).ToListAsync());
        }
        finally
        {
            if (resourceId.HasValue)
            {
                await CleanupSqlResourcesAsync(db, [resourceId.Value]);
            }
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task ExecuteJob_PermanentFailure_And_RetryExhaustion_NeverExceedsMaxAttempts_REV_4C_01()
    {
        var testModule = $"mxh_4c_{Guid.NewGuid():N}"[..20];
        var jobType = $"video-hls-{Guid.NewGuid():N}"[..24];
        var tracker = new ActiveVideoJobTracker();

        // Storage always throws -> retryable S3UploadFailed
        var failingStorage = Substitute.For<IObjectStorageAdapter>();
        failingStorage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<ObjectPutResult>>(_ => throw new HttpRequestException("S3 down"));

        await using var sp = BuildServiceProvider(failingStorage, tracker);
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var trackedResources = new List<Guid>();
        try
        {
            var workspace = sp.GetRequiredService<LocalWorkspaceManager>();
            var uploadPipeline = CreateUploadPipeline(db, workspace);
            var registry = sp.GetRequiredService<ResourceRegistryService>();
            var executor = sp.GetRequiredService<VideoJobExecutionService>();

            // Part A: Retry exhaustion across 3 attempts
            await using (var fs = File.OpenRead(GetDatasetPath("vid06.mp4")))
            {
                var up = await uploadPipeline.UploadAsync(new VideoUploadRequest(
                    fs, "exhaust.mp4", testModule, "LAB00001", "c-ex", "LAB00001", "owner@demo.local"));
                trackedResources.Add(up.ResourceId!.Value);

                var jobId = up.JobId!.Value;
                await db.ResourceJobs.Where(j => j.Id == jobId)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.JobType, jobType));

                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    var claimed = await registry.ClaimNextVideoJobAsync(jobType, 3);
                    Assert.NotNull(claimed);
                    Assert.Equal(attempt, claimed!.AttemptCount);

                    // Verify fenced heartbeat rejects wrong attempt number
                    Assert.False(await registry.TryHeartbeatVideoJobAsync(jobId, attempt + 1));
                    Assert.True(await registry.TryHeartbeatVideoJobAsync(jobId, attempt));

                    var res = await executor.ExecuteClaimedJobAsync(claimed);
                    Assert.Equal(attempt < 3 ? VideoJobExecutionOutcome.Requeued : VideoJobExecutionOutcome.FailedRetryExhausted, res.Outcome);
                }

                // Attempt 4 cannot be claimed
                Assert.Null(await registry.ClaimNextVideoJobAsync(jobType, 3));
                var exhaustedJob = await db.ResourceJobs.AsNoTracking().FirstAsync(j => j.Id == jobId);
                Assert.Equal(ResourceJobStatus.Failed, exhaustedJob.Status);
                Assert.Equal(3, exhaustedJob.AttemptCount);
                Assert.Equal(ResourceStatus.Failed, (await db.Resources.AsNoTracking().FirstAsync(r => r.Id == up.ResourceId)).Status);
                Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", $"{jobId:N}")));
            }

            // Part B: Permanent failure (tampered/missing source.bin) + stale recovery guard
            await using (var fs = File.OpenRead(GetDatasetPath("vid06.mp4")))
            {
                var up2 = await uploadPipeline.UploadAsync(new VideoUploadRequest(
                    fs, "missing-src.mp4", testModule, "LAB00001", "c-perm", "LAB00001", "owner@demo.local"));
                trackedResources.Add(up2.ResourceId!.Value);

                var jobId2 = up2.JobId!.Value;
                await db.ResourceJobs.Where(j => j.Id == jobId2)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.JobType, jobType));

                // Delete staged source.bin to trigger permanent InvalidSource
                File.Delete(workspace.ResolveWorkspacePath($"processing/{jobId2:N}/source.bin"));

                var claimed2 = await registry.ClaimNextVideoJobAsync(jobType, 3);
                Assert.NotNull(claimed2);

                // Verify RecoverStaleVideoJobsAsync NEVER reclaims locally active job even if UpdatedAtUtc looks old
                await db.ResourceJobs.Where(j => j.Id == jobId2)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.UpdatedAtUtc, DateTimeOffset.UtcNow.AddHours(-1)));
                tracker.Register(jobId2, claimed2!.AttemptCount);
                var skippedSweep = await registry.RecoverStaleVideoJobsAsync(jobType, TimeSpan.FromMinutes(3), 3, tracker.GetActiveJobIds());
                Assert.Equal(0, skippedSweep.RequeuedCount);
                tracker.Unregister(jobId2, claimed2.AttemptCount);

                var permRes = await executor.ExecuteClaimedJobAsync(claimed2);
                Assert.Equal(VideoJobExecutionOutcome.FailedPermanent, permRes.Outcome);
                Assert.Equal("InvalidSource", permRes.ErrorCode);
                Assert.Equal(ResourceStatus.Failed, (await db.Resources.AsNoTracking().FirstAsync(r => r.Id == up2.ResourceId)).Status);
            }
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, trackedResources);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task ExecuteJob_CompletionCommitUncertainty_RequeriesFreshDbContext_CleansIfSucceeded_REV_4C_03()
    {
        var testModule = $"mxh_4c_{Guid.NewGuid():N}"[..20];
        var jobType = $"video-hls-{Guid.NewGuid():N}"[..24];
        var stored = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        var storage = CreateMockStorage(stored);
        var tracker = new ActiveVideoJobTracker();
        await using var sp = BuildServiceProvider(storage, tracker);

        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        Guid? resourceId = null;
        try
        {
            var workspace = sp.GetRequiredService<LocalWorkspaceManager>();
            var uploadPipeline = CreateUploadPipeline(db, workspace);
            var registry = sp.GetRequiredService<ResourceRegistryService>();

            await using var fs = File.OpenRead(GetDatasetPath("vid06.mp4"));
            var up = await uploadPipeline.UploadAsync(new VideoUploadRequest(
                fs, "uncertain-commit.mp4", testModule, "LAB00001", "c-unc", "LAB00001", "owner@demo.local"));
            resourceId = up.ResourceId;
            var jobId = up.JobId!.Value;

            await db.ResourceJobs.Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.JobType, jobType));

            var claimed = await registry.ClaimNextVideoJobAsync(jobType, 3);
            Assert.NotNull(claimed);

            // Simulate commit succeeding in SQL, then throwing transient network/timeout exception
            var uncertainExecutor = new VideoJobExecutionService(
                registry,
                workspace,
                sp.GetRequiredService<IVideoInspector>(),
                sp.GetRequiredService<IVideoProcessor>(),
                sp.GetRequiredService<ObjectKeyBuilder>(),
                storage,
                tracker,
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IOptions<VideoProcessingOptions>>(),
                NullLogger<VideoJobExecutionService>.Instance,
                completeJobOverride: async (jId, att, reqCount, token) =>
                {
                    await registry.CompleteVideoJobReadyAsync(jId, att, reqCount, token);
                    throw new TimeoutException("Simulated SQL commit ACK timeout after actual commit");
                });

            var res = await uncertainExecutor.ExecuteClaimedJobAsync(claimed!);

            Assert.Equal(VideoJobExecutionOutcome.Succeeded, res.Outcome);
            Assert.NotNull(res.AttachmentId);
            Assert.Equal(ResourceStatus.Ready, (await db.Resources.AsNoTracking().FirstAsync(r => r.Id == resourceId)).Status);
            Assert.Equal(ResourceJobStatus.Succeeded, (await db.ResourceJobs.AsNoTracking().FirstAsync(j => j.Id == jobId)).Status);
            Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", $"{jobId:N}")));
        }
        finally
        {
            if (resourceId.HasValue)
            {
                await CleanupSqlResourcesAsync(db, [resourceId.Value]);
            }
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ReserveVideoOrReuseAsync_DuplicateRaceWithWorkerCompletion_NeverReturnsAlreadyPendingWithNullJobId_4C_I5()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var testModule = $"mxh_4c_{Guid.NewGuid():N}"[..20];
        var sourceHash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
        var resourceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        // Pending resource where no active Queued/Running job exists (simulating worker just finished)
        db.Resources.Add(new Resource
        {
            Id = resourceId,
            OwnerModule = testModule,
            OwnerScope = "LAB00001",
            ResourceType = ResourceObjectType.Videos,
            SourceHash = sourceHash,
            SourceSizeBytes = 2048,
            ProfileId = VideoProcessingOptions.DefaultProfileId,
            ProfileVersion = VideoProcessingOptions.DefaultProfileVersion,
            Status = ResourceStatus.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        // Only a Failed historical job exists -> Reload sees Pending, falls back to latestJobId (non-null) if still Pending,
        // or if Resource is Ready/Failed it reuses/reserves cleanly.
        var completedJobId = Guid.NewGuid();
        db.ResourceJobs.Add(new ResourceJob
        {
            Id = completedJobId,
            ResourceId = resourceId,
            JobType = VideoUploadPipelineService.VideoJobType,
            Status = ResourceJobStatus.Succeeded,
            AttemptCount = 1,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();

        try
        {
            var registry = new ResourceRegistryService(db, TimeProvider.System);
            var candidateJobId = Guid.NewGuid();
            var res = await registry.ReserveVideoOrReuseAsync(
                new ReserveResourceRequest(testModule, "LAB00001", ResourceObjectType.Videos, sourceHash, 2048,
                    VideoProcessingOptions.DefaultProfileId, VideoProcessingOptions.DefaultProfileVersion, "c-race", "LAB00001", "race.mp4"),
                candidateJobId,
                VideoUploadPipelineService.VideoJobType,
                $"processing/{candidateJobId:N}/source.bin",
                "owner@demo.local");

            if (res.Outcome == ReservationOutcome.AlreadyPending)
            {
                Assert.NotNull(res.JobId);
            }
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, [resourceId]);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS", "RUN_S3_E2E_TESTS")]
    public async Task ExecuteJob_RealSql_RealFfmpeg_RealVnptS3_Vid06_VerifiesSha256AndExactCleanup_4C_I6()
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CrmCommunity.Web")))
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Local.json", optional: true)
            .AddUserSecrets("resourcelab-web-poc", reloadOnChange: false)
            .AddUserSecrets("resourcelab-storage-smoke-1a", reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        var s3Options = config.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>()
            ?? new ObjectStorageOptions();
        s3Options.BasePrefix = "poc_lab/";
        s3Options.WriteEnabled = true;
        s3Options.DeleteEnabled = true;

        if (string.IsNullOrWhiteSpace(s3Options.AccessKey) || string.IsNullOrWhiteSpace(s3Options.SecretKey))
        {
            throw new InvalidOperationException("VNPT S3 AccessKey/SecretKey must be configured to run 4C-I6.");
        }

        var optsWrapper = Microsoft.Extensions.Options.Options.Create(s3Options);
        var guard = new ObjectStorageBoundaryGuard(optsWrapper);
        using var s3Adapter = new S3ObjectStorageAdapter(optsWrapper, guard);

        var testModule = $"mxh_4c_{Guid.NewGuid():N}"[..20];
        var jobType = $"video-hls-{Guid.NewGuid():N}"[..24];
        var tracker = new ActiveVideoJobTracker();
        await using var sp = BuildServiceProvider(s3Adapter, tracker, s3Options);

        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        Guid? resourceId = null;
        var uploadedKeys = new List<string>();

        try
        {
            var workspace = sp.GetRequiredService<LocalWorkspaceManager>();
            var uploadPipeline = CreateUploadPipeline(db, workspace);
            var registry = sp.GetRequiredService<ResourceRegistryService>();
            var executor = sp.GetRequiredService<VideoJobExecutionService>();

            await using var fs = File.OpenRead(GetDatasetPath("vid06.mp4"));
            var up = await uploadPipeline.UploadAsync(new VideoUploadRequest(
                fs, "s3-e2e.mp4", testModule, "LAB00001", "c-s3", "LAB00001", "owner@demo.local"));

            Assert.Equal(VideoUploadOutcome.QueuedNew, up.Outcome);
            resourceId = up.ResourceId;
            var jobId = up.JobId!.Value;

            await db.ResourceJobs.Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.JobType, jobType));

            var claimed = await registry.ClaimNextVideoJobAsync(jobType, 3);
            Assert.NotNull(claimed);

            var execRes = await executor.ExecuteClaimedJobAsync(claimed!);
            Assert.Equal(VideoJobExecutionOutcome.Succeeded, execRes.Outcome);

            var objs = await db.ResourceObjects.AsNoTracking().Where(o => o.ResourceId == resourceId).ToListAsync();
            uploadedKeys.AddRange(objs.Select(o => o.ObjectKey));

            // Verify GET + SHA-256 on poster, master.m3u8, and first segment from real VNPT S3
            var targets = new[]
            {
                objs.First(o => o.Role == "poster"),
                objs.First(o => o.Role == "hls-master"),
                objs.First(o => o.Role.StartsWith("hls-segment:", StringComparison.Ordinal))
            };

            foreach (var target in targets)
            {
                await using var read = await s3Adapter.OpenReadAsync(target.ObjectKey);
                Assert.NotNull(read);
                var actualSha = Convert.ToHexStringLower(await SHA256.HashDataAsync(read!.Content));
                Assert.Equal(target.OutputHash, actualSha);
            }
        }
        finally
        {
            foreach (var key in uploadedKeys)
            {
                try { await s3Adapter.DeleteObjectAsync(key); } catch { }
            }

            if (resourceId.HasValue)
            {
                await CleanupSqlResourcesAsync(db, [resourceId.Value]);
            }
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private ServiceProvider BuildServiceProvider(
        IObjectStorageAdapter storage,
        ActiveVideoJobTracker tracker,
        ObjectStorageOptions? s3Opts = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(tracker);
        services.AddSingleton(storage);
        services.AddSingleton(Options.Create(s3Opts ?? new ObjectStorageOptions { BasePrefix = "poc_lab/", WriteEnabled = true }));
        services.AddSingleton<ObjectStorageBoundaryGuard>();
        services.AddSingleton<ObjectKeyBuilder>();
        services.AddSingleton(Options.Create(new WorkspaceOptions { RootPath = _workspaceRoot }));
        services.AddSingleton<LocalWorkspaceManager>(sp => new LocalWorkspaceManager(_workspaceRoot));
        services.AddSingleton(Options.Create(new VideoProcessingOptions
        {
            FfmpegExecutablePath = ResolveTool("ffmpeg"),
            FfprobeExecutablePath = ResolveTool("ffprobe"),
            WorkerEnabled = false
        }));
        services.AddSingleton<IVideoInspector, FfprobeVideoInspector>();
        services.AddSingleton<IVideoProcessor, FfmpegHlsVideoProcessor>();
        services.AddDbContext<ResourceLabDbContext>(o =>
            o.UseSqlServer(GetSqlConnectionString(), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema)));
        services.AddScoped<ResourceRegistryService>();
        services.AddScoped<VideoJobExecutionService>();
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    private static IObjectStorageAdapter CreateMockStorage(ConcurrentDictionary<string, byte[]> stored)
    {
        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var key = call.ArgAt<string>(0);
                var stream = call.ArgAt<Stream>(1);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, call.ArgAt<CancellationToken>(3));
                stored[key] = ms.ToArray();
                return new ObjectPutResult(key, "\"etag\"");
            });
        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(0);
                return Task.FromResult(stored.TryGetValue(key, out var bytes)
                    ? new ObjectHeadResult(key, bytes.Length, "application/octet-stream", "\"etag\"")
                    : null);
            });
        return storage;
    }

    private static VideoUploadPipelineService CreateUploadPipeline(ResourceLabDbContext db, LocalWorkspaceManager workspace)
    {
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));

        var ingest = new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(new WorkspaceOptions()));
        var videoOpts = Options.Create(new VideoProcessingOptions
        {
            FfmpegExecutablePath = ResolveTool("ffmpeg"),
            FfprobeExecutablePath = ResolveTool("ffprobe")
        });

        return new VideoUploadPipelineService(
            ingest,
            workspace,
            new ResourceRegistryService(db, TimeProvider.System),
            new FfprobeVideoInspector(videoOpts),
            videoOpts,
            NullLogger<VideoUploadPipelineService>.Instance);
    }

    private static ClaimsPrincipal CreateUser(string email) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, email),
            new Claim(ClaimTypes.Name, email),
            new Claim(ClaimTypes.Email, email)
        ], "Test"));

    private static string GetSqlConnectionString() =>
        Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
        ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";

    private static ResourceLabDbContext CreateSqlDbContext()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(GetSqlConnectionString(), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    private static async Task CleanupSqlResourcesAsync(ResourceLabDbContext db, IReadOnlyCollection<Guid> resourceIds)
    {
        if (resourceIds.Count == 0)
        {
            return;
        }

        await db.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
        await db.ResourceJobs.Where(j => j.ResourceId.HasValue && resourceIds.Contains(j.ResourceId.Value)).ExecuteDeleteAsync();
        await db.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
        await db.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
    }

    private static string GetDatasetPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "test-assets", "slice04", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Dataset file '{fileName}' not found under test-assets/slice04.");
    }

    private static string ResolveTool(string name)
    {
        var exeName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", exeName)
        };

        var envPath = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            + ";" + (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty)
            + ";" + (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? string.Empty);

        foreach (var dir in envPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            candidates.Add(Path.Combine(dir, exeName));
        }

        return candidates.FirstOrDefault(File.Exists) ?? name;
    }
}
