using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.Image;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;

namespace CrmCommunity.Tests;

public sealed class ImageDedupConcurrencySecurityTests : IDisposable
{
    private readonly string _workspaceRoot;

    public ImageDedupConcurrencySecurityTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-2c-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

    private static bool ShouldRunSql() =>
        string.Equals(Environment.GetEnvironmentVariable("RUN_SQL_TESTS"), "1", StringComparison.Ordinal);

    private static string GetSqlConnectionString() =>
        Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
        ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";

    private static ResourceLabDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(
                GetSqlConnectionString(),
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    private sealed class CountingImageProcessor(IImageProcessor inner) : IImageProcessor
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<ImageProcessingResult> ProcessAsync(string sourceFilePath, string outputDirectory, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return inner.ProcessAsync(sourceFilePath, outputDirectory, ct);
        }

        public Task<ImageProcessingResult> ProcessAsync(
            string sourceFilePath,
            string outputDirectory,
            ImageProcessingStrategy strategy,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return inner.ProcessAsync(sourceFilePath, outputDirectory, strategy, ct);
        }
    }

    private static (IObjectStorageAdapter Storage, Dictionary<string, byte[]> Stored, Func<int> PutCount) CreateMockS3()
    {
        var stored = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var gate = new object();
        var putCalls = 0;

        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                var stream = callInfo.ArgAt<Stream>(1);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);

                lock (gate)
                {
                    putCalls++;
                    stored[key] = ms.ToArray();
                }

                return new ObjectPutResult(key, "\"etag-2c\"");
            });

        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                lock (gate)
                {
                    if (!stored.TryGetValue(key, out var bytes))
                    {
                        return Task.FromResult<ObjectHeadResult?>(null);
                    }

                    return Task.FromResult<ObjectHeadResult?>(
                        new ObjectHeadResult(key, bytes.LongLength, "image/webp", "\"etag-2c\""));
                }
            });

        return (storage, stored, () => Volatile.Read(ref putCalls));
    }

    private ImageUploadPipelineService CreatePipeline(
        ResourceLabDbContext db,
        IObjectStorageAdapter storage,
        IImageProcessor? imageProcessor = null,
        IMalwareScanner? scanner = null)
    {
        var workspaceOptions = Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions
        {
            RootPath = _workspaceRoot,
            MaxImageSizeBytes = 20 * 1024 * 1024,
            MaxUploadSizeBytes = 200 * 1024 * 1024
        });
        var workspace = new LocalWorkspaceManager(_workspaceRoot);

        if (scanner is null)
        {
            scanner = Substitute.For<IMalwareScanner>();
            scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));
        }

        var ingest = new UploadIngestService(workspace, new FileSignatureInspector(), scanner, workspaceOptions);
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var imageOptions = Microsoft.Extensions.Options.Options.Create(new ImageProcessingOptions());
        var processor = imageProcessor ?? new SkiaImageProcessor(imageOptions);
        var keyBuilder = new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true));

        return new ImageUploadPipelineService(
            ingest,
            workspace,
            registry,
            registryObjectRegistry,
            processor,
            keyBuilder,
            storage,
            imageOptions,
            NullLogger<ImageUploadPipelineService>.Instance);
    }

    private static byte[] CreateSampleJpegBytes(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(32, 96, 160));
            using var paint = new SKPaint { Color = SKColors.Gold };
            canvas.DrawRect(10, 10, width / 2f, height / 2f, paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_SameHashScopeProfile_RenamedFile_ReusesReadyWithoutReencodeOrS3Put_2C_I1()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var (storage, stored, putCount) = CreateMockS3();
        var imageOptions = Microsoft.Extensions.Options.Options.Create(new ImageProcessingOptions());
        var countingProcessor = new CountingImageProcessor(new SkiaImageProcessor(imageOptions));
        var pipeline = CreatePipeline(db, storage, countingProcessor);

        var bytes = CreateSampleJpegBytes(1200, 800);
        var scope = "DEDUP-" + Guid.NewGuid().ToString("N")[..8];

        await using var s1 = new MemoryStream(bytes);
        var first = await pipeline.UploadAsync(new ImageUploadRequest(
            s1, "original.jpg", "mxh", scope, "post-1", scope));

        Assert.Equal(ImageUploadOutcome.PublishedNew, first.Outcome);
        Assert.Equal(1, countingProcessor.CallCount);
        Assert.Equal(3, putCount());

        await using var s2 = new MemoryStream(bytes);
        var second = await pipeline.UploadAsync(new ImageUploadRequest(
            s2, "renamed-copy.jpg", "mxh", scope, "post-2", scope));

        Assert.Equal(ImageUploadOutcome.ReusedReady, second.Outcome);
        Assert.Equal(first.ResourceId, second.ResourceId);
        Assert.NotNull(second.AttachmentId);
        Assert.NotEqual(first.AttachmentId, second.AttachmentId);
        Assert.Equal(1, countingProcessor.CallCount);
        Assert.Equal(3, putCount());
        Assert.Equal(3, stored.Count);

        await using var verifyDb = CreateDbContext();
        Assert.Equal(1, await verifyDb.Resources.CountAsync(r => r.Id == first.ResourceId));
        Assert.Equal(2, await verifyDb.Attachments.CountAsync(a => a.ResourceId == first.ResourceId));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "uploads")));
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_DifferentScopeOrProfile_CreatesIndependentResourcesAndObjects_2C_I2()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var (storage, stored, putCount) = CreateMockS3();
        var pipeline = CreatePipeline(db, storage);
        var bytes = CreateSampleJpegBytes(1000, 700);
        var scopeA = "ISOA-" + Guid.NewGuid().ToString("N")[..8];
        var scopeB = "ISOB-" + Guid.NewGuid().ToString("N")[..8];

        await using var s1 = new MemoryStream(bytes);
        var r1 = await pipeline.UploadAsync(new ImageUploadRequest(s1, "a.jpg", "mxh", scopeA, "p1", scopeA));

        await using var s2 = new MemoryStream(bytes);
        var r2 = await pipeline.UploadAsync(new ImageUploadRequest(s2, "a.jpg", "mxh", scopeB, "p2", scopeB));

        await using var s3 = new MemoryStream(bytes);
        var r3 = await pipeline.UploadAsync(new ImageUploadRequest(
            s3, "a.jpg", "mxh", scopeA, "p3", scopeA, ProfileIdOverride: "image-webp", ProfileVersionOverride: "2"));

        Assert.Equal(ImageUploadOutcome.PublishedNew, r1.Outcome);
        Assert.Equal(ImageUploadOutcome.PublishedNew, r2.Outcome);
        Assert.Equal(ImageUploadOutcome.PublishedNew, r3.Outcome);

        var distinctIds = new[] { r1.ResourceId, r2.ResourceId, r3.ResourceId }.Distinct().Count();
        Assert.Equal(3, distinctIds);
        Assert.Equal(9, putCount());
        Assert.Equal(9, stored.Count);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_ConcurrentSameFileScopeProfile_CreatesSingleResourceNoDuplicatePut_2C_I3()
    {
        await using (var setupDb = CreateDbContext())
        {
            await setupDb.Database.MigrateAsync();
        }

        var (storage, stored, putCount) = CreateMockS3();
        var bytes = CreateSampleJpegBytes(1200, 900);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var scope = "CONC2C-" + Guid.NewGuid().ToString("N")[..8];

        using var barrier = new Barrier(2);

        Task<ImageUploadResult> RunConcurrentAsync(string contextId) => Task.Run(async () =>
        {
            await using var db = CreateDbContext();
            var pipeline = CreatePipeline(db, storage);
            await using var ms = new MemoryStream(bytes);
            barrier.SignalAndWait();
            return await pipeline.UploadAsync(new ImageUploadRequest(
                ms, "concurrent.jpg", "mxh", scope, contextId, scope));
        });

        var results = await Task.WhenAll(RunConcurrentAsync("post-c1"), RunConcurrentAsync("post-c2"));

        Assert.Equal(1, results.Count(r => r.Outcome == ImageUploadOutcome.PublishedNew));
        Assert.Equal(1, results.Count(r =>
            r.Outcome == ImageUploadOutcome.AlreadyPending ||
            r.Outcome == ImageUploadOutcome.ReusedReady));
        Assert.Equal(results[0].ResourceId, results[1].ResourceId);
        Assert.Equal(3, putCount());
        Assert.Equal(3, stored.Count);

        await using var verifyDb = CreateDbContext();
        var resourceCount = await verifyDb.Resources.CountAsync(r =>
            r.OwnerScope == scope && r.SourceHash == expectedHash);
        Assert.Equal(1, resourceCount);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_SecurityGate_BlocksSpoofedCorruptAndEicarBeforeS3_2C_I4()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var (storage, stored, putCount) = CreateMockS3();
        var scope = "SEC2C-" + Guid.NewGuid().ToString("N")[..8];
        var cleanPipeline = CreatePipeline(db, storage);

        // 1. Spoofed .jpg (plain text & MZ executable header)
        await using var textSpoof = new MemoryStream("fake jpg content"u8.ToArray());
        var resText = await cleanPipeline.UploadAsync(new ImageUploadRequest(
            textSpoof, "spoof.jpg", "mxh", scope, "p-sec-1", scope));
        Assert.Equal(ImageUploadOutcome.RejectedIngest, resText.Outcome);

        await using var mzSpoof = new MemoryStream([0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00]);
        var resMz = await cleanPipeline.UploadAsync(new ImageUploadRequest(
            mzSpoof, "malware.jpg", "mxh", scope, "p-sec-2", scope));
        Assert.Equal(ImageUploadOutcome.RejectedIngest, resMz.Outcome);

        // 2. Corrupt JPEG (valid magic bytes, broken body) -> RejectedInvalidImage, SQL Failed, 0 attachments, 0 S3 PUT
        var corruptJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0xFF, 0x00 };
        await using var corruptStream = new MemoryStream(corruptJpeg);
        var resCorrupt = await cleanPipeline.UploadAsync(new ImageUploadRequest(
            corruptStream, "corrupt.jpg", "mxh", scope, "p-sec-3", scope));
        Assert.Equal(ImageUploadOutcome.RejectedInvalidImage, resCorrupt.Outcome);
        Assert.NotNull(resCorrupt.ResourceId);

        // 3. Infected EICAR verdict -> RejectedIngest, quarantined, 0 S3 PUT
        var infectedScanner = Substitute.For<IMalwareScanner>();
        infectedScanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Infected, "Eicar-Test-Signature"));
        var infectedPipeline = CreatePipeline(db, storage, scanner: infectedScanner);

        await using var validJpeg = new MemoryStream(CreateSampleJpegBytes(300, 200));
        var resInfected = await infectedPipeline.UploadAsync(new ImageUploadRequest(
            validJpeg, "eicar.jpg", "mxh", scope, "p-sec-4", scope));
        Assert.Equal(ImageUploadOutcome.RejectedIngest, resInfected.Outcome);
        Assert.Contains("quarantined", resInfected.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, putCount());
        Assert.Empty(stored);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "uploads")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "processing")));
        Assert.Single(Directory.GetDirectories(Path.Combine(_workspaceRoot, "quarantine")));

        await using var verifyDb = CreateDbContext();
        var corruptResEntity = await verifyDb.Resources.SingleAsync(r => r.Id == resCorrupt.ResourceId);
        Assert.Equal(ResourceStatus.Failed, corruptResEntity.Status);
        Assert.Equal(0, await verifyDb.Attachments.CountAsync(a => a.ContextUnit == scope));
    }
}
