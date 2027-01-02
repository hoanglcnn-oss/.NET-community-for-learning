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

public sealed class ImageAdaptiveIntegrationTests : IDisposable
{
    private readonly string _workspaceRoot;

    public ImageAdaptiveIntegrationTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-2g-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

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

    [EnvFact("RUN_SQL_TESTS")]
    public async Task AdaptivePipeline_1And2And3PhysicalObjects_RecordsExactCoverageDimensionsAndNoDuplicatePut_2G_C()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var scope = "ADAPT-" + Guid.NewGuid().ToString("N")[..8];
        var putKeys = new List<string>();
        var storage = CreateMockStorage(putKeys);
        var pipeline = CreatePipeline(db, storage);

        try
        {
            // 1 physical object (72x72 PNG)
            var tinyPng = CreateSampleBytes(72, 72, SKEncodedImageFormat.Png, withAlpha: true);
            await using (var ms1 = new MemoryStream(tinyPng))
            {
                var r1 = await pipeline.UploadAsync(new ImageUploadRequest(
                    ms1, "tiny.png", "mxh", scope, "post-1", scope,
                    ProfileIdOverride: ImageProcessingOptions.AdaptiveProfileId));
                Assert.Equal(ImageUploadOutcome.PublishedNew, r1.Outcome);
                Assert.Single(r1.Variants);
                Assert.Equal(ImageRoleFlagsExtensions.All, r1.Variants[0].CoveredRoles);
                Assert.Single(putKeys);
            }

            // 2 physical objects (800x600 PNG)
            var midPng = CreateSampleBytes(800, 600, SKEncodedImageFormat.Png, withAlpha: true);
            await using (var ms2 = new MemoryStream(midPng))
            {
                var r2 = await pipeline.UploadAsync(new ImageUploadRequest(
                    ms2, "mid.png", "mxh", scope, "post-2", scope,
                    ProfileIdOverride: ImageProcessingOptions.AdaptiveProfileId));
                Assert.Equal(ImageUploadOutcome.PublishedNew, r2.Outcome);
                Assert.Equal(2, r2.Variants.Count);
                Assert.Equal(3, putKeys.Count); // 1 + 2 = 3 total PUTs
            }

            // 3 physical objects (3000x2000 JPEG)
            var bigJpg = CreateSampleBytes(3000, 2000, SKEncodedImageFormat.Jpeg, withAlpha: false);
            await using (var ms3 = new MemoryStream(bigJpg))
            {
                var r3 = await pipeline.UploadAsync(new ImageUploadRequest(
                    ms3, "big.jpg", "mxh", scope, "post-3", scope,
                    ProfileIdOverride: ImageProcessingOptions.AdaptiveProfileId));
                Assert.Equal(ImageUploadOutcome.PublishedNew, r3.Outcome);
                Assert.Equal(3, r3.Variants.Count);
                Assert.Equal(6, putKeys.Count); // 1 + 2 + 3 = 6 total PUTs
            }

            await using var verifyDb = CreateDbContext();
            var dbObjects = await verifyDb.ResourceObjects
                .Where(o => o.Resource.OwnerScope == scope)
                .ToListAsync();
            Assert.Equal(6, dbObjects.Count);
            Assert.All(dbObjects, o =>
            {
                Assert.Equal(ResourceObjectStatus.Verified, o.Status);
                Assert.NotNull(o.ImageRoles);
                Assert.True(o.Width > 0 && o.Height > 0);
            });
        }
        finally
        {
            await CleanupScopeAsync(db, scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task MarkReadyAsync_RejectsIncompleteOverlappingInvalidFlagsAndZeroDimensions_2G_C()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var scope = "INV-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            // Case 1: Incomplete coverage (Thumbnail + Feed, missing Full)
            var rIncomplete = await ReserveVerifiedAdaptive(registry, registryObjectRegistry, scope, [
                ("k1", "thumbnail", ImageRoleFlags.Thumbnail, 320, 240),
                ("k2", "feed", ImageRoleFlags.Feed, 800, 600)
            ]);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                registry.MarkReadyAsync(rIncomplete, "c1", scope, "a.png", expectedRequiredCount: 2));

            // Case 2: Overlapping flags (Thumbnail|Feed + Feed|Full -> OR=7, but Feed covered twice!)
            var rOverlap = await ReserveVerifiedAdaptive(registry, registryObjectRegistry, scope, [
                ("k1", "feed", ImageRoleFlags.Thumbnail | ImageRoleFlags.Feed, 320, 240),
                ("k2", "full", ImageRoleFlags.Feed | ImageRoleFlags.Full, 800, 600)
            ]);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                registry.MarkReadyAsync(rOverlap, "c2", scope, "b.png", expectedRequiredCount: 2));

            // Case 3: Invalid flags bit (8)
            var rInvalidFlag = await ReserveVerifiedAdaptive(registry, registryObjectRegistry, scope, [
                ("k1", "full", ImageRoleFlagsExtensions.All | (ImageRoleFlags)8, 320, 240)
            ]);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                registry.MarkReadyAsync(rInvalidFlag, "c3", scope, "c.png", expectedRequiredCount: 1));

            // Case 4: Zero width/height
            var rZeroDim = await ReserveVerifiedAdaptive(registry, registryObjectRegistry, scope, [
                ("k1", "full", ImageRoleFlagsExtensions.All, 0, 240)
            ]);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                registry.MarkReadyAsync(rZeroDim, "c4", scope, "d.png", expectedRequiredCount: 1));

            // Case 5: Legacy Fixed (ImageRoles == null, Width == null) still succeeds cleanly
            var hashLegacy = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
            var resLegacy = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                "mxh", scope, ResourceObjectType.Images, hashLegacy, 100,
                ImageProcessingOptions.FixedProfileId, "1", "c5", scope, "legacy.jpg"));
            var outHash = Convert.ToHexStringLower(SHA256.HashData("ok"u8.ToArray()));
            await registryObjectRegistry.RecordExpectedObjectsAsync(resLegacy.ResourceId, [
                new ExpectedResourceObject($"poc_lab/mxh/{scope}/images/{resLegacy.ResourceId:N}/thumbnail.webp", "thumbnail", "image/webp", true),
                new ExpectedResourceObject($"poc_lab/mxh/{scope}/images/{resLegacy.ResourceId:N}/feed.webp", "feed", "image/webp", true),
                new ExpectedResourceObject($"poc_lab/mxh/{scope}/images/{resLegacy.ResourceId:N}/full.webp", "full", "image/webp", true)
            ]);
            foreach (var role in new[] { "thumbnail", "feed", "full" })
            {
                var key = $"poc_lab/mxh/{scope}/images/{resLegacy.ResourceId:N}/{role}.webp";
                await registryObjectRegistry.MarkObjectStoredAsync(resLegacy.ResourceId, key, 10, outHash);
                await registryObjectRegistry.MarkObjectVerifiedAsync(resLegacy.ResourceId, key);
            }
            var legacyAtt = await registry.MarkReadyAsync(resLegacy.ResourceId, "c5", scope, "legacy.jpg", expectedRequiredCount: 3);
            Assert.NotEqual(Guid.Empty, legacyAtt);
        }
        finally
        {
            await CleanupScopeAsync(db, scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task AdaptivePipeline_ScopedDedup_FixedAdaptiveIsolation_AndConcurrency_2G_C()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var scopeA = "ADA-" + Guid.NewGuid().ToString("N")[..6];
        var scopeB = "ADB-" + Guid.NewGuid().ToString("N")[..6];
        var putKeys = new List<string>();
        var storage = CreateMockStorage(putKeys);
        var pipeline = CreatePipeline(db, storage);
        var imgBytes = CreateSampleBytes(600, 400, SKEncodedImageFormat.Png, withAlpha: true);

        try
        {
            // Adaptive upload 1
            await using var s1 = new MemoryStream(imgBytes);
            var r1 = await pipeline.UploadAsync(new ImageUploadRequest(
                s1, "a1.png", "mxh", scopeA, "c1", scopeA,
                ProfileIdOverride: ImageProcessingOptions.AdaptiveProfileId));
            Assert.Equal(ImageUploadOutcome.PublishedNew, r1.Outcome);
            var putsAfterFirst = putKeys.Count;
            Assert.Equal(2, putsAfterFirst);

            // Adaptive upload 2 (same bytes, same scope, renamed) -> ReusedReady, 0 new PUTs
            await using var s2 = new MemoryStream(imgBytes);
            var r2 = await pipeline.UploadAsync(new ImageUploadRequest(
                s2, "a1-renamed.png", "mxh", scopeA, "c2", scopeA,
                ProfileIdOverride: ImageProcessingOptions.AdaptiveProfileId));
            Assert.Equal(ImageUploadOutcome.ReusedReady, r2.Outcome);
            Assert.Equal(r1.ResourceId, r2.ResourceId);
            Assert.NotEqual(r1.AttachmentId, r2.AttachmentId);
            Assert.Equal(putsAfterFirst, putKeys.Count);

            // Fixed profile on same bytes & scopeA -> separate Resource (profile isolation)
            await using var s3 = new MemoryStream(imgBytes);
            var rFixed = await pipeline.UploadAsync(new ImageUploadRequest(
                s3, "a1-fixed.png", "mxh", scopeA, "c3", scopeA,
                ProfileIdOverride: ImageProcessingOptions.FixedProfileId));
            Assert.Equal(ImageUploadOutcome.PublishedNew, rFixed.Outcome);
            Assert.NotEqual(r1.ResourceId, rFixed.ResourceId);
            Assert.Equal(3, rFixed.Variants.Count);

            // Adaptive upload in scopeB -> separate Resource (scope isolation)
            await using var s4 = new MemoryStream(imgBytes);
            var rScopeB = await pipeline.UploadAsync(new ImageUploadRequest(
                s4, "a1-b.png", "mxh", scopeB, "c4", scopeB,
                ProfileIdOverride: ImageProcessingOptions.AdaptiveProfileId));
            Assert.Equal(ImageUploadOutcome.PublishedNew, rScopeB.Outcome);
            Assert.NotEqual(r1.ResourceId, rScopeB.ResourceId);

            // Concurrent adaptive uploads on new bytes
            var concBytes = CreateSampleBytes(500, 400, SKEncodedImageFormat.Png, withAlpha: false);
            var barrier = new Barrier(2);
            var tasks = Enumerable.Range(0, 2).Select(idx => Task.Run(async () =>
            {
                await using var tDb = CreateDbContext();
                var tStorage = CreateMockStorage(new List<string>());
                var tPipeline = CreatePipeline(tDb, tStorage);
                barrier.SignalAndWait();
                await using var ms = new MemoryStream(concBytes);
                return await tPipeline.UploadAsync(new ImageUploadRequest(
                    ms, $"conc-{idx}.png", "mxh", scopeB, $"cc-{idx}", scopeB,
                    ProfileIdOverride: ImageProcessingOptions.AdaptiveProfileId));
            })).ToArray();
            var concResults = await Task.WhenAll(tasks);
            Assert.Equal(concResults[0].ResourceId, concResults[1].ResourceId);
            Assert.Contains(concResults, x => x.Outcome == ImageUploadOutcome.PublishedNew);
        }
        finally
        {
            await CleanupScopeAsync(db, scopeA);
            await CleanupScopeAsync(db, scopeB);
        }
    }

    private static async Task<Guid> ReserveVerifiedAdaptive(
        ResourceRegistryService registry,
        ResourceObjectRegistryService registryObjectRegistry,
        string scope,
        IReadOnlyList<(string KeySuffix, string Role, ImageRoleFlags Flags, int W, int H)> objs)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
        var res = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", scope, ResourceObjectType.Images, hash, 100,
            ImageProcessingOptions.AdaptiveProfileId, "1", "ctx", scope, "test.png"));

        var outHash = Convert.ToHexStringLower(SHA256.HashData("ok"u8.ToArray()));
        await registryObjectRegistry.RecordExpectedObjectsAsync(res.ResourceId, objs.Select(o => new ExpectedResourceObject(
            $"poc_lab/mxh/{scope}/images/{res.ResourceId:N}/{o.KeySuffix}",
            o.Role,
            "image/webp",
            true,
            o.Flags,
            o.W,
            o.H)));

        foreach (var o in objs)
        {
            var key = $"poc_lab/mxh/{scope}/images/{res.ResourceId:N}/{o.KeySuffix}";
            await registryObjectRegistry.MarkObjectStoredAsync(res.ResourceId, key, 10, outHash);
            await registryObjectRegistry.MarkObjectVerifiedAsync(res.ResourceId, key);
        }

        return res.ResourceId;
    }

    private static IObjectStorageAdapter CreateMockStorage(List<string> putKeys)
    {
        var stored = new Dictionary<string, (long Len, string ContentType)>(StringComparer.Ordinal);
        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var key = call.ArgAt<string>(0);
                var stream = call.ArgAt<Stream>(1);
                var ct = call.ArgAt<string>(2);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                lock (putKeys)
                {
                    putKeys.Add(key);
                    stored[key] = (ms.Length, ct);
                }
                return new ObjectPutResult(key, "\"etag\"");
            });
        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(0);
                lock (putKeys)
                {
                    return stored.TryGetValue(key, out var item)
                        ? Task.FromResult<ObjectHeadResult?>(new ObjectHeadResult(key, item.Len, item.ContentType, "\"etag\""))
                        : Task.FromResult<ObjectHeadResult?>(null);
                }
            });
        return storage;
    }

    private ImageUploadPipelineService CreatePipeline(ResourceLabDbContext db, IObjectStorageAdapter storage)
    {
        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean, Detail: "mock: OK")));

        var workspaceOpts = Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions { RootPath = _workspaceRoot });
        var ingest = new UploadIngestService(workspace, new FileSignatureInspector(), scanner, workspaceOpts);
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var imageOpts = Microsoft.Extensions.Options.Options.Create(new ImageProcessingOptions());
        var processor = new SkiaImageProcessor(imageOpts);
        var guard = new ObjectStorageBoundaryGuard(Microsoft.Extensions.Options.Options.Create(new ObjectStorageOptions
        {
            BasePrefix = "poc_lab/",
            WriteEnabled = true,
            DeleteEnabled = true
        }));
        var keyBuilder = new ObjectKeyBuilder(guard);

        return new ImageUploadPipelineService(
            ingest, workspace, registry, registryObjectRegistry, processor, keyBuilder, storage, imageOpts,
            NullLogger<ImageUploadPipelineService>.Instance);
    }

    private static async Task CleanupScopeAsync(ResourceLabDbContext db, string scope)
    {
        var ids = await db.Resources.Where(r => r.OwnerScope == scope).Select(r => r.Id).ToListAsync();
        if (ids.Count > 0)
        {
            await db.Attachments.Where(a => ids.Contains(a.ResourceId)).ExecuteDeleteAsync();
            await db.ResourceObjects.Where(o => ids.Contains(o.ResourceId)).ExecuteDeleteAsync();
            await db.Resources.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync();
        }
    }

    private static byte[] CreateSampleBytes(int width, int height, SKEncodedImageFormat format, bool withAlpha)
    {
        var alpha = withAlpha ? SKAlphaType.Premul : SKAlphaType.Opaque;
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alpha));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(withAlpha ? SKColors.Transparent : SKColors.Teal);
        using var paint = new SKPaint { Color = SKColors.Orange, Style = SKPaintStyle.Fill };
        canvas.DrawRect(width / 4f, height / 4f, width / 2f, height / 2f, paint);
        canvas.Flush();
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(format, 90);
        return data.ToArray();
    }
}
