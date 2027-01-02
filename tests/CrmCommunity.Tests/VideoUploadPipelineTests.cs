using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.AudioVideo.Video;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CrmCommunity.Tests;

public sealed class VideoUploadPipelineTests : IDisposable
{
    private readonly string _workspaceRoot;

    public VideoUploadPipelineTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-4b-{Guid.NewGuid():N}");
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
    // Pure Unit Tests (CI-safe: zero SQL, zero ClamAV, zero FFmpeg)
    // =========================================================================

    [Fact]
    public async Task UploadAsync_PreReservationGuards_RejectNonVideoOversizedUnsupportedProfileAndInvalidProbe_4B_U1()
    {
        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));

        var ingest = new UploadIngestService(
            workspace,
            new FileSignatureInspector(),
            scanner,
            Options.Create(new WorkspaceOptions()));

        var inspector = Substitute.For<IVideoInspector>();
        inspector.InspectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(VideoInspectionResult.Failure(VideoInspectionFailureReason.NoVideoStream, "Audio-only container."));

        using var db = CreateSqliteOrInMemoryUnavailableContext();
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var registryVideoJobs = new VideoJobRegistryService(db, TimeProvider.System);

        var pipeline = new VideoUploadPipelineService(
            ingest,
            workspace,
            registry,
            registryVideoJobs,
            inspector,
            Options.Create(new VideoProcessingOptions()),
            NullLogger<VideoUploadPipelineService>.Instance);

        // 1. Non-video (PNG signature) -> RejectedNotVideo
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        await using (var ms = new MemoryStream(pngBytes))
        {
            var r = await pipeline.UploadAsync(new VideoUploadRequest(ms, "not-video.png", "mxh", "LAB00001", "c1", "LAB00001"));
            Assert.Equal(VideoUploadOutcome.RejectedNotVideo, r.Outcome);
            Assert.Null(r.JobId);
        }

        // 2. Unsupported profile -> RejectedInvalidVideo (before inspector & before SQL)
        var mp4Header = BuildFakeMp4Header(128);
        await using (var ms = new MemoryStream(mp4Header))
        {
            var r = await pipeline.UploadAsync(new VideoUploadRequest(ms, "clip.mp4", "mxh", "LAB00001", "c1", "LAB00001", ProfileIdOverride: "video-unknown-v9"));
            Assert.Equal(VideoUploadOutcome.RejectedInvalidVideo, r.Outcome);
            Assert.Contains("Unsupported video processing profile", r.Detail);
        }

        // 2b. Legacy -v1 profile ID is no longer accepted for new active uploads
        await using (var ms = new MemoryStream(mp4Header))
        {
            var r = await pipeline.UploadAsync(new VideoUploadRequest(ms, "clip.mp4", "mxh", "LAB00001", "c1", "LAB00001", ProfileIdOverride: "video-hls-h264-v1"));
            Assert.Equal(VideoUploadOutcome.RejectedInvalidVideo, r.Outcome);
            Assert.Contains("Unsupported video processing profile", r.Detail);
        }

        // 3. Invalid FFprobe inspection -> RejectedInvalidVideo before SQL, sanitized Detail (no host path / raw ffprobe stderr)
        inspector.InspectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(VideoInspectionResult.Failure(
                VideoInspectionFailureReason.InvalidOrCorrupt,
                @"ffprobe exited with code 1: C:\secret\workspace-data\uploads\source.bin: Invalid data found"));

        await using (var ms = new MemoryStream(mp4Header))
        {
            var r = await pipeline.UploadAsync(new VideoUploadRequest(ms, "corrupt.mp4", "mxh", "LAB00001", "c1", "LAB00001"));
            Assert.Equal(VideoUploadOutcome.RejectedInvalidVideo, r.Outcome);
            Assert.Equal("Video file is invalid or corrupted.", r.Detail);
            Assert.DoesNotContain("ffprobe", r.Detail!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"C:\secret", r.Detail!, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Oversized (> MaxVideoSizeBytes) -> RejectedIngest, sanitized Detail
        var tinyOpts = new VideoProcessingOptions { MaxVideoSizeBytes = 64 };
        var tinyPipeline = new VideoUploadPipelineService(
            ingest,
            workspace,
            registry,
            registryVideoJobs,
            inspector,
            Options.Create(tinyOpts),
            NullLogger<VideoUploadPipelineService>.Instance);

        await using (var ms = new MemoryStream(mp4Header))
        {
            var r = await tinyPipeline.UploadAsync(new VideoUploadRequest(ms, "too-big.mp4", "mxh", "LAB00001", "c1", "LAB00001"));
            Assert.Equal(VideoUploadOutcome.RejectedIngest, r.Outcome);
            Assert.Equal("Video file exceeds the maximum allowed size.", r.Detail);
        }

        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "uploads")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "processing")));
    }

    [Fact]
    public async Task UploadAsync_MalwareAndScannerUnavailable_SanitizeErrorsAndQuarantine_REV_4B_06()
    {
        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var mp4Header = BuildFakeMp4Header(128);
        using var db = CreateSqliteOrInMemoryUnavailableContext();
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var registryVideoJobs = new VideoJobRegistryService(db, TimeProvider.System);
        var inspector = Substitute.For<IVideoInspector>();

        // 1. Mocked scanner -> Infected: moves payload to quarantine/, Detail must NOT leak quarantine path or signature
        var infectedScanner = Substitute.For<IMalwareScanner>();
        infectedScanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Infected, SignatureName: "Eicar-Test-Signature"));

        var infectedPipeline = new VideoUploadPipelineService(
            new UploadIngestService(workspace, new FileSignatureInspector(), infectedScanner, Options.Create(new WorkspaceOptions())),
            workspace,
            registry,
            registryVideoJobs,
            inspector,
            Options.Create(new VideoProcessingOptions()),
            NullLogger<VideoUploadPipelineService>.Instance);

        await using (var ms = new MemoryStream(mp4Header))
        {
            var res = await infectedPipeline.UploadAsync(new VideoUploadRequest(ms, "infected.mp4", "mxh", "LAB00001", "c1", "LAB00001"));
            Assert.Equal(VideoUploadOutcome.RejectedIngest, res.Outcome);
            Assert.Equal("File rejected by malware scan.", res.Detail);
            Assert.DoesNotContain("quarantine", res.Detail!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Eicar", res.Detail!, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Single(Directory.GetDirectories(Path.Combine(_workspaceRoot, "quarantine")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "uploads")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "processing")));

        // 2. Mocked scanner -> Unavailable with raw SocketException: Detail must NOT leak host/port/exception
        var unavailableScanner = Substitute.For<IMalwareScanner>();
        unavailableScanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Unavailable, Detail: "SocketException: 127.0.0.1:3310 connection refused"));

        var unavailablePipeline = new VideoUploadPipelineService(
            new UploadIngestService(workspace, new FileSignatureInspector(), unavailableScanner, Options.Create(new WorkspaceOptions())),
            workspace,
            registry,
            registryVideoJobs,
            inspector,
            Options.Create(new VideoProcessingOptions()),
            NullLogger<VideoUploadPipelineService>.Instance);

        await using (var ms = new MemoryStream(mp4Header))
        {
            var res = await unavailablePipeline.UploadAsync(new VideoUploadRequest(ms, "scan-down.mp4", "mxh", "LAB00001", "c1", "LAB00001"));
            Assert.Equal(VideoUploadOutcome.RejectedIngest, res.Outcome);
            Assert.Equal("Malware scanning service is currently unavailable.", res.Detail);
            Assert.DoesNotContain("127.0.0.1", res.Detail!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SocketException", res.Detail!, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Job status error summary allowlist
        Assert.Equal("Video processing timed out.", VideoJobStatusService.SanitizeErrorSummary(ResourceJobStatus.Failed, "TranscodeTimeout: ffmpeg killed"));
        Assert.Equal("Video processing failed.", VideoJobStatusService.SanitizeErrorSummary(ResourceJobStatus.Failed, @"C:\secret\source.bin: ffmpeg stderr raw"));
        Assert.Null(VideoJobStatusService.SanitizeErrorSummary(ResourceJobStatus.Queued, "TranscodeTimeout"));
    }

    [Fact]
    public async Task UploadAsync_UnknownSqlCommitOutcome_KeepsStagedSourceWhenVerificationFails_AndCleansWhenConfirmedUncommitted_REV_4B_03()
    {
        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));

        var ingest = new UploadIngestService(
            workspace,
            new FileSignatureInspector(),
            scanner,
            Options.Create(new WorkspaceOptions()));

        var inspector = Substitute.For<IVideoInspector>();
        inspector.InspectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(CreateValidFakeInspection());

        // Broken SQL connection -> ReserveVideoOrReuseAsync throws
        using var brokenDb = CreateSqliteOrInMemoryUnavailableContext();
        var registry = new ResourceRegistryService(brokenDb, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(brokenDb, TimeProvider.System);
        var registryVideoJobs = new VideoJobRegistryService(brokenDb, TimeProvider.System);

        // Case A: probe cannot verify (throws) -> MUST KEEP staged source.bin for reconciliation
        var unknownProbePipeline = new VideoUploadPipelineService(
            ingest,
            workspace,
            registry,
            registryVideoJobs,
            inspector,
            Options.Create(new VideoProcessingOptions()),
            NullLogger<VideoUploadPipelineService>.Instance,
            jobExistsProbeOverride: (_, _) => throw new TimeoutException("SQL probe timed out"));

        var mp4Bytes = BuildFakeMp4Header(256);
        await using (var ms = new MemoryStream(mp4Bytes))
        {
            var resA = await unknownProbePipeline.UploadAsync(
                new VideoUploadRequest(ms, "unknown-outcome.mp4", "mxh", "LAB00001", "c1", "LAB00001"));

            Assert.Equal(VideoUploadOutcome.FailedReservation, resA.Outcome);
            Assert.NotNull(resA.JobId);
            var expectedStaged = workspace.ResolveWorkspacePath($"processing/{resA.JobId:N}/source.bin");
            Assert.True(File.Exists(expectedStaged), "Staged source.bin must be retained when SQL commit outcome cannot be verified.");
        }

        // Case B: probe positively confirms JobExists == false -> MUST DELETE staged source.bin
        var confirmedUncommittedPipeline = new VideoUploadPipelineService(
            ingest,
            workspace,
            registry,
            registryVideoJobs,
            inspector,
            Options.Create(new VideoProcessingOptions()),
            NullLogger<VideoUploadPipelineService>.Instance,
            jobExistsProbeOverride: (_, _) => Task.FromResult(false));

        var processingRoot = Path.Combine(_workspaceRoot, "processing");
        var beforeDirs = Directory.GetDirectories(processingRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);

        await using (var ms = new MemoryStream(mp4Bytes))
        {
            var resB = await confirmedUncommittedPipeline.UploadAsync(
                new VideoUploadRequest(ms, "confirmed-uncommitted.mp4", "mxh", "LAB00001", "c1", "LAB00001"));

            Assert.Equal(VideoUploadOutcome.FailedReservation, resB.Outcome);
            Assert.Null(resB.JobId);
        }

        var afterDirs = Directory.GetDirectories(processingRoot).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(beforeDirs, afterDirs);
    }

    [Fact]
    public void LocalWorkspaceManager_StageUploadForProcessing_CreatesSourceOnlyNoAttemptOutputs_REV_4B_04()
    {
        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var uploadId = Guid.NewGuid().ToString("N");
        var jobKey = Guid.NewGuid().ToString("N");

        var uploadPath = workspace.GetUploadSourcePath(uploadId);
        File.WriteAllBytes(uploadPath, [1, 2, 3, 4, 5]);

        var relPath = workspace.StageUploadForProcessing(uploadId, jobKey);

        Assert.Equal($"processing/{jobKey}/source.bin", relPath);
        Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "uploads", uploadId)));

        var stagedFull = workspace.ResolveWorkspacePath(relPath);
        Assert.True(File.Exists(stagedFull));
        Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", jobKey, "outputs")));
        Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", jobKey, "attempts")));

        Assert.Throws<ArgumentException>(() => workspace.ResolveWorkspacePath("../escape/source.bin"));
        Assert.Throws<ArgumentException>(() => workspace.ResolveWorkspacePath(stagedFull));
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task VideoJobStatusService_EnforcesUnitAndRequesterIsolation_MasksContextForSameUnitNonRequester_REV_4B_01()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var resourceId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Resources.Add(new Resource
        {
            Id = resourceId,
            OwnerModule = "mxh",
            OwnerScope = "LAB00001",
            ResourceType = ResourceObjectType.Videos,
            SourceHash = new string('a', 64),
            SourceSizeBytes = 1024,
            ProfileId = VideoProcessingOptions.DefaultProfileId,
            ProfileVersion = VideoProcessingOptions.DefaultProfileVersion,
            Status = ResourceStatus.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        db.ResourceJobs.Add(new ResourceJob
        {
            Id = jobId,
            ResourceId = resourceId,
            JobType = VideoUploadPipelineService.VideoJobType,
            Status = ResourceJobStatus.Failed,
            WorkspacePath = $"processing/{jobId:N}/source.bin",
            AttemptCount = 1,
            LastError = @"C:\secret\workspace-data\processing\source.bin threw System.InvalidOperationException",
            ContextId = "secret-post-99",
            ContextUnit = "LAB00001",
            FileName = "board-confidential.mp4",
            CreatedByUserId = "owner@demo.local",
            AttachmentId = Guid.NewGuid(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });

        await db.SaveChangesAsync();

        try
        {
            var registry = new ResourceRegistryService(db, TimeProvider.System);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
            var registryVideoJobs = new VideoJobRegistryService(db, TimeProvider.System);
            var statusService = new VideoJobStatusService(registryVideoJobs, new PoCResourceAccessPolicy());

            // 1. Original requester -> full safe DTO, WorkspacePath never exposed, raw path/exception masked
            var ownerRes = await statusService.GetJobStatusAsync(jobId, CreateUser("owner@demo.local"));
            Assert.Equal(DeliveryStatus.Ok, ownerRes.Status);
            Assert.Equal("secret-post-99", ownerRes.Value!.ContextId);
            Assert.Equal("board-confidential.mp4", ownerRes.Value.FileName);
            Assert.NotNull(ownerRes.Value.AttachmentId);
            Assert.Equal("Video processing failed.", ownerRes.Value.ErrorSummary);

            // 2. Same unit (LAB00001) but DIFFERENT user -> minimal processing status only
            var memberRes = await statusService.GetJobStatusAsync(jobId, CreateUser("member@demo.local"));
            Assert.Equal(DeliveryStatus.Ok, memberRes.Status);
            Assert.Equal("Failed", memberRes.Value!.Status);
            Assert.Equal(resourceId, memberRes.Value.ResourceId);
            Assert.Null(memberRes.Value.ContextId);
            Assert.Null(memberRes.Value.ContextUnit);
            Assert.Null(memberRes.Value.FileName);
            Assert.Null(memberRes.Value.AttachmentId);
            Assert.Null(memberRes.Value.ErrorSummary);
            Assert.Null(memberRes.Value.AttemptCount);

            // 3. Unauthorized unit -> Forbidden
            var outsiderRes = await statusService.GetJobStatusAsync(jobId, CreateUser("outsider@demo.local"));
            Assert.Equal(DeliveryStatus.Forbidden, outsiderRes.Status);

            // 4. Unknown job -> NotFound
            var missingRes = await statusService.GetJobStatusAsync(Guid.NewGuid(), CreateUser("owner@demo.local"));
            Assert.Equal(DeliveryStatus.NotFound, missingRes.Status);
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, [resourceId]);
        }
    }

    // =========================================================================
    // Env-Gated SQL / ClamAV / FFprobe / Kestrel Integration Tests
    // =========================================================================

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task UploadAsync_HappyPath_Vid06_CreatesAtomicResourceAndJob_ZeroAttachments_StagesSource_4B_I1()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var vid06Path = GetDatasetPath("vid06.mp4");
        var sourceSha = ComputeFileSha256(vid06Path);
        var testModule = $"mxh_4b_{Guid.NewGuid():N}"[..20];

        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var pipeline = CreateSqlPipeline(db, workspace);

        Guid? createdResourceId = null;
        try
        {
            await using var fs = File.OpenRead(vid06Path);
            var res = await pipeline.UploadAsync(new VideoUploadRequest(
                Content: fs,
                FileName: "vid06.mp4",
                OwnerModule: testModule,
                OwnerScope: "LAB00001",
                ContextId: "post-4b-01",
                ContextUnit: "LAB00001",
                CreatedByUserId: "owner@demo.local"));

            Assert.Equal(VideoUploadOutcome.QueuedNew, res.Outcome);
            Assert.NotNull(res.ResourceId);
            Assert.NotNull(res.JobId);
            Assert.Null(res.AttachmentId);
            Assert.Equal(sourceSha, res.SourceSha256);

            createdResourceId = res.ResourceId;

            var resource = await db.Resources.AsNoTracking().FirstAsync(r => r.Id == res.ResourceId);
            Assert.Equal(ResourceStatus.Pending, resource.Status);
            Assert.Equal(ResourceObjectType.Videos, resource.ResourceType);

            var job = await db.ResourceJobs.AsNoTracking().FirstAsync(j => j.Id == res.JobId);
            Assert.Equal(ResourceJobStatus.Queued, job.Status);
            Assert.Equal(VideoUploadPipelineService.VideoJobType, job.JobType);
            Assert.Equal("post-4b-01", job.ContextId);
            Assert.Equal("LAB00001", job.ContextUnit);
            Assert.Equal("vid06.mp4", job.FileName);
            Assert.Equal("owner@demo.local", job.CreatedByUserId);
            Assert.Null(job.AttachmentId);
            Assert.Equal($"processing/{res.JobId:N}/source.bin", job.WorkspacePath);

            var attachmentCount = await db.Attachments.AsNoTracking().CountAsync(a => a.ResourceId == res.ResourceId);
            Assert.Equal(0, attachmentCount);

            var stagedFull = workspace.ResolveWorkspacePath(job.WorkspacePath!);
            Assert.True(File.Exists(stagedFull));
            Assert.Equal(sourceSha, ComputeFileSha256(stagedFull));
            Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "uploads")));
            Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", $"{res.JobId:N}", "outputs")));
            Assert.False(Directory.Exists(Path.Combine(_workspaceRoot, "processing", $"{res.JobId:N}", "attempts")));
        }
        finally
        {
            if (createdResourceId.HasValue)
            {
                await CleanupSqlResourcesAsync(db, [createdResourceId.Value]);
            }
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task UploadAsync_ScopedDedup_ReadyReuse_PendingDeletionRestore_CrossScope_AndPreDedupDurationGuard_4B_I2()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var vid06Path = GetDatasetPath("vid06.mp4");
        var sourceSha = ComputeFileSha256(vid06Path);
        var testModule = $"mxh_4b_{Guid.NewGuid():N}"[..20];

        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var pipeline = CreateSqlPipeline(db, workspace);
        var trackedIds = new List<Guid>();

        try
        {
            // Seed a Ready resource in LAB00001 (isolated to testModule)
            var readyId = Guid.NewGuid();
            trackedIds.Add(readyId);
            var now = DateTimeOffset.UtcNow;
            db.Resources.Add(new Resource
            {
                Id = readyId,
                OwnerModule = testModule,
                OwnerScope = "LAB00001",
                ResourceType = ResourceObjectType.Videos,
                SourceHash = sourceSha,
                SourceSizeBytes = new FileInfo(vid06Path).Length,
                ProfileId = VideoProcessingOptions.DefaultProfileId,
                ProfileVersion = VideoProcessingOptions.DefaultProfileVersion,
                Status = ResourceStatus.Ready,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            await db.SaveChangesAsync();

            // 1. Same scope Ready -> ReusedReady + Active Attachment, 0 new Jobs, 0 staged files
            await using (var fs = File.OpenRead(vid06Path))
            {
                var reused = await pipeline.UploadAsync(new VideoUploadRequest(fs, "dup-ready.mp4", testModule, "LAB00001", "c-ready", "LAB00001", "owner@demo.local"));
                Assert.Equal(VideoUploadOutcome.ReusedReady, reused.Outcome);
                Assert.Equal(readyId, reused.ResourceId);
                Assert.NotNull(reused.AttachmentId);
                Assert.Null(reused.JobId);
            }
            Assert.Equal(0, await db.ResourceJobs.AsNoTracking().CountAsync(j => j.ResourceId == readyId));
            Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "processing")));

            // 2. PendingDeletion -> RestoredFromPendingDeletion (back to Ready) + Active Attachment, 0 new Jobs
            var trackedReady = await db.Resources.FirstAsync(r => r.Id == readyId);
            trackedReady.Status = ResourceStatus.PendingDeletion;
            await db.SaveChangesAsync();

            await using (var fs = File.OpenRead(vid06Path))
            {
                var restored = await pipeline.UploadAsync(new VideoUploadRequest(fs, "dup-restore.mp4", testModule, "LAB00001", "c-restore", "LAB00001", "owner@demo.local"));
                Assert.Equal(VideoUploadOutcome.RestoredFromPendingDeletion, restored.Outcome);
                Assert.Equal(readyId, restored.ResourceId);
                Assert.NotNull(restored.AttachmentId);
                Assert.Null(restored.JobId);
            }
            var afterRestore = await db.Resources.AsNoTracking().FirstAsync(r => r.Id == readyId);
            Assert.Equal(ResourceStatus.Ready, afterRestore.Status);

            // 3. Different scope (LAB00002) -> creates independent Pending Resource + Queued Job
            await using (var fs = File.OpenRead(vid06Path))
            {
                var cross = await pipeline.UploadAsync(new VideoUploadRequest(fs, "cross-scope.mp4", testModule, "LAB00002", "c-cross", "LAB00002", "member@demo.local"));
                Assert.Equal(VideoUploadOutcome.QueuedNew, cross.Outcome);
                Assert.NotEqual(readyId, cross.ResourceId);
                Assert.NotNull(cross.JobId);
                trackedIds.Add(cross.ResourceId!.Value);
            }

            // 4. Lowered MaxDurationSeconds (10s vs vid06 15.72s) MUST reject BEFORE dedup even when Ready exists
            var tightPipeline = CreateSqlPipeline(db, workspace, maxDurationSeconds: 10);
            await using (var fs = File.OpenRead(vid06Path))
            {
                var rejected = await tightPipeline.UploadAsync(new VideoUploadRequest(fs, "too-long.mp4", testModule, "LAB00001", "c-tight", "LAB00001", "owner@demo.local"));
                Assert.Equal(VideoUploadOutcome.RejectedInvalidVideo, rejected.Outcome);
                Assert.Null(rejected.AttachmentId);
            }
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, trackedIds);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task UploadAsync_ConcurrentDuplicateUploads_CreatesSingleResourceSingleJobSingleStagedFile_4B_I3()
    {
        await using var cleanupDb = CreateSqlDbContext();
        await cleanupDb.Database.MigrateAsync();

        var vid06Path = GetDatasetPath("vid06.mp4");
        var sourceBytes = await File.ReadAllBytesAsync(vid06Path);
        var sourceSha = ComputeFileSha256(vid06Path);
        var testModule = $"mxh_4b_{Guid.NewGuid():N}"[..20];

        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        Guid? winnerResourceId = null;

        try
        {
            var tasks = Enumerable.Range(0, 4).Select(async idx =>
            {
                await using var db = CreateSqlDbContext();
                var pipeline = CreateSqlPipeline(db, workspace);
                await using var ms = new MemoryStream(sourceBytes, writable: false);
                return await pipeline.UploadAsync(new VideoUploadRequest(
                    Content: ms,
                    FileName: $"concurrent-{idx}.mp4",
                    OwnerModule: testModule,
                    OwnerScope: "LAB00001",
                    ContextId: $"post-conc-{idx}",
                    ContextUnit: "LAB00001",
                    CreatedByUserId: idx == 0 ? "owner@demo.local" : "member@demo.local"));
            });

            var results = await Task.WhenAll(tasks);

            var queued = results.Where(r => r.Outcome == VideoUploadOutcome.QueuedNew).ToList();
            var pending = results.Where(r => r.Outcome == VideoUploadOutcome.AlreadyPending).ToList();

            Assert.Single(queued);
            Assert.Equal(3, pending.Count);

            winnerResourceId = queued[0].ResourceId;
            var winnerJobId = queued[0].JobId;
            Assert.NotNull(winnerResourceId);
            Assert.NotNull(winnerJobId);

            Assert.All(pending, p =>
            {
                Assert.Equal(winnerResourceId, p.ResourceId);
                Assert.Equal(winnerJobId, p.JobId);
                Assert.Null(p.AttachmentId);
            });

            Assert.Equal(1, await cleanupDb.Resources.AsNoTracking().CountAsync(r => r.OwnerModule == testModule && r.SourceHash == sourceSha && r.OwnerScope == "LAB00001"));
            Assert.Equal(1, await cleanupDb.ResourceJobs.AsNoTracking().CountAsync(j => j.ResourceId == winnerResourceId));
            Assert.Equal(0, await cleanupDb.Attachments.AsNoTracking().CountAsync(a => a.ResourceId == winnerResourceId));

            var stagedDirs = Directory.GetDirectories(Path.Combine(_workspaceRoot, "processing"));
            Assert.Single(stagedDirs);
            Assert.Equal($"{winnerJobId:N}", Path.GetFileName(stagedDirs[0]));
        }
        finally
        {
            if (winnerResourceId.HasValue)
            {
                await CleanupSqlResourcesAsync(cleanupDb, [winnerResourceId.Value]);
            }
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task Cleanup_ScopedTestIsolation_PreservesPreExistingResourceWithSameSourceHash_REV_4B_05()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var vid06Path = GetDatasetPath("vid06.mp4");
        var sourceSha = ComputeFileSha256(vid06Path);
        var preExistingModule = $"mxh_keep_{Guid.NewGuid():N}"[..20];
        var testModule = $"mxh_4b_{Guid.NewGuid():N}"[..20];
        var preExistingId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        db.Resources.Add(new Resource
        {
            Id = preExistingId,
            OwnerModule = preExistingModule,
            OwnerScope = "LAB00001",
            ResourceType = ResourceObjectType.Videos,
            SourceHash = sourceSha,
            SourceSizeBytes = new FileInfo(vid06Path).Length,
            ProfileId = VideoProcessingOptions.DefaultProfileId,
            ProfileVersion = VideoProcessingOptions.DefaultProfileVersion,
            Status = ResourceStatus.Ready,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();

        Guid? createdInTestId = null;
        try
        {
            var workspace = new LocalWorkspaceManager(_workspaceRoot);
            var pipeline = CreateSqlPipeline(db, workspace);

            await using var fs = File.OpenRead(vid06Path);
            var res = await pipeline.UploadAsync(new VideoUploadRequest(
                fs, "isolated.mp4", testModule, "LAB00001", "c-iso", "LAB00001", "owner@demo.local"));

            Assert.Equal(VideoUploadOutcome.QueuedNew, res.Outcome);
            createdInTestId = res.ResourceId;

            await CleanupSqlResourcesAsync(db, [createdInTestId!.Value]);
            createdInTestId = null;

            // Pre-existing resource with the exact same SourceHash must remain untouched
            Assert.True(await db.Resources.AsNoTracking().AnyAsync(r => r.Id == preExistingId));
        }
        finally
        {
            if (createdInTestId.HasValue)
            {
                await CleanupSqlResourcesAsync(db, [createdInTestId.Value]);
            }

            await CleanupSqlResourcesAsync(db, [preExistingId]);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task UploadAsync_CancellationDuringReservation_RollsBackSqlAndCleansWorkspace_REV_4B_Cancel()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var vid06Path = GetDatasetPath("vid06.mp4");
        var testModule = $"mxh_can_{Guid.NewGuid():N}"[..20];
        var workspace = new LocalWorkspaceManager(_workspaceRoot);

        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));

        var ingest = new UploadIngestService(
            workspace,
            new FileSignatureInspector(),
            scanner,
            Options.Create(new WorkspaceOptions()));

        var videoOpts = new VideoProcessingOptions
        {
            FfmpegExecutablePath = ResolveTool("ffmpeg"),
            FfprobeExecutablePath = ResolveTool("ffprobe")
        };

        using var cts = new CancellationTokenSource();
        var realInspector = new FfprobeVideoInspector(Options.Create(videoOpts));
        var cancelingInspector = Substitute.For<IVideoInspector>();
        cancelingInspector.InspectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var insp = await realInspector.InspectAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1));
                cts.Cancel(); // Cancel immediately after inspection, before SQL reservation commits
                return insp;
            });

        var pipeline = new VideoUploadPipelineService(
            ingest,
            workspace,
            new ResourceRegistryService(db, TimeProvider.System),
            new VideoJobRegistryService(db, TimeProvider.System),
            cancelingInspector,
            Options.Create(videoOpts),
            NullLogger<VideoUploadPipelineService>.Instance);

        await using var fs = File.OpenRead(vid06Path);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await pipeline.UploadAsync(new VideoUploadRequest(
                fs, "cancel.mp4", testModule, "LAB00001", "c-cancel", "LAB00001", "owner@demo.local"), cts.Token));

        Assert.Equal(0, await db.Resources.AsNoTracking().CountAsync(r => r.OwnerModule == testModule));
        Assert.Equal(0, await db.ResourceJobs.AsNoTracking().CountAsync(j => j.Resource != null && j.Resource.OwnerModule == testModule));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "uploads")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "processing")));
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_CLAMAV_TESTS", "RUN_VIDEO_TOOL_TESTS")]
    public async Task VideoEndpoints_RealKestrel_RealSql_RealClamAv_Enforces101MiBLimit_Auth_AndJobStatusMasking_4B_I4()
    {
        await using var cleanupDb = CreateSqlDbContext();
        await cleanupDb.Database.MigrateAsync();

        // Generate a unique 2-second MP4 per test run so SHA-256 never collides with existing dev data
        var uniqueVideoPath = Path.Combine(_workspaceRoot, $"kestrel-{Guid.NewGuid():N}.mp4");
        var runTag = Guid.NewGuid().ToString("N");
        await RunFfmpegHelperAsync(
            ResolveTool("ffmpeg"),
            $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=640x360:rate=24:duration=2 -f lavfi -i sine=frequency=440:duration=2 -c:v libx264 -pix_fmt yuv420p -c:a aac -metadata comment=\"{runTag}\" \"{uniqueVideoPath}\"");

        await using var factory = new RealKestrelVideoFactory(_workspaceRoot, GetSqlConnectionString());
        factory.UseKestrel(0);
        factory.StartServer();
        var server = factory.Services.GetRequiredService<IServer>();
        var baseUrl = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("Kestrel test server did not bind an address.");
        using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };

        Guid? createdResourceId = null;

        try
        {
            // 1. Happy path upload uniqueVideoPath as owner@demo.local on LAB00001 -> 202 Accepted
            Guid jobId;
            await using (var fs = File.OpenRead(uniqueVideoPath))
            using (var form = new MultipartFormDataContent())
            {
                var fileContent = new StreamContent(fs);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                form.Add(fileContent, "file", "demo-kestrel.mp4");
                form.Add(new StringContent("LAB00001"), "ownerScope");
                form.Add(new StringContent("post-kestrel-01"), "contextId");

                using var req = new HttpRequestMessage(HttpMethod.Post, "/resourcelab/videos/upload") { Content = form };
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();

                Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
                using var doc = JsonDocument.Parse(body);
                Assert.Equal("QueuedNew", doc.RootElement.GetProperty("outcome").GetString());
                createdResourceId = doc.RootElement.GetProperty("resourceId").GetGuid();
                jobId = doc.RootElement.GetProperty("jobId").GetGuid();
            }

            // 2. Job status as original requester (owner@demo.local) -> 200 full DTO (no WorkspacePath)
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/jobs/{jobId}"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.DoesNotContain("workspacePath", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("source.bin", body, StringComparison.OrdinalIgnoreCase);

                using var doc = JsonDocument.Parse(body);
                Assert.Equal("Queued", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("post-kestrel-01", doc.RootElement.GetProperty("contextId").GetString());
                Assert.Equal("demo-kestrel.mp4", doc.RootElement.GetProperty("fileName").GetString());
            }

            // 3. Job status as same-unit different user (member@demo.local) -> 200 minimal status ONLY
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/jobs/{jobId}"))
            {
                req.Headers.Add("X-Test-User", "member@demo.local");
                using var resp = await client.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

                using var doc = JsonDocument.Parse(body);
                Assert.Equal("Queued", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("contextId").ValueKind);
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("fileName").ValueKind);
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("attachmentId").ValueKind);
            }

            // 4. Job status as outsider@demo.local -> 403 Forbidden
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/jobs/{jobId}"))
            {
                req.Headers.Add("X-Test-User", "outsider@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }

            // 5. Unauthorized upload unit LAB00001 as outsider@demo.local -> 403 Forbidden
            using (var form = new MultipartFormDataContent())
            {
                form.Add(new ByteArrayContent(BuildFakeMp4Header(128)), "file", "denied.mp4");
                form.Add(new StringContent("LAB00001"), "ownerScope");
                using var req = new HttpRequestMessage(HttpMethod.Post, "/resourcelab/videos/upload") { Content = form };
                req.Headers.Add("X-Test-User", "outsider@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }

            // 6. Oversized > 101 MiB HTTP limit -> 413 / 400 (streamed dummy > 101 MiB without loading into RAM)
            using (var oversizedStream = new ZeroStream(106_000_000))
            using (var form = new MultipartFormDataContent())
            {
                var content = new StreamContent(oversizedStream);
                content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                form.Add(content, "file", "oversized.mp4");
                form.Add(new StringContent("LAB00001"), "ownerScope");
                using var req = new HttpRequestMessage(HttpMethod.Post, "/resourcelab/videos/upload") { Content = form };
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.True(resp.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest,
                    $"Expected 413 or 400 for >101 MiB upload, got {resp.StatusCode}");
            }

            // 7. Non-video payload impersonating .mp4 -> 400 Bad Request, zero SQL rows
            var fakeMp4 = Encoding.ASCII.GetBytes("not-a-valid-video-container-payload-for-4b-i4");
            var fakeSha = Convert.ToHexStringLower(SHA256.HashData(fakeMp4));
            using (var form = new MultipartFormDataContent())
            {
                form.Add(new ByteArrayContent(fakeMp4), "file", "impersonator.mp4");
                form.Add(new StringContent("LAB00001"), "ownerScope");
                using var req = new HttpRequestMessage(HttpMethod.Post, "/resourcelab/videos/upload") { Content = form };
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }
            Assert.False(await cleanupDb.Resources.AsNoTracking().AnyAsync(r => r.SourceHash == fakeSha));
        }
        finally
        {
            if (createdResourceId.HasValue)
            {
                await CleanupSqlResourcesAsync(cleanupDb, [createdResourceId.Value]);
            }
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private VideoUploadPipelineService CreateSqlPipeline(
        ResourceLabDbContext db,
        LocalWorkspaceManager workspace,
        int maxDurationSeconds = 600)
    {
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));

        var ingest = new UploadIngestService(
            workspace,
            new FileSignatureInspector(),
            scanner,
            Options.Create(new WorkspaceOptions()));

        var videoOpts = new VideoProcessingOptions
        {
            FfmpegExecutablePath = ResolveTool("ffmpeg"),
            FfprobeExecutablePath = ResolveTool("ffprobe"),
            MaxDurationSeconds = maxDurationSeconds
        };

        return new VideoUploadPipelineService(
            ingest,
            workspace,
            new ResourceRegistryService(db, TimeProvider.System),
            new VideoJobRegistryService(db, TimeProvider.System),
            new FfprobeVideoInspector(Options.Create(videoOpts)),
            Options.Create(videoOpts),
            NullLogger<VideoUploadPipelineService>.Instance);
    }

    private static ClaimsPrincipal CreateUser(string email) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, email),
            new Claim(ClaimTypes.Name, email),
            new Claim(ClaimTypes.Email, email)
        ], "Test"));

    private static VideoInspectionResult CreateValidFakeInspection() =>
        new(
            IsValid: true,
            FailureReason: VideoInspectionFailureReason.None,
            Detail: null,
            FileSizeBytes: 256,
            ContainerFormat: "mov,mp4",
            VideoCodec: "h264",
            VideoProfile: "High",
            PixelFormat: "yuv420p",
            RawWidth: 1280,
            RawHeight: 720,
            RotationDegrees: 0,
            EffectiveWidth: 1280,
            EffectiveHeight: 720,
            DurationSeconds: 10.0,
            AverageFrameRate: 30.0,
            NominalFrameRate: 30.0,
            IsVariableFrameRate: false,
            VideoBitrateBps: 1_000_000,
            OverallBitrateBps: 1_128_000,
            VideoStreamIndex: 0,
            HasAudio: true,
            AudioStreamIndex: 1,
            AudioCodec: "aac",
            AudioChannels: 2,
            AudioSampleRate: 48000,
            AudioBitrateBps: 128_000);

    private static byte[] BuildFakeMp4Header(int totalLength)
    {
        var buf = new byte[Math.Max(16, totalLength)];
        buf[4] = (byte)'f';
        buf[5] = (byte)'t';
        buf[6] = (byte)'y';
        buf[7] = (byte)'p';
        buf[8] = (byte)'i';
        buf[9] = (byte)'s';
        buf[10] = (byte)'o';
        buf[11] = (byte)'m';
        return buf;
    }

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

    private static ResourceLabDbContext CreateSqliteOrInMemoryUnavailableContext()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer("Server=127.0.0.1,1;Database=Unavailable;User Id=sa;Password=x;Connect Timeout=1;TrustServerCertificate=True;")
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

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static async Task RunFfmpegHelperAsync(string ffmpegExe, string args)
    {
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpegExe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start ffmpeg helper.");

        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg helper failed ({proc.ExitCode}): {err}");
        }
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

    private sealed class ZeroStream(long length) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= length) return 0;
            var toRead = (int)Math.Min(count, length - _pos);
            Array.Clear(buffer, offset, toRead);
            _pos += toRead;
            return toRead;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RealKestrelVideoFactory(string workspaceRoot, string sqlConnection)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = sqlConnection,
                    ["Workspace:RootPath"] = workspaceRoot,
                    ["VideoProcessing:FfmpegExecutablePath"] = ResolveTool("ffmpeg"),
                    ["VideoProcessing:FfprobeExecutablePath"] = ResolveTool("ffprobe"),
                    ["ObjectStorage:AccessKey"] = "test-key",
                    ["ObjectStorage:SecretKey"] = "test-secret",
                    ["Database:AutoMigrateAndSeed"] = "false"
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticationSchemeProvider>();
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "TestScheme";
                    options.DefaultChallengeScheme = "TestScheme";
                }).AddScheme<AuthenticationSchemeOptions, HeaderTestAuthHandler>("TestScheme", _ => { });
            });
        }
    }

    private sealed class HeaderTestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers["X-Test-User"].FirstOrDefault() ?? "owner@demo.local";
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user),
                new Claim(ClaimTypes.Name, user),
                new Claim(ClaimTypes.Email, user)
            };
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
