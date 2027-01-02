using System.Security.Claims;
using System.Diagnostics;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Features.ResourceLab;
using CrmCommunity.Web.Services.Lifecycle;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Security;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using CrmCommunity.Web.Services.Processing.AudioVideo.Transcription;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit.Abstractions;

namespace CrmCommunity.Tests;

public sealed class AudioIntegrationHardeningTests
{
    private readonly ITestOutputHelper _output;

    public AudioIntegrationHardeningTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task UploadAudio_RequiresAntiforgeryAttributeAndSanitizesMalwareDetails()
    {
        var method = typeof(ResourceLabAudioController).GetMethod(nameof(ResourceLabAudioController.UploadAudio));
        Assert.NotNull(method);
        Assert.Contains(method!.GetCustomAttributes(inherit: true), attribute => attribute is ValidateAntiForgeryTokenAttribute);

        var workspaceRoot = Path.Combine(Path.GetTempPath(), "audio-r1-sec-" + Guid.NewGuid().ToString("N"));
        try
        {
            var workspace = new LocalWorkspaceManager(workspaceRoot);
            var scanner = Substitute.For<IMalwareScanner>();
            scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new MalwareScanResult(
                    MalwareScanVerdict.Infected, "PrivateSignature", "quarantine path: C:\\private\\quarantine\\sample")));
            var pipeline = new AudioUploadPipelineService(
                new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(new WorkspaceOptions())),
                workspace,
                null!,
                null!,
                null!,
                new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true)),
                null!,
                Options.Create(new AudioProcessingOptions()),
                Options.Create(new WorkspaceOptions()),
                null!,
                NullLogger<AudioUploadPipelineService>.Instance);

            var controller = CreateUploadController(pipeline);
            var unauthorizedContext = new DefaultHttpContext { User = User("outsider@demo.local") };
            controller.ControllerContext = new ControllerContext { HttpContext = unauthorizedContext };
            var unauthorized = await controller.UploadAudio(
                UploadFile(), "LAB00001", "audio-security", ct: CancellationToken.None);
            Assert.Equal(StatusCodes.Status403Forbidden, ((StatusCodeResult)unauthorized).StatusCode);
            await scanner.DidNotReceive().ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

            controller = CreateUploadController(pipeline);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = User("member@demo.local") }
            };
            var rejected = await controller.UploadAudio(
                UploadFile(), "LAB00001", "audio-security", ct: CancellationToken.None);
            var body = Assert.IsType<ObjectResult>(rejected).Value!;
            var serialized = System.Text.Json.JsonSerializer.Serialize(body);
            Assert.DoesNotContain("PrivateSignature", serialized);
            Assert.DoesNotContain("quarantine", serialized, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("could not be accepted", serialized, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [Fact]
    public async Task VideoExtraction_AcceptsAboveOrdinaryAudioLimitWhileAudioModeRejectsIt_06D_X_SizeLimit()
    {
        const int aboveAudioLimitBytes = 25 * 1024 * 1024 + 1;
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "audio-x-size-" + Guid.NewGuid().ToString("N"));
        try
        {
            var workspaceOptions = new WorkspaceOptions();
            var audioOptions = new AudioProcessingOptions();
            Assert.Equal(25 * 1024 * 1024, audioOptions.MaxInputSizeBytes);
            Assert.True(aboveAudioLimitBytes <= audioOptions.MaxVideoExtractionInputSizeBytes);
            var workspace = new LocalWorkspaceManager(workspaceRoot);
            var scanner = Substitute.For<IMalwareScanner>();
            scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean)));
            var processor = Substitute.For<IAudioProcessor>();
            processor.InspectAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), AudioInputMode.VideoExtraction, Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var size = call.ArgAt<long>(2);
                    return Task.FromResult(new AudioPreparedInspection(
                        AudioInspectionResult.Failure(AudioInspectionFailureReason.InvalidOrCorrupt, "test stops before FFmpeg", size),
                        call.ArgAt<string>(1),
                        size,
                        DateTimeOffset.UtcNow.AddMinutes(1),
                        AudioInputMode.VideoExtraction));
                });
            var pipeline = new AudioUploadPipelineService(
                new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(workspaceOptions)),
                workspace,
                null!,
                null!,
                processor,
                new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true)),
                null!,
                Options.Create(audioOptions),
                Options.Create(workspaceOptions),
                null!,
                NullLogger<AudioUploadPipelineService>.Instance);

            var videoBytes = new byte[aboveAudioLimitBytes];
            "ftypisom"u8.CopyTo(videoBytes.AsSpan(4));
            var extracted = await pipeline.UploadAsync(new AudioUploadRequest(
                new MemoryStream(videoBytes), "above-audio-limit.mp4", "mxh", "LAB00001", "audio-x-size", "LAB00001",
                InputMode: AudioInputMode.VideoExtraction));
            Assert.Equal(AudioUploadOutcome.RejectedInvalidAudio, extracted.Outcome);
            Assert.Equal(aboveAudioLimitBytes, extracted.SourceSizeBytes);
            await processor.Received(1).InspectAsync(
                Arg.Any<string>(), Arg.Any<string>(), aboveAudioLimitBytes, AudioInputMode.VideoExtraction, Arg.Any<CancellationToken>());

            var audioBytes = new byte[aboveAudioLimitBytes];
            "ID3"u8.CopyTo(audioBytes);
            var audioResult = await pipeline.UploadAsync(new AudioUploadRequest(
                new MemoryStream(audioBytes), "above-audio-limit.mp3", "mxh", "LAB00001", "audio-x-size", "LAB00001"));
            Assert.Equal(AudioUploadOutcome.RejectedIngest, audioResult.Outcome);
            await processor.DidNotReceive().InspectAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    private static string GetIsolatedConnectionString()
    {
        var source = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        var builder = new SqlConnectionStringBuilder(source)
        {
            InitialCatalog = $"ResourceLabDb_AudioR1_{Guid.NewGuid():N}"
        };
        return builder.ConnectionString;
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task AudioPipeline_PublishesMetadataBeforeReady_AndCompensatesPutFailureForRetry()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "audio-r1-" + Guid.NewGuid().ToString("N"));
        var storage = Substitute.For<IObjectStorageAdapter>();
        try
        {
            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                await db.Database.MigrateAsync();
                var workspace = new LocalWorkspaceManager(workspaceRoot);
                var scanner = Substitute.For<IMalwareScanner>();
                scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean)));
                var processor = Substitute.For<IAudioProcessor>();
                var inspection = new AudioInspectionResult(
                    true, AudioInspectionFailureReason.None, null, 16, "matroska,webm",
                    AudioInputFamily.WebmOpus, "opus", 0, 1, 1, 48000, 2.0, true, 48, 64000, false);
                processor.InspectAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(new AudioPreparedInspection(
                        inspection, call.ArgAt<string>(1), call.ArgAt<long>(2), DateTimeOffset.UtcNow.AddMinutes(1))));
                processor.ProcessAsync(
                        Arg.Any<string>(), Arg.Any<string>(), Arg.Any<AudioPreparedInspection>(), Arg.Any<CancellationToken>())
                    .Returns(async call =>
                    {
                        var output = Path.Combine(call.ArgAt<string>(1), FfmpegAudioProcessor.OutputFileName);
                        await File.WriteAllBytesAsync(output, "canonical-audio"u8.ToArray());
                        return new AudioProcessingResult(
                            true, null, null, AudioProcessingOptions.DefaultProfileId,
                            AudioProcessingOptions.DefaultProfileVersion, inspection, AudioProcessingStrategy.Transcode,
                            output, "webm", "opus", 1, 48000, 2.0, 15, 1,
                            new AudioWaveform(2.0, [0.1f, 0.5f]));
                    });

                storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new ObjectPutResult("key", "etag")));
                // The storage adapter's HEAD must mirror the uploaded bytes; use a known canonical length.
                storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult<ObjectHeadResult?>(new ObjectHeadResult(call.ArgAt<string>(0), 15, "audio/webm", "etag")));

                var registry = new ResourceRegistryService(db, TimeProvider.System);
                var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
                var pipeline = new AudioUploadPipelineService(
                    new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(new WorkspaceOptions())),
                    workspace,
                    registry,
                    registryObjectRegistry,
                    processor,
                    new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true)),
                    storage,
                    Options.Create(new AudioProcessingOptions()),
                    Options.Create(new WorkspaceOptions()),
                    new AudioTranscriptionRequestService(
                        db,
                        registry,
                        new PoCResourceAccessPolicy(),
                        Options.Create(new AudioTranscriptionOptions()),
                        TimeProvider.System),
                    NullLogger<AudioUploadPipelineService>.Instance);

                var result = await pipeline.UploadAsync(new AudioUploadRequest(
                    new MemoryStream([0x1A, 0x45, 0xDF, 0xA3, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]),
                    "published.webm", "mxh", "LAB00001", "audio-r1-publish", "LAB00001"));
                Assert.Equal(AudioUploadOutcome.PublishedNew, result.Outcome);
                Assert.NotNull(result.AttachmentId);

                var persisted = await db.ResourceObjects.AsNoTracking()
                    .Include(o => o.Resource)
                    .SingleAsync(o => o.ResourceId == result.ResourceId);
                Assert.Equal(ResourceStatus.Ready, persisted.Resource.Status);
                Assert.Equal(2.0, persisted.DurationSeconds);
                Assert.True(AudioObjectMetadata.TryParse(persisted.AudioMetadataJson, out var metadata, out _));
                Assert.Equal("opus", metadata!.Codec);

                var lifecycle = new ResourceLifecycleService(
                    db,
                    new ResourceRegistryService(db, TimeProvider.System),
                    Options.Create(new LifecycleOptions()),
                    TimeProvider.System);
                Assert.Equal(AttachmentMutationOutcome.SoftDeleted,
                    (await lifecycle.SoftDeleteAttachmentAsync(result.AttachmentId!.Value)).Outcome);
                var softDeletedMetadata = await db.ResourceObjects.AsNoTracking()
                    .SingleAsync(o => o.ResourceId == result.ResourceId);
                Assert.Equal(2.0, softDeletedMetadata.DurationSeconds);
                Assert.NotNull(softDeletedMetadata.AudioMetadataJson);
                Assert.Equal(AttachmentMutationOutcome.Restored,
                    (await lifecycle.RestoreAttachmentAsync(result.AttachmentId.Value)).Outcome);
                var restoredMetadata = await db.ResourceObjects.AsNoTracking()
                    .SingleAsync(o => o.ResourceId == result.ResourceId);
                Assert.Equal(2.0, restoredMetadata.DurationSeconds);
                Assert.NotNull(restoredMetadata.AudioMetadataJson);

                var failingStorage = Substitute.For<IObjectStorageAdapter>();
                failingStorage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ => Task.FromException<ObjectPutResult>(new IOException("internal storage diagnostic")));
                var retryPipeline = new AudioUploadPipelineService(
                    new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(new WorkspaceOptions())),
                    workspace,
                    registry,
                    registryObjectRegistry,
                    processor,
                    new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true)),
                    failingStorage,
                    Options.Create(new AudioProcessingOptions()),
                    Options.Create(new WorkspaceOptions()),
                    new AudioTranscriptionRequestService(
                        db,
                        registry,
                        new PoCResourceAccessPolicy(),
                        Options.Create(new AudioTranscriptionOptions()),
                        TimeProvider.System),
                    NullLogger<AudioUploadPipelineService>.Instance);
                var failed = await retryPipeline.UploadAsync(new AudioUploadRequest(
                    new MemoryStream([0x1A, 0x45, 0xDF, 0xA3, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]),
                    "failed.webm", "mxh", "LAB00001", "audio-r1-failure", "LAB00001"));
                Assert.Equal(AudioUploadOutcome.FailedStorageOrPublish, failed.Outcome);
                Assert.Equal("Audio publication failed.", failed.Detail);
                var failedResource = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == failed.ResourceId);
                Assert.Equal(ResourceStatus.Failed, failedResource.Status);
                Assert.Equal(ResourceObjectStatus.Expected, (await db.ResourceObjects.AsNoTracking()
                    .SingleAsync(o => o.ResourceId == failed.ResourceId)).Status);

                await using var retryDb = new ResourceLabDbContext(dbOptions);
                var recoveredStorage = Substitute.For<IObjectStorageAdapter>();
                recoveredStorage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(new ObjectPutResult("retry-key", "retry-etag")));
                recoveredStorage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult<ObjectHeadResult?>(
                        new ObjectHeadResult(call.ArgAt<string>(0), 15, "audio/webm", "retry-etag")));
                var retryRegistry = new ResourceRegistryService(retryDb, TimeProvider.System);
                var retryRegistryObjectRegistry = new ResourceObjectRegistryService(retryDb, TimeProvider.System);
                var actualRetry = new AudioUploadPipelineService(
                    new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(new WorkspaceOptions())),
                    workspace,
                    retryRegistry,
                    retryRegistryObjectRegistry,
                    processor,
                    new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true)),
                    recoveredStorage,
                    Options.Create(new AudioProcessingOptions()),
                    Options.Create(new WorkspaceOptions()),
                    new AudioTranscriptionRequestService(
                        retryDb,
                        retryRegistry,
                        new PoCResourceAccessPolicy(),
                        Options.Create(new AudioTranscriptionOptions()),
                        TimeProvider.System),
                    NullLogger<AudioUploadPipelineService>.Instance);
                var retryResult = await actualRetry.UploadAsync(new AudioUploadRequest(
                    new MemoryStream([0x1A, 0x45, 0xDF, 0xA3, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]),
                    "retry.webm", "mxh", "LAB00001", "audio-r1-failure", "LAB00001"));
                Assert.Equal(AudioUploadOutcome.PublishedNew, retryResult.Outcome);
                Assert.NotEqual(failed.ResourceId, retryResult.ResourceId);
                Assert.Equal(ResourceStatus.Ready,
                    (await retryDb.Resources.AsNoTracking().SingleAsync(r => r.Id == retryResult.ResourceId)).Status);
            }
        }
        finally
        {
            await using var cleanup = new ResourceLabDbContext(dbOptions);
            await cleanup.Database.EnsureDeletedAsync();
            if (Directory.Exists(workspaceRoot)) Directory.Delete(workspaceRoot, recursive: true);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task VideoExtraction_PublishesOneCanonicalAudioAndDeduplicatesOnlyWithinScope_06D_X()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        var workDir = Path.Combine(Path.GetTempPath(), "audio-x-sql-" + Guid.NewGuid().ToString("N"));
        var workspaceRoot = Path.Combine(workDir, "workspace");
        Directory.CreateDirectory(workDir);
        var sourcePath = Path.Combine(workDir, "source.mp4");
        var outputPath = Path.Combine(workDir, "canonical.webm");
        try
        {
            await RunProcessAsync("ffmpeg",
                $"-y -hide_banner -loglevel error -f lavfi -i color=c=blue:s=320x240:r=24:d=3 -f lavfi -i sine=frequency=550:duration=3 -map 0:v -map 1:a -c:v mpeg4 -c:a aac -shortest \"{sourcePath}\"");
            var sourceBytes = await File.ReadAllBytesAsync(sourcePath);
            var workspace = new LocalWorkspaceManager(workspaceRoot);
            var workspaceOptions = new WorkspaceOptions();
            var audioOptions = new AudioProcessingOptions();
            var scanner = Substitute.For<IMalwareScanner>();
            scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean)));
            var inspector = new FfprobeAudioInspector(Options.Create(audioOptions));
            using var processor = new FfmpegAudioProcessor(Options.Create(audioOptions), inspector);
            var stored = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var key = call.ArgAt<string>(0);
                    await using var input = call.ArgAt<Stream>(1);
                    using var output = new MemoryStream();
                    await input.CopyToAsync(output);
                    stored.Add(key, output.ToArray());
                    return new ObjectPutResult(key, "etag");
                });
            storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var key = call.ArgAt<string>(0);
                    return Task.FromResult<ObjectHeadResult?>(stored.TryGetValue(key, out var bytes)
                        ? new ObjectHeadResult(key, bytes.Length, "audio/webm", "etag")
                        : null);
                });

            async Task<AudioUploadResult> UploadAsync(string scope, byte[]? payload = null, CancellationToken token = default)
            {
                await using var db = new ResourceLabDbContext(dbOptions);
                var registry = new ResourceRegistryService(db, TimeProvider.System);
                var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
                var pipeline = new AudioUploadPipelineService(
                    new UploadIngestService(workspace, new FileSignatureInspector(), scanner, Options.Create(workspaceOptions)),
                    workspace,
                    registry,
                    registryObjectRegistry,
                    processor,
                    new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true)),
                    storage,
                    Options.Create(audioOptions),
                    Options.Create(workspaceOptions),
                    new AudioTranscriptionRequestService(
                        db,
                        registry,
                        new PoCResourceAccessPolicy(),
                        Options.Create(new AudioTranscriptionOptions()),
                        TimeProvider.System),
                    NullLogger<AudioUploadPipelineService>.Instance);
                return await pipeline.UploadAsync(new AudioUploadRequest(
                    new MemoryStream(payload ?? sourceBytes), "source.mp4", "mxh", scope, "video-audio-x", scope,
                    InputMode: AudioInputMode.VideoExtraction), token);
            }

            await using (var db = new ResourceLabDbContext(dbOptions))
                await db.Database.MigrateAsync();
            var first = await UploadAsync("LAB00001");
            Assert.Equal(AudioUploadOutcome.PublishedNew, first.Outcome);
            Assert.Equal(sourceBytes.LongLength, first.SourceSizeBytes);
            Assert.NotNull(first.CanonicalObject);
            Assert.Equal(first.CanonicalObject!.SizeBytes, stored[first.CanonicalObject.ObjectKey].LongLength);
            Assert.Single(stored);
            await File.WriteAllBytesAsync(outputPath, stored[first.CanonicalObject.ObjectKey]);
            var outputInspection = await inspector.InspectAsync(outputPath);
            Assert.True(outputInspection.IsValid, outputInspection.Detail);
            Assert.Equal("opus", outputInspection.Codec);
            Assert.Equal(1, outputInspection.AudioStreamCount);
            Assert.Empty(Directory.EnumerateFiles(workspaceRoot, "*", SearchOption.AllDirectories));

            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    UploadAsync("LAB00001", sourceBytes, canceled.Token));
            }
            Assert.Empty(Directory.EnumerateFiles(workspaceRoot, "*", SearchOption.AllDirectories));

            var reused = await UploadAsync("LAB00001");
            Assert.Equal(AudioUploadOutcome.ReusedReady, reused.Outcome);
            Assert.Equal(first.ResourceId, reused.ResourceId);
            Assert.Single(stored);
            var crossScope = await UploadAsync("LAB00002");
            Assert.Equal(AudioUploadOutcome.PublishedNew, crossScope.Outcome);
            Assert.NotEqual(first.ResourceId, crossScope.ResourceId);
            Assert.Equal(2, stored.Count);
            _output.WriteLine($"06D-X SQL fake-storage fixture: source video={sourceBytes.LongLength} B; canonical audio={first.CanonicalObject.SizeBytes} B; extraction ratio={(double)first.CanonicalObject.SizeBytes / sourceBytes.LongLength:P2}; objects={stored.Count}");
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    private static async Task RunProcessAsync(string executable, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{executable} exited {process.ExitCode}: {error}");
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task MarkReadyRollback_DetachesFailedAttachmentAndCompensatesOnlyDatabasePendingState()
    {
        var conn = GetIsolatedConnectionString();
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        var interceptedOptions = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .AddInterceptors(new RejectAttachmentSaveInterceptor())
            .Options;
        try
        {
            Guid resourceId;
            await using (var seedDb = new ResourceLabDbContext(options))
            {
                await seedDb.Database.MigrateAsync();
                var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
                var registryObjectRegistry = new ResourceObjectRegistryService(seedDb, TimeProvider.System);
                var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                    "mxh", "LAB00001", ResourceObjectType.Audios, new string('c', 64), 10,
                    AudioProcessingOptions.DefaultProfileId, "1", "rollback", "LAB00001", "rollback.webm"));
                resourceId = reserve.ResourceId;
                const string key = "poc_lab/mxh/LAB00001/audios/rollback/audio.webm";
                await registryObjectRegistry.RecordExpectedObjectsAsync(resourceId, [
                    new ExpectedResourceObject(key, "canonical", "audio/webm", true)
                ]);
                await registryObjectRegistry.MarkObjectStoredAsync(resourceId, key, 10, new string('d', 64));
                await registryObjectRegistry.MarkAudioObjectVerifiedAsync(resourceId, key, 2, new AudioObjectMetadata("opus", 1, 48000));
            }

            await using (var failedDb = new ResourceLabDbContext(interceptedOptions))
            {
                var registry = new ResourceRegistryService(failedDb, TimeProvider.System);
                var registryObjectRegistry = new ResourceObjectRegistryService(failedDb, TimeProvider.System);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    registry.MarkReadyAsync(resourceId, "rollback", "LAB00001", "rollback.webm"));
                Assert.DoesNotContain(failedDb.ChangeTracker.Entries<ResourceAttachment>(),
                    entry => entry.State == EntityState.Added);
                Assert.Equal(ResourceStatus.Pending, (await failedDb.Resources.SingleAsync(r => r.Id == resourceId)).Status);
                Assert.True(await registry.MarkFailedIfStillPendingAsync(resourceId));
                Assert.Equal(ResourceStatus.Failed, (await failedDb.Resources.SingleAsync(r => r.Id == resourceId)).Status);
            }

            await using var verifyDb = new ResourceLabDbContext(options);
            Assert.Equal(ResourceStatus.Failed, (await verifyDb.Resources.SingleAsync(r => r.Id == resourceId)).Status);
            Assert.Empty(await verifyDb.Attachments.Where(a => a.ResourceId == resourceId).ToListAsync());
        }
        finally
        {
            await using var cleanup = new ResourceLabDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task TerminalGarbageCollection_ClearsAudioMetadataAfterPhysicalDeleteFinalizes()
    {
        var conn = GetIsolatedConnectionString();
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        try
        {
            Guid resourceId;
            await using (var db = new ResourceLabDbContext(options))
            {
                await db.Database.MigrateAsync();
                var registry = new ResourceRegistryService(db, TimeProvider.System);
                var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
                var attachmentId = await SeedReadyAudioAsync(registry, registryObjectRegistry);
                resourceId = await db.Attachments.Where(a => a.Id == attachmentId)
                    .Select(a => a.ResourceId).SingleAsync();
                var lifecycleOptions = Options.Create(new LifecycleOptions
                {
                    RecoveryPeriod = TimeSpan.Zero,
                    PhysicalDeleteEnabled = true
                });
                var lifecycle = new ResourceLifecycleService(db, registry, lifecycleOptions, TimeProvider.System);
                Assert.Equal(AttachmentMutationOutcome.Released,
                    (await lifecycle.SoftDeleteAttachmentAsync(attachmentId)).Outcome);

                var storage = Substitute.For<IObjectStorageAdapter>();
                storage.DeleteObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult(new ObjectDeleteResult(call.ArgAt<string>(0), 204, "marker")));
                var boundary = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true, deleteEnabled: true);
                var gc = new ResourceGarbageCollectionService(
                    db,
                    registry,
                    storage,
                    boundary,
                    new ObjectKeyBuilder(boundary),
                    new ActiveGcResourceTracker(),
                    lifecycleOptions,
                    TimeProvider.System,
                    NullLogger<ResourceGarbageCollectionService>.Instance);

                var report = await gc.RunGarbageCollectionAsync(1);
                Assert.Equal(1, report.CompletedCount);
                var deletedObject = await db.ResourceObjects.AsNoTracking().SingleAsync(o => o.ResourceId == resourceId);
                Assert.Equal(ResourceObjectStatus.Deleted, deletedObject.Status);
                Assert.Null(deletedObject.DurationSeconds);
                Assert.Null(deletedObject.AudioMetadataJson);
            }
        }
        finally
        {
            await using var cleanup = new ResourceLabDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task AudioReservation_DeduplicatesWithinScopeSeparatesScopesAndHandlesPendingRestore()
    {
        var conn = GetIsolatedConnectionString();
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        try
        {
            await using (var db = new ResourceLabDbContext(options))
            {
                await db.Database.MigrateAsync();
                var registry = new ResourceRegistryService(db, TimeProvider.System);
                var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
                var attachmentId = await SeedReadyAudioAsync(registry, registryObjectRegistry);
                var resourceId = await db.Attachments.Where(a => a.Id == attachmentId)
                    .Select(a => a.ResourceId).SingleAsync();

                var sameScope = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                    "mxh", "LAB00001", ResourceObjectType.Audios, new string('a', 64), 1000,
                    AudioProcessingOptions.DefaultProfileId, "1", "retry", "LAB00001", "retry.webm"));
                Assert.Equal(ReservationOutcome.ReusedReady, sameScope.Outcome);
                Assert.Equal(resourceId, sameScope.ResourceId);

                var crossScope = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                    "mxh", "LAB00002", ResourceObjectType.Audios, new string('a', 64), 1000,
                    AudioProcessingOptions.DefaultProfileId, "1", "other", "LAB00002", "other.webm"));
                Assert.Equal(ReservationOutcome.ReservedNew, crossScope.Outcome);
                Assert.NotEqual(resourceId, crossScope.ResourceId);

                var pendingRequest = new ReserveResourceRequest(
                    "mxh", "LAB00001", ResourceObjectType.Audios, new string('e', 64), 1000,
                    AudioProcessingOptions.DefaultProfileId, "1", "pending", "LAB00001", "pending.webm");
                var pending = await registry.ReserveOrReuseAsync(pendingRequest);
                Assert.Equal(ReservationOutcome.ReservedNew, pending.Outcome);
                Assert.Equal(ReservationOutcome.AlreadyPending,
                    (await registry.ReserveOrReuseAsync(pendingRequest)).Outcome);

                var lifecycle = new ResourceLifecycleService(
                    db,
                    registry,
                    Options.Create(new LifecycleOptions { RecoveryPeriod = TimeSpan.Zero }),
                    TimeProvider.System);
                Assert.Equal(AttachmentMutationOutcome.Released,
                    (await lifecycle.SoftDeleteAttachmentAsync(attachmentId)).Outcome);
                Assert.Equal(AttachmentMutationOutcome.Released,
                    (await lifecycle.SoftDeleteAttachmentAsync(sameScope.AttachmentId!.Value)).Outcome);
            }

            await using (var retryDb = new ResourceLabDbContext(options))
            {
                var restored = await new ResourceRegistryService(retryDb, TimeProvider.System)
                    .ReserveOrReuseAsync(new ReserveResourceRequest(
                        "mxh", "LAB00001", ResourceObjectType.Audios, new string('a', 64), 1000,
                        AudioProcessingOptions.DefaultProfileId, "1", "restored", "LAB00001", "restored.webm"));
                Assert.Equal(ReservationOutcome.RestoredFromPendingDeletion, restored.Outcome);
                Assert.NotNull(restored.AttachmentId);
            }
        }
        finally
        {
            await using var cleanup = new ResourceLabDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task AudioContentController_ValidatesStorageStatusRangeAndLength_AndDisposesRejectedStreams()
    {
        var conn = GetIsolatedConnectionString();
        var dbOptions = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        var storage = Substitute.For<IObjectStorageAdapter>();
        Guid attachmentId;
        try
        {
            await using (var db = new ResourceLabDbContext(dbOptions))
            {
                await db.Database.MigrateAsync();
                attachmentId = await SeedReadyAudioAsync(
                    new ResourceRegistryService(db, TimeProvider.System),
                    new ResourceObjectRegistryService(db, TimeProvider.System));
            }

            async Task<(IActionResult Result, SpyStream Stream, int Status)> InvokeAsync(
                string? range, int status, string? contentRange, int length, string userName = "member@demo.local")
            {
                var stream = new SpyStream(new byte[Math.Max(length, 0)]);
                storage.OpenReadAsync(Arg.Any<string>(), Arg.Any<ObjectByteRange?>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<ObjectReadResult?>(new ObjectReadResult(
                        stream, length, "audio/webm", "\"audio-etag\"", status, contentRange: contentRange)));

                await using var db = new ResourceLabDbContext(dbOptions);
                var delivery = new AudioDeliveryService(db, storage, new PoCResourceAccessPolicy());
                var controller = CreateController(delivery);
                var context = new DefaultHttpContext();
                context.User = User(userName);
                if (range is not null) context.Request.Headers.Range = range;
                controller.ControllerContext = new ControllerContext { HttpContext = context };

                var result = await controller.GetAudioContent(attachmentId, ct: CancellationToken.None);
                return (result, stream, context.Response.StatusCode);
            }

            // Explicit whole-object Range is still a Range request: storage must answer 206.
            var rejected200 = await InvokeAsync("bytes=0-999", StatusCodes.Status200OK, null, 1000);
            Assert.IsType<ObjectResult>(rejected200.Result);
            Assert.Equal(StatusCodes.Status502BadGateway, ((ObjectResult)rejected200.Result).StatusCode);
            Assert.True(rejected200.Stream.WasDisposed);

            var wrongRange = await InvokeAsync("bytes=10-19", StatusCodes.Status206PartialContent, "bytes 11-20/1000", 10);
            Assert.Equal(StatusCodes.Status502BadGateway, ((ObjectResult)wrongRange.Result).StatusCode);
            Assert.True(wrongRange.Stream.WasDisposed);

            var wrongLength = await InvokeAsync("bytes=10-19", StatusCodes.Status206PartialContent, "bytes 10-19/1000", 9);
            Assert.Equal(StatusCodes.Status502BadGateway, ((ObjectResult)wrongLength.Result).StatusCode);
            Assert.True(wrongLength.Stream.WasDisposed);

            var validPartial = await InvokeAsync("bytes=10-19", StatusCodes.Status206PartialContent, "bytes 10-19/1000", 10);
            Assert.IsType<FileStreamResult>(validPartial.Result);
            Assert.Equal(StatusCodes.Status206PartialContent, validPartial.Status);

            var validFull = await InvokeAsync(null, StatusCodes.Status200OK, null, 1000);
            Assert.IsType<FileStreamResult>(validFull.Result);
            Assert.Equal(StatusCodes.Status200OK, validFull.Status);
            Assert.False(validFull.Stream.WasDisposed);

            storage.ClearReceivedCalls();
            var unsatisfiable = await InvokeAsync("bytes=1000-", StatusCodes.Status200OK, null, 0);
            Assert.IsType<StatusCodeResult>(unsatisfiable.Result);
            Assert.Equal(StatusCodes.Status416RangeNotSatisfiable, ((StatusCodeResult)unsatisfiable.Result).StatusCode);
            await storage.DidNotReceive().OpenReadAsync(Arg.Any<string>(), Arg.Any<ObjectByteRange?>(), Arg.Any<CancellationToken>());

            storage.ClearReceivedCalls();
            var denied = await InvokeAsync(null, StatusCodes.Status200OK, null, 1000, "outsider@demo.local");
            Assert.Equal(StatusCodes.Status403Forbidden, ((StatusCodeResult)denied.Result).StatusCode);
            await storage.DidNotReceive().OpenReadAsync(Arg.Any<string>(), Arg.Any<ObjectByteRange?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await using var cleanup = new ResourceLabDbContext(dbOptions);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    private static ResourceLabAudioController CreateController(AudioDeliveryService audioDelivery) => new(
        null!, audioDelivery,
        new PoCResourceAccessPolicy(),
        NullLogger<ResourceLabAudioController>.Instance);

    private static ResourceLabAudioController CreateUploadController(AudioUploadPipelineService audioUpload) => new(
        audioUpload, null!,
        new PoCResourceAccessPolicy(),
        NullLogger<ResourceLabAudioController>.Instance);

    private static IFormFile UploadFile()
    {
        var bytes = new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0, 0, 0, 0 };
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "sample.webm");
    }

    private static ClaimsPrincipal User(string email) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, email)], "Test"));

    private static async Task<Guid> SeedReadyAudioAsync(
        ResourceRegistryService registry,
        ResourceObjectRegistryService registryObjectRegistry)
    {
        var hash = new string('a', 64);
        var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", "LAB00001", ResourceObjectType.Audios, hash, 1000,
            AudioProcessingOptions.DefaultProfileId, AudioProcessingOptions.DefaultProfileVersion,
            "audio-r1-test", "LAB00001", "tone.webm"));
        var key = $"poc_lab/mxh/LAB00001/audios/{reserve.ResourceId:N}/audio.webm";
        await registryObjectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [
            new ExpectedResourceObject(key, "canonical", "audio/webm", true)
        ]);
        await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, key, 1000, new string('b', 64));
        await registryObjectRegistry.MarkAudioObjectVerifiedAsync(
            reserve.ResourceId, key, 3.5, new AudioObjectMetadata("opus", 1, 48000, [0.1f, 0.5f]));
        return await registry.MarkReadyAsync(reserve.ResourceId, "audio-r1-test", "LAB00001", "tone.webm");
    }

    private sealed class SpyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool WasDisposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync()
        {
            WasDisposed = true;
            return base.DisposeAsync();
        }
    }

    private sealed class RejectAttachmentSaveInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<ResourceAttachment>()
                .Any(entry => entry.State == EntityState.Added) == true)
            {
                throw new InvalidOperationException("Synthetic attachment transaction failure.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
