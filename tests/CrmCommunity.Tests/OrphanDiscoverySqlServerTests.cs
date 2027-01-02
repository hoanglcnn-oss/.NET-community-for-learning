using System.Net;
using System.Security.Cryptography;
using Amazon.S3;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Lifecycle;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CrmCommunity.Tests;

[Collection("LifecycleSqlTests")]
public sealed class OrphanDiscoverySqlServerTests
{
    private const string DedicatedLifecycleDatabase = "ResourceLabDb_LifecycleTests";

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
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

    private static async Task CleanupScopeAsync(string scope)
    {
        await using var db = CreateContext();
        var resourceIds = await db.Resources
            .AsNoTracking()
            .Where(r => r.OwnerScope == scope)
            .Select(r => r.Id)
            .ToListAsync();

        if (resourceIds.Count == 0)
        {
            return;
        }

        await db.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
        await db.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
        await db.ResourceJobs.Where(j => j.ResourceId.HasValue && resourceIds.Contains(j.ResourceId.Value)).ExecuteDeleteAsync();
        await db.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
    }

    private static string NewSha256Hex() =>
        Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));

    [EnvFact("RUN_SQL_TESTS")]
    public async Task TwoPassOrphanDiscovery_ClassifiesAllCategories_StrictlyReadOnly_5C_I1()
    {
        var scope = "ORPH1-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
            var clock = new MutableTimeProvider(now);
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);

            // 1. ConfirmedTracked resource + object
            var trackedRes = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                "mxh", scope, ResourceObjectType.Images, NewSha256Hex(), 2048, "image-adaptive", "1", "post-1", scope, "tracked.jpg"));
            var trackedKey = $"poc_lab/mxh/{scope}/images/{trackedRes.ResourceId:N}/full.webp";
            await registryObjectRegistry.RecordExpectedObjectsAsync(trackedRes.ResourceId,
                [new ExpectedResourceObject(trackedKey, "full", "image/webp", true, ImageRoleFlagsExtensions.All, 800, 600)]);
            await registryObjectRegistry.MarkObjectStoredAsync(trackedRes.ResourceId, trackedKey, 1000, NewSha256Hex());
            await registryObjectRegistry.MarkObjectVerifiedAsync(trackedRes.ResourceId, trackedKey);
            await registry.MarkReadyAsync(trackedRes.ResourceId, "post-1", scope, "tracked.jpg", expectedRequiredCount: 1);

            // 2. ExistingResourceMissingInventory: Ready resource exists, but S3 key is not in ResourceObjects
            var missingInvKey = $"poc_lab/mxh/{scope}/images/{trackedRes.ResourceId:N}/untracked-variant.webp";

            // 3. Pending resource / Active job (even if LastModifiedUtc > 24h old!) -> ProtectedInFlightOrGrace
            var jobId = Guid.NewGuid();
            var pendingVid = await registry.ReserveVideoOrReuseAsync(
                new ReserveResourceRequest("mxh", scope, ResourceObjectType.Videos, NewSha256Hex(), 4096, "video-hls-h264", "1", "post-v", scope, "vid.mp4"),
                jobId,
                "VideoHls",
                $"processing/{jobId:N}",
                "owner@demo.local");
            var pendingJobKey = $"poc_lab/mxh/{scope}/videos/{pendingVid.ResourceId:N}/720p/seg001.ts";

            // 4. Other keys
            var oldTime = now - TimeSpan.FromHours(30);
            var freshTime = now - TimeSpan.FromHours(2);

            var pass1OnlyKey = $"poc_lab/mxh/{scope}/images/{Guid.NewGuid():N}/pass1-only.webp";
            var pass2OnlyKey = $"poc_lab/mxh/{scope}/images/{Guid.NewGuid():N}/pass2-only.webp";
            var changedMetaKey = $"poc_lab/mxh/{scope}/images/{Guid.NewGuid():N}/changed.webp";
            var withinGraceKey = $"poc_lab/mxh/{scope}/images/{Guid.NewGuid():N}/fresh.webp";
            var unparseableKey = $"poc_lab/mxh/{scope}/smoke/random-note.txt";
            var candidateOrphanKey = $"poc_lab/mxh/{scope}/images/{Guid.NewGuid():N}/orphan.webp";

            var pass1Objects = new List<StorageObjectSummary>
            {
                new(trackedKey, 1000, oldTime, "\"t1\""),
                new(missingInvKey, 500, oldTime, "\"m1\""),
                new(pendingJobKey, 700, oldTime, "\"j1\""),
                new(pass1OnlyKey, 300, oldTime, "\"p1\""),
                new(changedMetaKey, 400, oldTime, "\"c1\""),
                new(withinGraceKey, 600, freshTime, "\"g1\""),
                new(unparseableKey, 250, oldTime, "\"u1\""),
                new(candidateOrphanKey, 1234, oldTime, "\"o1\"")
            };

            var pass2Objects = new List<StorageObjectSummary>
            {
                new(trackedKey, 1000, oldTime, "\"t1\""),
                new(missingInvKey, 500, oldTime, "\"m1\""),
                new(pendingJobKey, 700, oldTime, "\"j1\""),
                new(pass2OnlyKey, 300, oldTime, "\"p2\""),
                new(changedMetaKey, 400, oldTime, "\"c2-etag-changed\""), // ETag changed between passes
                new(withinGraceKey, 600, freshTime, "\"g1\""),
                new(unparseableKey, 250, oldTime, "\"u1\""),
                new(candidateOrphanKey, 1234, oldTime, "\"o1\"")
            };

            var subPrefix = $"mxh/{scope}/";
            var effectivePrefix = $"poc_lab/{subPrefix}";
            var callNumber = 0;
            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.ListAllObjectsAsync(subPrefix, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    callNumber++;
                    return callNumber == 1
                        ? new StorageObjectListResult(pass1Objects, IsTruncated: false, PagesFetched: 1, effectivePrefix)
                        : new StorageObjectListResult(pass2Objects, IsTruncated: false, PagesFetched: 1, effectivePrefix);
                });

            var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: false);
            var opts = Microsoft.Extensions.Options.Options.Create(new LifecycleOptions
            {
                OrphanGracePeriod = TimeSpan.FromHours(24),
                OrphanReverifyDelay = TimeSpan.Zero
            });

            var discovery = new OrphanDiscoveryService(
                db,
                storage,
                guard,
                new ObjectKeyBuilder(guard),
                opts,
                clock,
                NullLogger<OrphanDiscoveryService>.Instance);

            var report = await discovery.DiscoverOrphansDryRunAsync(subPrefix);

            Assert.True(report.DryRunOnly);
            Assert.False(report.AutoDeletePerformed);
            Assert.False(report.IsIncomplete);
            Assert.True(report.IsFullPrefixScan);
            Assert.Equal(8, report.Pass1Count);
            Assert.Equal(8, report.Pass2Count);

            await storage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);

            Assert.Equal(OrphanClassification.ConfirmedTracked,
                Assert.Single(report.Items, i => i.ObjectKey == trackedKey).Classification);
            Assert.Equal(OrphanClassification.ExistingResourceMissingInventory,
                Assert.Single(report.Items, i => i.ObjectKey == missingInvKey).Classification);
            Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
                Assert.Single(report.Items, i => i.ObjectKey == pendingJobKey).Classification);
            Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
                Assert.Single(report.Items, i => i.ObjectKey == pass1OnlyKey).Classification);
            Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
                Assert.Single(report.Items, i => i.ObjectKey == pass2OnlyKey).Classification);
            Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
                Assert.Single(report.Items, i => i.ObjectKey == changedMetaKey).Classification);
            Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
                Assert.Single(report.Items, i => i.ObjectKey == withinGraceKey).Classification);
            Assert.Equal(OrphanClassification.UnparseableOrForeignKey,
                Assert.Single(report.Items, i => i.ObjectKey == unparseableKey).Classification);
            Assert.Equal(OrphanClassification.CandidateOrphan,
                Assert.Single(report.Items, i => i.ObjectKey == candidateOrphanKey).Classification);

            Assert.Equal(1, report.ConfirmedTrackedCount);
            Assert.Equal(5, report.ProtectedCount);
            Assert.Equal(1, report.ExistingResourceMissingInventoryCount);
            Assert.Equal(1, report.UnparseableKeyCount);
            Assert.Equal(1, report.CandidateOrphanCount);
            Assert.Equal(1234, report.CandidateOrphanTotalBytes);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task OrphanDiscovery_TruncationOrStorageError_ReportsIncomplete_NotFullPrefixScan_5C_I2()
    {
        var scope = "ORPH2-" + Guid.NewGuid().ToString("N")[..8];
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        await using var db = CreateContext();
        await db.Database.MigrateAsync();

        var subPrefix = $"mxh/{scope}/";
        var effectivePrefix = $"poc_lab/{subPrefix}";
        var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: false);
        var opts = Microsoft.Extensions.Options.Options.Create(new LifecycleOptions { OrphanReverifyDelay = TimeSpan.Zero });

        // Case A: Truncated scan -> IsIncomplete = true, IsFullPrefixScan = false.
        var storageTrunc = Substitute.For<IObjectStorageAdapter>();
        storageTrunc.ListAllObjectsAsync(subPrefix, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new StorageObjectListResult(
                [new StorageObjectSummary($"poc_lab/{subPrefix}images/{Guid.NewGuid():N}/full.webp", 100, now - TimeSpan.FromHours(30), "\"e1\"")],
                IsTruncated: true,
                PagesFetched: 1,
                effectivePrefix));

        var discTrunc = new OrphanDiscoveryService(db, storageTrunc, guard, new ObjectKeyBuilder(guard), opts, clock, NullLogger<OrphanDiscoveryService>.Instance);
        var truncReport = await discTrunc.DiscoverOrphansDryRunAsync(subPrefix, maxObjectsOverride: 1);

        Assert.True(truncReport.IsIncomplete);
        Assert.False(truncReport.IsFullPrefixScan);
        Assert.NotNull(truncReport.IncompleteReason);

        // Case B: Pass 2 throws 403 -> IsIncomplete = true, IsFullPrefixScan = false, 0 candidates emitted.
        var call = 0;
        var storageErr = Substitute.For<IObjectStorageAdapter>();
        storageErr.ListAllObjectsAsync(subPrefix, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                call++;
                if (call == 1)
                {
                    return Task.FromResult(new StorageObjectListResult([], false, 1, effectivePrefix));
                }

                throw new AmazonS3Exception("AccessDenied") { StatusCode = HttpStatusCode.Forbidden };
            });

        var discErr = new OrphanDiscoveryService(db, storageErr, guard, new ObjectKeyBuilder(guard), opts, clock, NullLogger<OrphanDiscoveryService>.Instance);
        var errReport = await discErr.DiscoverOrphansDryRunAsync(subPrefix);

        Assert.True(errReport.IsIncomplete);
        Assert.False(errReport.IsFullPrefixScan);
        Assert.Equal(0, errReport.CandidateOrphanCount);
        Assert.Contains("Pass 2 scan failed", errReport.IncompleteReason);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task OrphanDiscovery_ConcurrentWithInFlightUploadAndLifecycle_RemainsReadOnlyAndSafe_5C_I3()
    {
        var scope = "ORPH3-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
            var clock = new MutableTimeProvider(now);
            await using var setupDb = CreateContext();
            await setupDb.Database.MigrateAsync();

            var subPrefix = $"mxh/{scope}/";
            var effectivePrefix = $"poc_lab/{subPrefix}";
            var inFlightId = Guid.NewGuid();
            var inFlightKey = $"poc_lab/{subPrefix}images/{inFlightId:N}/full.webp";

            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.ListAllObjectsAsync(subPrefix, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new StorageObjectListResult(
                    [new StorageObjectSummary(inFlightKey, 900, now - TimeSpan.FromMinutes(2), "\"inf1\"")],
                    IsTruncated: false,
                    PagesFetched: 1,
                    effectivePrefix));

            var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: false);
            var opts = Microsoft.Extensions.Options.Options.Create(new LifecycleOptions
            {
                OrphanGracePeriod = TimeSpan.FromHours(24),
                OrphanReverifyDelay = TimeSpan.Zero
            });

            var tDiscovery = Task.Run(async () =>
            {
                await using var dDb = CreateContext();
                var disc = new OrphanDiscoveryService(dDb, storage, guard, new ObjectKeyBuilder(guard), opts, clock, NullLogger<OrphanDiscoveryService>.Instance);
                return await disc.DiscoverOrphansDryRunAsync(subPrefix);
            });

            var tReserve = Task.Run(async () =>
            {
                await using var rDb = CreateContext();
                var reg = new ResourceRegistryService(rDb, clock);
                var regObjectRegistry = new ResourceObjectRegistryService(rDb, clock);
                var res = await reg.ReserveOrReuseAsync(new ReserveResourceRequest(
                    "mxh", scope, ResourceObjectType.Images, NewSha256Hex(), 1024, "image-adaptive", "1", "post-c", scope, "c.jpg"));
                var lc = new ResourceLifecycleService(rDb, reg, opts, clock);
                return (res.ResourceId, lc);
            });

            var report = await tDiscovery;
            await tReserve;

            await storage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);
            Assert.Equal(0, report.CandidateOrphanCount);
            Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
                Assert.Single(report.Items, i => i.ObjectKey == inFlightKey).Classification);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task OrphanDiscovery_MissingLastModified_InvalidLayout_AndMaxObjectsClamp_REV_5C_01_02()
    {
        var scope = "ORPH4-" + Guid.NewGuid().ToString("N")[..8];
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        await using var db = CreateContext();
        await db.Database.MigrateAsync();

        var oldTime = now - TimeSpan.FromHours(30);
        var subPrefix = $"mxh/{scope}/";
        var effectivePrefix = $"poc_lab/{subPrefix}";

        var missingLastModifiedKey = $"poc_lab/{subPrefix}images/{Guid.NewGuid():N}/no-mtime.webp";
        var uppercaseModuleKey = $"poc_lab/MXH/{scope}/images/{Guid.NewGuid():N}/bad.webp";
        var invalidCharsKey = $"poc_lab/{subPrefix}images/{Guid.NewGuid():N}/bad space.webp";

        var objects = new List<StorageObjectSummary>
        {
            new(missingLastModifiedKey, 500, DateTimeOffset.MinValue, "\"m1\""),
            new(uppercaseModuleKey, 500, oldTime, "\"u1\""),
            new(invalidCharsKey, 500, oldTime, "\"i1\"")
        };

        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.ListAllObjectsAsync(subPrefix, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new StorageObjectListResult(objects, IsTruncated: false, PagesFetched: 1, effectivePrefix));

        var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: false);
        var opts = Microsoft.Extensions.Options.Options.Create(new LifecycleOptions
        {
            OrphanScanMaxObjects = 25,
            OrphanReverifyDelay = TimeSpan.Zero
        });

        var discovery = new OrphanDiscoveryService(
            db,
            storage,
            guard,
            new ObjectKeyBuilder(guard),
            opts,
            clock,
            NullLogger<OrphanDiscoveryService>.Instance);

        // REV-5C-02: override 9999 must be clamped to OrphanScanMaxObjects (25).
        var report = await discovery.DiscoverOrphansDryRunAsync(subPrefix, maxObjectsOverride: 9999);

        await storage.Received(2).ListAllObjectsAsync(subPrefix, Arg.Any<int>(), 25, Arg.Any<CancellationToken>());
        Assert.Equal(0, report.CandidateOrphanCount);
        Assert.Equal(OrphanClassification.ProtectedInFlightOrGrace,
            Assert.Single(report.Items, i => i.ObjectKey == missingLastModifiedKey).Classification);
        Assert.Equal(OrphanClassification.UnparseableOrForeignKey,
            Assert.Single(report.Items, i => i.ObjectKey == uppercaseModuleKey).Classification);
        Assert.Equal(OrphanClassification.UnparseableOrForeignKey,
            Assert.Single(report.Items, i => i.ObjectKey == invalidCharsKey).Classification);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task OrphanDiscovery_DeterministicRaceOnSameOldResourceIdBetweenPasses_NeverCandidateOrphan_REV_5C_03()
    {
        var scope = "ORPH5-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
            var clock = new MutableTimeProvider(now);
            await using var setupDb = CreateContext();
            await setupDb.Database.MigrateAsync();

            // Key has old LastModifiedUtc (> 24h) so grace period alone does NOT protect it.
            var oldTime = now - TimeSpan.FromHours(48);
            var subPrefix = $"mxh/{scope}/";
            var effectivePrefix = $"poc_lab/{subPrefix}";
            var targetResourceId = Guid.NewGuid();
            var targetKey = $"poc_lab/{subPrefix}images/{targetResourceId:N}/full.webp";

            var passCount = 0;
            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.ListAllObjectsAsync(subPrefix, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    passCount++;
                    if (passCount == 2)
                    {
                        // Between Pass 1 and Pass 2, another request inserts the exact Resource (Pending) & ResourceObject.
                        await using var writerDb = CreateContext();
                        writerDb.Resources.Add(new Resource
                        {
                            Id = targetResourceId,
                            OwnerModule = "mxh",
                            OwnerScope = scope,
                            ResourceType = ResourceObjectType.Images,
                            SourceHash = NewSha256Hex(),
                            SourceSizeBytes = 2048,
                            ProfileId = "image-adaptive",
                            ProfileVersion = "1",
                            Status = ResourceStatus.Pending,
                            CreatedAtUtc = now,
                            UpdatedAtUtc = now
                        });
                        writerDb.ResourceObjects.Add(new ResourceObject
                        {
                            Id = Guid.NewGuid(),
                            ResourceId = targetResourceId,
                            ObjectKey = targetKey,
                            Role = "full",
                            SizeBytes = 1024,
                            ContentType = "image/webp",
                            IsRequired = true,
                            Status = ResourceObjectStatus.Stored,
                            OutputHash = NewSha256Hex(),
                            CreatedAtUtc = now
                        });
                        await writerDb.SaveChangesAsync();
                    }

                    return new StorageObjectListResult(
                        [new StorageObjectSummary(targetKey, 1024, oldTime, "\"race1\"")],
                        IsTruncated: false,
                        PagesFetched: 1,
                        effectivePrefix);
                });

            var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: false);
            var opts = Microsoft.Extensions.Options.Options.Create(new LifecycleOptions
            {
                OrphanGracePeriod = TimeSpan.FromHours(24),
                OrphanReverifyDelay = TimeSpan.Zero
            });

            await using var scanDb = CreateContext();
            var discovery = new OrphanDiscoveryService(
                scanDb,
                storage,
                guard,
                new ObjectKeyBuilder(guard),
                opts,
                clock,
                NullLogger<OrphanDiscoveryService>.Instance);

            var report = await discovery.DiscoverOrphansDryRunAsync(subPrefix);

            Assert.Equal(0, report.CandidateOrphanCount);
            Assert.Equal(OrphanClassification.ConfirmedTracked,
                Assert.Single(report.Items, i => i.ObjectKey == targetKey).Classification);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }
}
