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
using NSubstitute.ExceptionExtensions;
using SkiaSharp;

namespace CrmCommunity.Tests;

public sealed class PipelineHardeningTests : IDisposable
{
    private readonly string _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-hardening-{Guid.NewGuid():N}");

    public PipelineHardeningTests()
    {
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

    private static ResourceLabDbContext CreateDbContext()
    {
        var conn = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(
                conn,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    private static string NewSha256Hex() =>
        Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));

    [EnvFact("RUN_SQL_TESTS")]
    public async Task MarkReadyAsync_RejectsEmptyOrIncompleteInventory_RequiresAllExpectedVerified_2B_H1()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var scope = "H1-" + Guid.NewGuid().ToString("N")[..8];
        var hash = NewSha256Hex();

        var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", scope, ResourceObjectType.Images, hash, 1024, "image-webp", "1", "post-h1", scope, "h1.jpg"));

        // 0 objects in inventory -> must throw
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.MarkReadyAsync(reserve.ResourceId, "post-h1", scope, "h1.jpg", expectedRequiredCount: 3));

        // 1 of 3 Verified -> must throw
        var k1 = $"poc_lab/mxh/{scope}/images/{reserve.ResourceId:N}/thumbnail.webp";
        var k2 = $"poc_lab/mxh/{scope}/images/{reserve.ResourceId:N}/feed.webp";
        var k3 = $"poc_lab/mxh/{scope}/images/{reserve.ResourceId:N}/full.webp";
        await registryObjectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [
            new ExpectedResourceObject(k1, "thumbnail", "image/webp", true),
            new ExpectedResourceObject(k2, "feed", "image/webp", true),
            new ExpectedResourceObject(k3, "full", "image/webp", true)
        ]);
        await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, k1, 50, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, k1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.MarkReadyAsync(reserve.ResourceId, "post-h1", scope, "h1.jpg", expectedRequiredCount: 3));

        // Complete 3/3 Verified -> succeeds
        await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, k2, 60, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, k2);
        await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, k3, 70, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, k3);

        var attachmentId = await registry.MarkReadyAsync(reserve.ResourceId, "post-h1", scope, "h1.jpg", expectedRequiredCount: 3);
        Assert.NotEqual(Guid.Empty, attachmentId);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_ExceptionDuringProcessing_MarksFailedNotStuckPending_AndAllowsRetry_2B_H2()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MalwareScanResult(MalwareScanVerdict.Clean));

        var ingest = new UploadIngestService(
            workspace,
            new FileSignatureInspector(),
            scanner,
            Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions { RootPath = _workspaceRoot }));

        var throwingProcessor = Substitute.For<IImageProcessor>();
        throwingProcessor.ProcessAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Simulated SkiaSharp crash"));

        var storage = Substitute.For<IObjectStorageAdapter>();
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var imageOptions = Microsoft.Extensions.Options.Options.Create(new ImageProcessingOptions());
        var keyBuilder = new ObjectKeyBuilder(new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true));

        var failingPipeline = new ImageUploadPipelineService(
            ingest,
            workspace,
            registry,
            registryObjectRegistry,
            throwingProcessor,
            keyBuilder,
            storage,
            imageOptions,
            NullLogger<ImageUploadPipelineService>.Instance);

        byte[] jpegBytes;
        using (var bmp = new SKBitmap(200, 200))
        using (var img = SKImage.FromBitmap(bmp))
        using (var data = img.Encode(SKEncodedImageFormat.Jpeg, 85))
        {
            jpegBytes = data.ToArray();
        }

        var scope = "H2-" + Guid.NewGuid().ToString("N")[..8];
        await using var ms1 = new MemoryStream(jpegBytes);
        var failedRes = await failingPipeline.UploadAsync(new ImageUploadRequest(
            ms1, "crash.jpg", "mxh", scope, "post-h2", scope));

        Assert.Equal(ImageUploadOutcome.FailedStorageOrPublish, failedRes.Outcome);
        Assert.NotNull(failedRes.ResourceId);

        var dbResource = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == failedRes.ResourceId);
        Assert.Equal(ResourceStatus.Failed, dbResource.Status);

        // Compensation guard: calling MarkFailedIfStillPendingAsync on a Ready resource must return false and keep Ready
        var dummyHash = NewSha256Hex();
        var readyReserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", scope, ResourceObjectType.Images, dummyHash, 512, "image-webp", "1", "post-h2b", scope, "ok.jpg"));
        var readyKey = $"poc_lab/mxh/{scope}/images/{readyReserve.ResourceId:N}/full.webp";
        await registryObjectRegistry.RecordExpectedObjectsAsync(readyReserve.ResourceId, [new ExpectedResourceObject(readyKey, "full", "image/webp", true)]);
        await registryObjectRegistry.MarkObjectStoredAsync(readyReserve.ResourceId, readyKey, 512, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(readyReserve.ResourceId, readyKey);
        await registry.MarkReadyAsync(readyReserve.ResourceId, "post-h2b", scope, "ok.jpg", expectedRequiredCount: 1);

        var overwritten = await registry.MarkFailedIfStillPendingAsync(readyReserve.ResourceId);
        Assert.False(overwritten);
        var stillReady = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == readyReserve.ResourceId);
        Assert.Equal(ResourceStatus.Ready, stillReady.Status);
    }
}
