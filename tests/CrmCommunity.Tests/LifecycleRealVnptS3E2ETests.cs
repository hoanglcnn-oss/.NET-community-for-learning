using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Lifecycle;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using Xunit.Abstractions;

namespace CrmCommunity.Tests;

[Collection("LifecycleSqlTests")]
public sealed class LifecycleRealVnptS3E2ETests
{
    private const string DedicatedLifecycleDatabase = "ResourceLabDb_LifecycleTests";

    private sealed class FixedTimeProvider(DateTimeOffset fixedUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedUtc;
    }

    /// <summary>
    /// Enforces runScope prefix and exact registered test inventory at the S3 DELETE execution layer.
    /// </summary>
    private sealed class RunScopedExactInventoryStorageDecorator(
        IObjectStorageAdapter inner,
        string allowedRunPrefix) : IObjectStorageAdapter
    {
        private readonly ConcurrentDictionary<string, byte> _registeredKeys = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> RegisteredKeys => _registeredKeys.Keys.ToArray();

        public async Task<ObjectPutResult> PutObjectAsync(string key, Stream content, string contentType, CancellationToken ct = default)
        {
            EnsureKeyInRunPrefix(key);
            var res = await inner.PutObjectAsync(key, content, contentType, ct);
            _registeredKeys.TryAdd(key, 0);
            return res;
        }

        public Task<ObjectHeadResult?> HeadObjectAsync(string key, CancellationToken ct = default)
        {
            EnsureKeyInRunPrefix(key);
            return inner.HeadObjectAsync(key, ct);
        }

        public Task<ObjectReadResult?> OpenReadAsync(string key, ObjectByteRange? range = null, CancellationToken ct = default)
        {
            EnsureKeyInRunPrefix(key);
            return inner.OpenReadAsync(key, range, ct);
        }

        public string GetPresignedReadUrl(string key, TimeSpan? expiresIn = null)
        {
            EnsureKeyInRunPrefix(key);
            return inner.GetPresignedReadUrl(key, expiresIn);
        }

        public Task<ObjectDeleteResult> DeleteObjectAsync(string key, CancellationToken ct = default)
        {
            EnsureKeyInRunPrefix(key);
            if (!_registeredKeys.ContainsKey(key))
            {
                throw new InvalidOperationException(
                    $"Exact test inventory violation: key '{key}' is not in registered keys for run '{allowedRunPrefix}'.");
            }

            return inner.DeleteObjectAsync(key, ct);
        }

        public Task<IReadOnlyList<string>> ListKeysAsync(string? subPrefix = null, int maxKeys = 100, CancellationToken ct = default) =>
            inner.ListKeysAsync(subPrefix, maxKeys, ct);

        public Task<StorageObjectPage> ListObjectsPageAsync(string? subPrefix = null, int pageSize = 1000, string? continuationToken = null, CancellationToken ct = default) =>
            inner.ListObjectsPageAsync(subPrefix, pageSize, continuationToken, ct);

        public Task<StorageObjectListResult> ListAllObjectsAsync(string? subPrefix = null, int pageSize = 1000, int maxObjects = 10000, CancellationToken ct = default) =>
            inner.ListAllObjectsAsync(subPrefix, pageSize, maxObjects, ct);

        private void EnsureKeyInRunPrefix(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(allowedRunPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"RunScope isolation violation: key '{key}' is outside '{allowedRunPrefix}'.");
            }
        }
    }

    private static string GetConnectionString()
    {
        var explicitConn = Environment.GetEnvironmentVariable("RESOURCELAB_LIFECYCLE_SQL_CONNECTION");
        if (!string.IsNullOrWhiteSpace(explicitConn))
        {
            var explicitBuilder = new SqlConnectionStringBuilder(explicitConn);
            ResourceLifecycleSqlServerTests.ValidateDedicatedDatabaseName(explicitBuilder.InitialCatalog);
            return explicitBuilder.ConnectionString;
        }

        var baseConn = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        var builder = new SqlConnectionStringBuilder(baseConn)
        {
            InitialCatalog = DedicatedLifecycleDatabase
        };

        ResourceLifecycleSqlServerTests.ValidateDedicatedDatabaseName(builder.InitialCatalog);
        return builder.ConnectionString;
    }

    private static ResourceLabDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(
                GetConnectionString(),
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    private static ObjectStorageOptions LoadRealS3Options()
    {
        var webProjectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CrmCommunity.Web"));
        var config = new ConfigurationBuilder()
            .SetBasePath(webProjectDir)
            .AddJsonFile("appsettings.json", optional: false)
            .AddUserSecrets("resourcelab-web-poc", reloadOnChange: false)
            .AddUserSecrets("resourcelab-storage-smoke-1a", reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        var s3Options = config.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>()
            ?? new ObjectStorageOptions();
        s3Options.BasePrefix = "poc_lab/";
        s3Options.WriteEnabled = true;
        s3Options.DeleteEnabled = true;
        s3Options.ValidateConfig();
        s3Options.ValidateCredentials();
        return s3Options;
    }

    private static string NewSha256Hex() =>
        Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));

    private static async Task<(Guid ResourceId, Guid AttachmentId, List<(string Key, long Size)> Objects)> SeedAndPutObjectsAsync(
        ResourceLabDbContext db,
        IObjectStorageAdapter storage,
        ObjectKeyBuilder keyBuilder,
        string runScope,
        ResourceObjectType type,
        string profileId,
        string fileName,
        IReadOnlyList<(string ObjectPath, string Role, string ContentType, byte[] Payload, ImageRoleFlags? ImageRoles, int? Width, int? Height)> specs)
    {
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var res = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", runScope, type, NewSha256Hex(), specs.Sum(s => s.Payload.LongLength), profileId, "1", $"ctx-{type}", runScope, fileName));

        var keyed = specs.Select(s => new
        {
            Spec = s,
            Key = keyBuilder.BuildKey("mxh", runScope, type, res.ResourceId.ToString("N"), s.ObjectPath)
        }).ToList();

        await registryObjectRegistry.RecordExpectedObjectsAsync(
            res.ResourceId,
            keyed.Select(x => new ExpectedResourceObject(
                x.Key, x.Spec.Role, x.Spec.ContentType, true, x.Spec.ImageRoles, x.Spec.Width, x.Spec.Height)));

        var createdObjects = new List<(string Key, long Size)>(keyed.Count);
        foreach (var item in keyed)
        {
            await using var ms = new MemoryStream(item.Spec.Payload);
            await storage.PutObjectAsync(item.Key, ms, item.Spec.ContentType);
            var sha = Convert.ToHexStringLower(SHA256.HashData(item.Spec.Payload));
            await registryObjectRegistry.MarkObjectStoredAsync(res.ResourceId, item.Key, item.Spec.Payload.LongLength, sha);
            await registryObjectRegistry.MarkObjectVerifiedAsync(res.ResourceId, item.Key);
            createdObjects.Add((item.Key, item.Spec.Payload.LongLength));
        }

        var attId = await registry.MarkReadyAsync(
            res.ResourceId, $"ctx-{type}", runScope, fileName, expectedRequiredCount: keyed.Count);

        return (res.ResourceId, attId, createdObjects);
    }

    private static byte[] CreateSampleWebp(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Teal);
        canvas.Flush();
        using var img = SKImage.FromBitmap(bitmap);
        using var data = img.Encode(SKEncodedImageFormat.Webp, 80);
        return data.ToArray();
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_S3_E2E_TESTS")]
    public async Task RealVnptS3_EndToEnd_Lifecycle_GC_Retry_Unavailable_OrphanDryRun_AndCleanup_5E_I1_To_I5()
    {
        var runScope = "LC5E-" + Guid.NewGuid().ToString("N")[..8];
        var allowedRunPrefix = $"poc_lab/mxh/{runScope}/";

        var s3Options = LoadRealS3Options();
        var guard = new ObjectStorageBoundaryGuard(s3Options.BasePrefix, writeEnabled: true, deleteEnabled: true);
        var keyBuilder = new ObjectKeyBuilder(guard);

        using var rawAdapter = new S3ObjectStorageAdapter(Microsoft.Extensions.Options.Options.Create(s3Options), guard);
        var scopedStorage = new RunScopedExactInventoryStorageDecorator(rawAdapter, allowedRunPrefix);

        await using var db = CreateContext();
        await db.Database.MigrateAsync();

        // Mandatory pre-delete check: ensure dedicated test DB has 0 stray GC candidates outside this runScope.
        var strayGcCandidates = await db.Resources
            .AsNoTracking()
            .CountAsync(r => r.OwnerScope != runScope &&
                             (r.Status == ResourceStatus.PendingDeletion ||
                              r.Status == ResourceStatus.Failed ||
                              r.Status == ResourceStatus.Deleting));
        Assert.Equal(0, strayGcCandidates);

        try
        {
            // === 5E-I1: Multi-type real upload (Image 2 objects, PDF 1 object, Video HLS 8 objects = 11 objects) ===
            var (imgResId, imgAttId, imgObjs) = await SeedAndPutObjectsAsync(
                db, scopedStorage, keyBuilder, runScope, ResourceObjectType.Images, "image-adaptive", "5e-photo.jpg",
                [
                    ("thumbnail.webp", "thumbnail", "image/webp", CreateSampleWebp(320, 240), ImageRoleFlags.Thumbnail, 320, 240),
                    ("full.webp", "full", "image/webp", CreateSampleWebp(1280, 960), ImageRoleFlags.Feed | ImageRoleFlags.Full, 1280, 960)
                ]);

            var (pdfResId, pdfAttId, pdfObjs) = await SeedAndPutObjectsAsync(
                db, scopedStorage, keyBuilder, runScope, ResourceObjectType.Documents, "doc-pdf-lossless", "5e-doc.pdf",
                [
                    ("final.pdf", "canonical", "application/pdf", Encoding.ASCII.GetBytes("%PDF-1.4\n%5E-Test\n%%EOF\n"), null, null, null)
                ]);

            var (vidResId, vidAttId, vidObjs) = await SeedAndPutObjectsAsync(
                db, scopedStorage, keyBuilder, runScope, ResourceObjectType.Videos, "video-hls-h264", "5e-clip.mp4",
                [
                    ("poster.webp", "poster", "image/webp", CreateSampleWebp(640, 360), null, 640, 360),
                    ("master.m3u8", "master", "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes("#EXTM3U\n"), null, null, null),
                    ("720p/index.m3u8", "720p", "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes("#EXTM3U\n"), null, null, null),
                    ("720p/seg000.ts", "720p", "video/mp2t", new byte[1024], null, null, null),
                    ("720p/seg001.ts", "720p", "video/mp2t", new byte[1024], null, null, null),
                    ("360p/index.m3u8", "360p", "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes("#EXTM3U\n"), null, null, null),
                    ("360p/seg000.ts", "360p", "video/mp2t", new byte[512], null, null, null),
                    ("360p/seg001.ts", "360p", "video/mp2t", new byte[512], null, null, null)
                ]);

            var all11 = imgObjs.Concat(pdfObjs).Concat(vidObjs).ToList();
            Assert.Equal(11, all11.Count);
            foreach (var (k, _) in all11)
            {
                Assert.NotNull(await scopedStorage.HeadObjectAsync(k));
            }

            var registry = new ResourceRegistryService(db, TimeProvider.System);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
            var lifecycle = new ResourceLifecycleService(
                db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), TimeProvider.System);

            // SoftDelete -> PendingDeletion (protected by 7d retention), Restore -> Ready, Hold -> OnHold
            await lifecycle.SoftDeleteAttachmentAsync(imgAttId);
            Assert.Equal(GcBlockReason.HasRetainedReferences, (await lifecycle.EvaluateGcEligibilityAsync(imgResId)).BlockReason);
            Assert.Equal(AttachmentMutationOutcome.Restored, (await lifecycle.RestoreAttachmentAsync(imgAttId)).Outcome);

            await lifecycle.ReleaseAttachmentAsync(imgAttId, allowEarlyRelease: true);
            await lifecycle.ReleaseAttachmentAsync(pdfAttId, allowEarlyRelease: true);
            await lifecycle.ReleaseAttachmentAsync(vidAttId, allowEarlyRelease: true);
            await lifecycle.SetResourceHoldAsync(pdfResId, true, null, "5E hold check");
            Assert.Equal(GcBlockReason.OnHold, (await lifecycle.EvaluateGcEligibilityAsync(pdfResId)).BlockReason);
            await lifecycle.SetResourceHoldAsync(pdfResId, false);

            // === 5E-I2: Dry-Run vs Exact GC Delete & HEAD 404 ===
            var gc = new ResourceGarbageCollectionService(
                db,
                registry,
                scopedStorage,
                guard,
                keyBuilder,
                new ActiveGcResourceTracker(),
                Microsoft.Extensions.Options.Options.Create(new LifecycleOptions { PhysicalDeleteEnabled = true }),
                TimeProvider.System,
                NullLogger<ResourceGarbageCollectionService>.Instance);

            var dryRun = await gc.PreviewEligibleForGcAsync();
            Assert.False(dryRun.PhysicalReclamationClaimed);
            Assert.Equal(3, dryRun.Eligible.Count(e => e.OwnerScope == runScope));

            var expectedLogicalTotal = all11.Sum(x => x.Size);
            var gcReport = await gc.RunGarbageCollectionAsync();
            Assert.Equal(3, gcReport.CompletedCount);
            Assert.Equal(expectedLogicalTotal, gcReport.TotalLogicalReclaimedBytes);
            Assert.Null(gcReport.PhysicalReclaimedBytes);
            Assert.False(gcReport.PhysicalReclamationVerified);

            foreach (var (k, _) in all11)
            {
                Assert.Null(await scopedStorage.HeadObjectAsync(k));
            }

            // === 5E-I3 (a): Partial Delete Retry/Reconcile ===
            var (retryResId, retryAttId, retryObjs) = await SeedAndPutObjectsAsync(
                db, scopedStorage, keyBuilder, runScope, ResourceObjectType.Images, "image-adaptive", "5e-retry.jpg",
                [
                    ("thumbnail.webp", "thumbnail", "image/webp", CreateSampleWebp(320, 240), ImageRoleFlags.Thumbnail, 320, 240),
                    ("full.webp", "full", "image/webp", CreateSampleWebp(800, 600), ImageRoleFlags.Feed | ImageRoleFlags.Full, 800, 600)
                ]);
            await lifecycle.ReleaseAttachmentAsync(retryAttId, allowEarlyRelease: true);

            // Simulate SQL interruption after 1st S3 DELETE succeeded: transition SQL to Deleting/DeletePending and delete key[0] directly.
            await db.Resources.Where(r => r.Id == retryResId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ResourceStatus.Deleting)
                .SetProperty(r => r.DeleteAttemptCount, 1));
            await db.ResourceObjects.Where(o => o.ResourceId == retryResId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, ResourceObjectStatus.DeletePending));
            await scopedStorage.DeleteObjectAsync(retryObjs[0].Key);

            var retryReport = await gc.RetryDeletingResourcesAsync();
            var retryItem = Assert.Single(retryReport.Items, i => i.ResourceId == retryResId);
            Assert.True(retryItem.Completed);
            Assert.Equal(retryObjs.Sum(x => x.Size), retryItem.LogicalReclaimedBytes);
            Assert.Null(await scopedStorage.HeadObjectAsync(retryObjs[0].Key));
            Assert.Null(await scopedStorage.HeadObjectAsync(retryObjs[1].Key));

            // === 5E-I3 (b): Real Unavailable Verification (HEAD 404) ===
            var (unavailResId, _, unavailObjs) = await SeedAndPutObjectsAsync(
                db, scopedStorage, keyBuilder, runScope, ResourceObjectType.Images, "image-adaptive", "5e-unavail.jpg",
                [
                    ("thumbnail.webp", "thumbnail", "image/webp", CreateSampleWebp(320, 240), ImageRoleFlags.Thumbnail, 320, 240),
                    ("full.webp", "full", "image/webp", CreateSampleWebp(800, 600), ImageRoleFlags.Feed | ImageRoleFlags.Full, 800, 600)
                ]);
            await scopedStorage.DeleteObjectAsync(unavailObjs[0].Key);

            var verifier = new ResourceAvailabilityVerificationService(
                db, registry, scopedStorage, TimeProvider.System, NullLogger<ResourceAvailabilityVerificationService>.Instance);
            var verifyRes = await verifier.VerifyResourceAvailabilityAsync(unavailResId);
            Assert.Equal(AvailabilityVerificationOutcome.MarkedUnavailable, verifyRes.Outcome);
            Assert.Equal(ResourceStatus.Unavailable, verifyRes.CurrentStatus);
            Assert.NotNull(await scopedStorage.HeadObjectAsync(unavailObjs[1].Key));

            // === 5E-I4: Two-Pass Orphan Discovery Dry-Run on Real VNPT S3 ===
            var subPrefix = $"mxh/{runScope}/";
            var orphanCandidateKey = keyBuilder.BuildKey("mxh", runScope, ResourceObjectType.Images, Guid.NewGuid().ToString("N"), "untracked-orphan.webp");
            await using (var orphanStream = new MemoryStream(CreateSampleWebp(200, 150)))
            {
                await scopedStorage.PutObjectAsync(orphanCandidateKey, orphanStream, "image/webp");
            }

            // Pass A: Default 24h grace protects newly uploaded untracked object on real S3.
            var discoveryDefault = new OrphanDiscoveryService(
                db,
                scopedStorage,
                guard,
                keyBuilder,
                Microsoft.Extensions.Options.Options.Create(new LifecycleOptions
                {
                    OrphanGracePeriod = TimeSpan.FromHours(24),
                    OrphanReverifyDelay = TimeSpan.FromSeconds(2)
                }),
                TimeProvider.System,
                NullLogger<OrphanDiscoveryService>.Instance);

            var reportDefault = await discoveryDefault.DiscoverOrphansDryRunAsync(subPrefix);
            Assert.True(reportDefault.DryRunOnly);
            Assert.False(reportDefault.AutoDeletePerformed);
            Assert.False(reportDefault.IsIncomplete);
            Assert.Equal(0, reportDefault.CandidateOrphanCount);
            Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
                Assert.Single(reportDefault.Items, i => i.ObjectKey == orphanCandidateKey).Classification);
            Assert.Equal(OrphanClassification.ConfirmedTracked,
                Assert.Single(reportDefault.Items, i => i.ObjectKey == unavailObjs[1].Key).Classification);

            // Pass B: Test-only 1s grace configuration with clock-skew control (using S3 LastModifiedUtc + 2s).
            var s3OrphanItem = Assert.Single(reportDefault.Items, i => i.ObjectKey == orphanCandidateKey);
            var controlledNow = DateTimeOffset.UtcNow > s3OrphanItem.LastModifiedUtc.AddSeconds(2)
                ? DateTimeOffset.UtcNow
                : s3OrphanItem.LastModifiedUtc.AddSeconds(2);

            await Task.Delay(TimeSpan.FromSeconds(2));
            var discoveryShortTestGrace = new OrphanDiscoveryService(
                db,
                scopedStorage,
                guard,
                keyBuilder,
                Microsoft.Extensions.Options.Options.Create(new LifecycleOptions
                {
                    OrphanGracePeriod = TimeSpan.FromSeconds(1),
                    OrphanReverifyDelay = TimeSpan.FromSeconds(1)
                }),
                new FixedTimeProvider(controlledNow),
                NullLogger<OrphanDiscoveryService>.Instance);

            var reportShortGrace = await discoveryShortTestGrace.DiscoverOrphansDryRunAsync(subPrefix);
            Assert.True(reportShortGrace.DryRunOnly);
            Assert.False(reportShortGrace.AutoDeletePerformed);
            Assert.Equal(1, reportShortGrace.CandidateOrphanCount);
            Assert.Equal(OrphanClassification.CandidateOrphan,
                Assert.Single(reportShortGrace.Items, i => i.ObjectKey == orphanCandidateKey).Classification);
            Assert.NotNull(await scopedStorage.HeadObjectAsync(orphanCandidateKey));
        }
        finally
        {
            // === 5E-I5: Exact registered-inventory cleanup & post-cleanup verification ===
            foreach (var key in scopedStorage.RegisteredKeys)
            {
                await scopedStorage.DeleteObjectAsync(key);
            }

            var remainingS3 = await rawAdapter.ListAllObjectsAsync($"mxh/{runScope}/");
            Assert.Empty(remainingS3.Objects);

            await using var cleanupDb = CreateContext();
            var resourceIds = await cleanupDb.Resources
                .AsNoTracking()
                .Where(r => r.OwnerScope == runScope)
                .Select(r => r.Id)
                .ToListAsync();
            if (resourceIds.Count > 0)
            {
                await cleanupDb.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
                await cleanupDb.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
                await cleanupDb.ResourceJobs.Where(j => j.ResourceId.HasValue && resourceIds.Contains(j.ResourceId.Value)).ExecuteDeleteAsync();
                await cleanupDb.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
            }

            Assert.Equal(0, await cleanupDb.Resources.CountAsync(r => r.OwnerScope == runScope));
        }
    }
}
