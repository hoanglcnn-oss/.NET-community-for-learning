using System.Collections.Concurrent;
using System.Net;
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

public sealed class VideoDeliveryTests : IDisposable
{
    private readonly string _workspaceRoot;

    public VideoDeliveryTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-4d-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            try { Directory.Delete(_workspaceRoot, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // Pure Unit Tests (CI-safe)
    // =========================================================================

    [Fact]
    public void TryNormalizeHlsAssetPath_RejectsTraversalBackslashEmptyPosterAndUnsupportedExtensions_4D_U1()
    {
        Assert.True(VideoDeliveryService.TryNormalizeHlsAssetPath("master.m3u8", out var m));
        Assert.Equal("master.m3u8", m);
        Assert.True(VideoDeliveryService.TryNormalizeHlsAssetPath("720p/index.m3u8", out var idx));
        Assert.Equal("720p/index.m3u8", idx);
        Assert.True(VideoDeliveryService.TryNormalizeHlsAssetPath("360p/seg0000.ts", out var seg));
        Assert.Equal("360p/seg0000.ts", seg);

        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath(null, out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("../720p/index.m3u8", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("720p/../seg0000.ts", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath(@"720p\seg0000.ts", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("/master.m3u8", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("720p//index.m3u8", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("a/b/c.ts", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("poster.webp", out _));
        Assert.False(VideoDeliveryService.TryNormalizeHlsAssetPath("source.mp4", out _));
    }

    // =========================================================================
    // Env-Gated Integration Tests
    // =========================================================================

    [EnvFact("RUN_SQL_TESTS")]
    public async Task VideoDelivery_EnforcesAuthorizationAndTypeIsolation_ZeroStorageCallsWhenDenied_4D_I1()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var testModule = $"mxh_4d_{Guid.NewGuid():N}"[..20];
        var guard = new ObjectStorageBoundaryGuard(Options.Create(new ObjectStorageOptions { BasePrefix = "poc_lab/" }));
        var keyBuilder = new ObjectKeyBuilder(guard);

        var videoResId = Guid.NewGuid();
        var videoAttId = Guid.NewGuid();
        var pendingResId = Guid.NewGuid();
        var pendingAttId = Guid.NewGuid();
        var docResId = Guid.NewGuid();
        var docAttId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var posterKey = keyBuilder.BuildKey(testModule, "LAB00001", ResourceObjectType.Videos, videoResId.ToString("N"), "poster.webp");
        var masterKey = keyBuilder.BuildKey(testModule, "LAB00001", ResourceObjectType.Videos, videoResId.ToString("N"), "master.m3u8");
        var mediaKey = keyBuilder.BuildKey(testModule, "LAB00001", ResourceObjectType.Videos, videoResId.ToString("N"), "360p/index.m3u8");
        var segKey = keyBuilder.BuildKey(testModule, "LAB00001", ResourceObjectType.Videos, videoResId.ToString("N"), "360p/seg0000.ts");

        db.Resources.AddRange(
            new Resource
            {
                Id = videoResId, OwnerModule = testModule, OwnerScope = "LAB00001", ResourceType = ResourceObjectType.Videos,
                SourceHash = new string('a', 64), SourceSizeBytes = 1000,
                ProfileId = VideoProcessingOptions.DefaultProfileId, ProfileVersion = VideoProcessingOptions.DefaultProfileVersion,
                Status = ResourceStatus.Ready, CreatedAtUtc = now, UpdatedAtUtc = now
            },
            new Resource
            {
                Id = pendingResId, OwnerModule = testModule, OwnerScope = "LAB00001", ResourceType = ResourceObjectType.Videos,
                SourceHash = new string('b', 64), SourceSizeBytes = 1000,
                ProfileId = VideoProcessingOptions.DefaultProfileId, ProfileVersion = VideoProcessingOptions.DefaultProfileVersion,
                Status = ResourceStatus.Pending, CreatedAtUtc = now, UpdatedAtUtc = now
            },
            new Resource
            {
                Id = docResId, OwnerModule = testModule, OwnerScope = "LAB00001", ResourceType = ResourceObjectType.Documents,
                SourceHash = new string('c', 64), SourceSizeBytes = 1000,
                ProfileId = DocumentProcessingOptions.LosslessProfileId, ProfileVersion = DocumentProcessingOptions.DefaultProfileVersion,
                Status = ResourceStatus.Ready, CreatedAtUtc = now, UpdatedAtUtc = now
            });

        db.Attachments.AddRange(
            new ResourceAttachment { Id = videoAttId, ContextId = "c1", ContextUnit = "LAB00001", ResourceId = videoResId, FileName = "vid.mp4", Status = ResourceAttachmentStatus.Active, CreatedAtUtc = now, UpdatedAtUtc = now },
            new ResourceAttachment { Id = pendingAttId, ContextId = "c2", ContextUnit = "LAB00001", ResourceId = pendingResId, FileName = "pend.mp4", Status = ResourceAttachmentStatus.Active, CreatedAtUtc = now, UpdatedAtUtc = now },
            new ResourceAttachment { Id = docAttId, ContextId = "c3", ContextUnit = "LAB00001", ResourceId = docResId, FileName = "doc.pdf", Status = ResourceAttachmentStatus.Active, CreatedAtUtc = now, UpdatedAtUtc = now });

        db.ResourceObjects.AddRange(
            new ResourceObject { Id = Guid.NewGuid(), ResourceId = videoResId, ObjectKey = posterKey, Role = "poster", SizeBytes = 10, ContentType = "image/webp", Status = ResourceObjectStatus.Verified, OutputHash = new string('1', 64), CreatedAtUtc = now },
            new ResourceObject { Id = Guid.NewGuid(), ResourceId = videoResId, ObjectKey = masterKey, Role = "hls-master", SizeBytes = 20, ContentType = "application/vnd.apple.mpegurl", Status = ResourceObjectStatus.Verified, OutputHash = new string('2', 64), CreatedAtUtc = now },
            new ResourceObject { Id = Guid.NewGuid(), ResourceId = videoResId, ObjectKey = mediaKey, Role = "hls-playlist:360p", SizeBytes = 30, ContentType = "application/vnd.apple.mpegurl", Width = 640, Height = 360, Status = ResourceObjectStatus.Verified, OutputHash = new string('3', 64), CreatedAtUtc = now },
            new ResourceObject { Id = Guid.NewGuid(), ResourceId = videoResId, ObjectKey = segKey, Role = "hls-segment:360p", SizeBytes = 40, ContentType = "video/mp2t", Width = 640, Height = 360, Status = ResourceObjectStatus.Verified, OutputHash = new string('4', 64), CreatedAtUtc = now });

        await db.SaveChangesAsync();

        try
        {
            var storage = Substitute.For<IObjectStorageAdapter>();
            var svc = new VideoDeliveryService(db, storage, new PoCResourceAccessPolicy(), keyBuilder);
            var owner = CreateUser("owner@demo.local");
            var outsider = CreateUser("outsider@demo.local");

            // Authorized owner -> Ok
            Assert.Equal(DeliveryStatus.Ok, (await svc.GetVideoMetadataAsync(videoAttId, owner)).Status);
            Assert.Equal(DeliveryStatus.Ok, (await svc.ResolveAuthorizedPosterAsync(videoAttId, owner)).Status);
            Assert.Equal(DeliveryStatus.Ok, (await svc.ResolveAuthorizedHlsAssetAsync(videoAttId, "master.m3u8", owner)).Status);
            Assert.Equal(DeliveryStatus.Ok, (await svc.ResolveAuthorizedHlsAssetAsync(videoAttId, "360p/index.m3u8", owner)).Status);
            Assert.Equal(DeliveryStatus.Ok, (await svc.ResolveAuthorizedHlsAssetAsync(videoAttId, "360p/seg0000.ts", owner)).Status);

            // Unauthorized outsider -> Forbidden on EVERY endpoint
            Assert.Equal(DeliveryStatus.Forbidden, (await svc.GetVideoMetadataAsync(videoAttId, outsider)).Status);
            Assert.Equal(DeliveryStatus.Forbidden, (await svc.ResolveAuthorizedPosterAsync(videoAttId, outsider)).Status);
            Assert.Equal(DeliveryStatus.Forbidden, (await svc.ResolveAuthorizedHlsAssetAsync(videoAttId, "master.m3u8", outsider)).Status);
            Assert.Equal(DeliveryStatus.Forbidden, (await svc.ResolveAuthorizedHlsAssetAsync(videoAttId, "360p/seg0000.ts", outsider)).Status);

            // Type isolation & non-Ready isolation & poster-via-hls rejection -> NotFound
            Assert.Equal(DeliveryStatus.NotFound, (await svc.GetVideoMetadataAsync(docAttId, owner)).Status);
            Assert.Equal(DeliveryStatus.NotFound, (await svc.ResolveAuthorizedHlsAssetAsync(docAttId, "master.m3u8", owner)).Status);
            Assert.Equal(DeliveryStatus.NotFound, (await svc.ResolveAuthorizedHlsAssetAsync(pendingAttId, "master.m3u8", owner)).Status);
            Assert.Equal(DeliveryStatus.NotFound, (await svc.ResolveAuthorizedHlsAssetAsync(videoAttId, "poster.webp", owner)).Status);
            Assert.Equal(DeliveryStatus.NotFound, (await svc.ResolveAuthorizedHlsAssetAsync(videoAttId, "360p/nonexistent.ts", owner)).Status);

            // Zero S3 calls occurred during all metadata/resolution/denied checks
            await storage.DidNotReceiveWithAnyArgs().OpenReadAsync(default!, default, default);
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, [videoResId, pendingResId, docResId]);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task VideoDelivery_HeadersLengthMismatchAndStorageFailure_4D_I2()
    {
        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        var testModule = $"mxh_4d_{Guid.NewGuid():N}"[..20];
        var guard = new ObjectStorageBoundaryGuard(Options.Create(new ObjectStorageOptions { BasePrefix = "poc_lab/" }));
        var keyBuilder = new ObjectKeyBuilder(guard);

        var videoResId = Guid.NewGuid();
        var videoAttId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var segKey = keyBuilder.BuildKey(testModule, "LAB00001", ResourceObjectType.Videos, videoResId.ToString("N"), "360p/seg0000.ts");
        var masterKey = keyBuilder.BuildKey(testModule, "LAB00001", ResourceObjectType.Videos, videoResId.ToString("N"), "master.m3u8");
        var segBytes = Encoding.UTF8.GetBytes("ts-segment-bytes-12345");
        var segHash = Convert.ToHexStringLower(SHA256.HashData(segBytes));

        db.Resources.Add(new Resource
        {
            Id = videoResId, OwnerModule = testModule, OwnerScope = "LAB00001", ResourceType = ResourceObjectType.Videos,
            SourceHash = new string('d', 64), SourceSizeBytes = 1000,
            ProfileId = VideoProcessingOptions.DefaultProfileId, ProfileVersion = VideoProcessingOptions.DefaultProfileVersion,
            Status = ResourceStatus.Ready, CreatedAtUtc = now, UpdatedAtUtc = now
        });
        db.Attachments.Add(new ResourceAttachment
        {
            Id = videoAttId, ContextId = "c-hdr", ContextUnit = "LAB00001", ResourceId = videoResId,
            FileName = "hdr.mp4", Status = ResourceAttachmentStatus.Active, CreatedAtUtc = now, UpdatedAtUtc = now
        });
        db.ResourceObjects.AddRange(
            new ResourceObject { Id = Guid.NewGuid(), ResourceId = videoResId, ObjectKey = masterKey, Role = "hls-master", SizeBytes = 10, ContentType = "application/vnd.apple.mpegurl", Status = ResourceObjectStatus.Verified, OutputHash = new string('e', 64), CreatedAtUtc = now },
            new ResourceObject { Id = Guid.NewGuid(), ResourceId = videoResId, ObjectKey = segKey, Role = "hls-segment:360p", SizeBytes = segBytes.Length, ContentType = "video/mp2t", Status = ResourceObjectStatus.Verified, OutputHash = segHash, CreatedAtUtc = now });
        await db.SaveChangesAsync();

        var mode = "ok";
        var mockStorage = Substitute.For<IObjectStorageAdapter>();
        mockStorage.OpenReadAsync(Arg.Any<string>(), Arg.Any<ObjectByteRange?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (mode == "throw")
                {
                    throw new HttpRequestException("Simulated S3 outage");
                }

                if (mode == "mismatch")
                {
                    return Task.FromResult<ObjectReadResult?>(
                        new ObjectReadResult(new MemoryStream([1, 2, 3]), 3, "video/mp2t", $"\"{segHash}\"", 200));
                }

                return Task.FromResult<ObjectReadResult?>(
                    new ObjectReadResult(new MemoryStream(segBytes), segBytes.Length, "video/mp2t", $"\"{segHash}\"", 200));
            });

        try
        {
            await using var factory = new RealKestrelDeliveryFactory(GetSqlConnectionString(), mockStorage);
            factory.UseKestrel(0);
            factory.StartServer();
            var baseUrl = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 1. Happy path headers: private, no-store + nosniff + canonical ETag + video/mp2t
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{videoAttId}/hls/360p/seg0000.ts"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("video/mp2t", resp.Content.Headers.ContentType?.MediaType);
                Assert.True(resp.Headers.CacheControl?.Private);
                Assert.True(resp.Headers.CacheControl?.NoStore);
                Assert.Equal($"\"{segHash}\"", resp.Headers.ETag?.Tag);
                Assert.Equal("nosniff", resp.Headers.GetValues("X-Content-Type-Options").First());
            }

            // 2. Storage length mismatch -> 502 Bad Gateway
            mode = "mismatch";
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{videoAttId}/hls/360p/seg0000.ts"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
            }

            // 3. Storage outage -> 502 Bad Gateway
            mode = "throw";
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{videoAttId}/hls/360p/seg0000.ts"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
            }
        }
        finally
        {
            await CleanupSqlResourcesAsync(db, [videoResId]);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_VIDEO_TOOL_TESTS", "RUN_S3_E2E_TESTS")]
    public async Task VideoDelivery_RealKestrel_RealSql_RealFfmpeg_RealVnptS3_EndToEndHlsPlaybackAndExactCleanup_4D_I3()
    {
        var s3Options = LoadRealS3Options();
        var guard = new ObjectStorageBoundaryGuard(Options.Create(s3Options));
        using var s3Adapter = new S3ObjectStorageAdapter(Options.Create(s3Options), guard);

        var testModule = $"mxh_4d_{Guid.NewGuid():N}"[..20];
        var jobType = $"video-hls-{Guid.NewGuid():N}"[..24];
        var tracker = new ActiveVideoJobTracker();
        await using var sp = BuildWorkerServiceProvider(s3Adapter, tracker, s3Options);

        await using var db = CreateSqlDbContext();
        await db.Database.MigrateAsync();

        Guid? resourceId = null;

        try
        {
            // 1. Upload vid06.mp4 & run 4C worker execution to publish HLS objects to real VNPT S3
            var workspace = sp.GetRequiredService<LocalWorkspaceManager>();
            var uploadPipeline = CreateUploadPipeline(db, workspace);
            var videoJobs = sp.GetRequiredService<VideoJobRegistryService>();
            var executor = sp.GetRequiredService<VideoJobExecutionService>();

            await using var fs = File.OpenRead(GetDatasetPath("vid06.mp4"));
            var up = await uploadPipeline.UploadAsync(new VideoUploadRequest(
                fs, "e2e-4d.mp4", testModule, "LAB00001", "c-4d-e2e", "LAB00001", "owner@demo.local"));
            Assert.Equal(VideoUploadOutcome.QueuedNew, up.Outcome);
            resourceId = up.ResourceId;
            var jobId = up.JobId!.Value;

            await db.ResourceJobs.Where(j => j.Id == jobId)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.JobType, jobType));

            var claimed = await videoJobs.ClaimNextVideoJobAsync(jobType, 3);
            var execRes = await executor.ExecuteClaimedJobAsync(claimed!);
            Assert.Equal(VideoJobExecutionOutcome.Succeeded, execRes.Outcome);
            var attachmentId = execRes.AttachmentId!.Value;

            // 2. Start real Kestrel pointing at the same SQL + real VNPT S3
            await using var factory = new RealKestrelDeliveryFactory(GetSqlConnectionString(), s3Adapter, s3Options);
            factory.UseKestrel(0);
            factory.StartServer();
            var baseUrl = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 3. GET /meta
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{attachmentId}/meta"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.True(resp.Headers.CacheControl?.NoStore);
            }

            // 4. GET /poster
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{attachmentId}/poster"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("image/webp", resp.Content.Headers.ContentType?.MediaType);
                Assert.True(resp.Headers.CacheControl?.NoStore);
            }

            // 5. GET /hls/master.m3u8 -> extract first media playlist URI
            string mediaPlaylistRel;
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{attachmentId}/hls/master.m3u8"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.True(resp.Headers.CacheControl?.NoStore);
                var masterText = await resp.Content.ReadAsStringAsync();
                mediaPlaylistRel = masterText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .First(l => !l.StartsWith('#')).Trim();
            }

            // 6. GET /hls/{rung}/index.m3u8 -> extract first segment URI
            var rungFolder = mediaPlaylistRel.Split('/')[0];
            string firstSegRel;
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{attachmentId}/hls/{mediaPlaylistRel}"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.True(resp.Headers.CacheControl?.NoStore);
                var mediaText = await resp.Content.ReadAsStringAsync();
                var segFile = mediaText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .First(l => !l.StartsWith('#')).Trim();
                firstSegRel = $"{rungFolder}/{segFile}";
            }

            // 7. GET /hls/{rung}/seg0000.ts -> verify SHA-256 against SQL ResourceObject + private, no-store
            var expectedSegHash = await db.ResourceObjects.AsNoTracking()
                .Where(o => o.ResourceId == resourceId && o.ObjectKey.EndsWith("/" + firstSegRel))
                .Select(o => o.OutputHash)
                .FirstAsync();

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{attachmentId}/hls/{firstSegRel}"))
            {
                req.Headers.Add("X-Test-User", "owner@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.True(resp.Headers.CacheControl?.NoStore);
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                Assert.Equal(expectedSegHash, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            }

            // 8. Unauthorized outsider on exact segment URL -> 403 Forbidden
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/videos/{attachmentId}/hls/{firstSegRel}"))
            {
                req.Headers.Add("X-Test-User", "outsider@demo.local");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }
        }
        finally
        {
            if (resourceId.HasValue)
            {
                await using var cleanupDb = CreateSqlDbContext();
                var keysToDelete = await cleanupDb.ResourceObjects
                    .AsNoTracking()
                    .Where(o => o.ResourceId == resourceId.Value)
                    .Select(o => o.ObjectKey)
                    .ToListAsync();

                var cleanupErrors = new List<string>();
                foreach (var key in keysToDelete)
                {
                    try
                    {
                        await s3Adapter.DeleteObjectAsync(key);
                        var headAfter = await s3Adapter.HeadObjectAsync(key);
                        if (headAfter is not null)
                        {
                            cleanupErrors.Add($"HEAD not null after DELETE for '{key}'.");
                        }
                    }
                    catch (Exception ex)
                    {
                        cleanupErrors.Add($"Delete/HEAD failed for '{key}': {ex.Message}");
                    }
                }

                if (cleanupErrors.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"S3 cleanup incomplete for resource {resourceId.Value}; retaining SQL inventory. Errors: {string.Join(" | ", cleanupErrors)}");
                }

                await CleanupSqlResourcesAsync(cleanupDb, [resourceId.Value]);
            }
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static ObjectStorageOptions LoadRealS3Options()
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
            throw new InvalidOperationException("VNPT S3 AccessKey/SecretKey must be configured to run 4D-I3.");
        }

        return s3Options;
    }

    private ServiceProvider BuildWorkerServiceProvider(
        IObjectStorageAdapter storage,
        ActiveVideoJobTracker tracker,
        ObjectStorageOptions s3Opts)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(tracker);
        services.AddSingleton(storage);
        services.AddSingleton(Options.Create(s3Opts));
        services.AddSingleton<ObjectStorageBoundaryGuard>();
        services.AddSingleton<ObjectKeyBuilder>();
        services.AddSingleton(Options.Create(new WorkspaceOptions { RootPath = _workspaceRoot }));
        services.AddSingleton<LocalWorkspaceManager>(_ => new LocalWorkspaceManager(_workspaceRoot));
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
        services.AddScoped<ResourceObjectRegistryService>();
        services.AddScoped<VideoJobRegistryService>();
        services.AddScoped<VideoJobExecutionService>();
        services.AddLogging();
        return services.BuildServiceProvider();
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
            new VideoJobRegistryService(db, TimeProvider.System),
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

    private sealed class RealKestrelDeliveryFactory(
        string sqlConnection,
        IObjectStorageAdapter storage,
        ObjectStorageOptions? s3Opts = null)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = sqlConnection,
                    ["ObjectStorage:AccessKey"] = s3Opts?.AccessKey ?? "test-key",
                    ["ObjectStorage:SecretKey"] = s3Opts?.SecretKey ?? "test-secret",
                    ["ObjectStorage:BasePrefix"] = s3Opts?.BasePrefix ?? "poc_lab/",
                    ["VideoProcessing:WorkerEnabled"] = "false",
                    ["Database:AutoMigrateAndSeed"] = "false"
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IObjectStorageAdapter>();
                services.AddSingleton(storage);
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
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
