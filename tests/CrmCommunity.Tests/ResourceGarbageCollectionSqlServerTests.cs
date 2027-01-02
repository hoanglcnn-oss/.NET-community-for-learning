using System.Collections.Concurrent;
using System.Data;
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
public sealed class ResourceGarbageCollectionSqlServerTests
{
    private const string DedicatedLifecycleDatabase = "ResourceLabDb_LifecycleTests";

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    internal static void ValidateDedicatedDatabaseName(string? catalog)
    {
        if (!string.Equals(catalog, DedicatedLifecycleDatabase, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Lifecycle GC SQL tests are strictly restricted to '{DedicatedLifecycleDatabase}', got '{catalog}'.");
        }
    }

    private static string GetConnectionString()
    {
        var explicitConn = Environment.GetEnvironmentVariable("RESOURCELAB_LIFECYCLE_SQL_CONNECTION");
        if (!string.IsNullOrWhiteSpace(explicitConn))
        {
            var explicitBuilder = new SqlConnectionStringBuilder(explicitConn);
            ValidateDedicatedDatabaseName(explicitBuilder.InitialCatalog);
            return explicitBuilder.ConnectionString;
        }

        var baseConn = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        var builder = new SqlConnectionStringBuilder(baseConn)
        {
            InitialCatalog = DedicatedLifecycleDatabase
        };

        ValidateDedicatedDatabaseName(builder.InitialCatalog);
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

    private static ResourceGarbageCollectionService CreateGcService(
        ResourceLabDbContext db,
        IObjectStorageAdapter storage,
        TimeProvider clock,
        LifecycleOptions? lifecycleOptions = null,
        bool guardDeleteEnabled = true,
        ActiveGcResourceTracker? tracker = null)
    {
        var guard = new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false, deleteEnabled: guardDeleteEnabled);
        var keyBuilder = new ObjectKeyBuilder(guard);
        var registry = new ResourceRegistryService(db, clock);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
        var opts = Microsoft.Extensions.Options.Options.Create(lifecycleOptions ?? new LifecycleOptions
        {
            PhysicalDeleteEnabled = true
        });

        return new ResourceGarbageCollectionService(
            db,
            registry,
            storage,
            guard,
            keyBuilder,
            tracker ?? new ActiveGcResourceTracker(),
            opts,
            clock,
            NullLogger<ResourceGarbageCollectionService>.Instance);
    }

    private static async Task<(Guid ResourceId, Guid AttachmentId, string Key1, string Key2)> SeedTwoObjectReadyImageAsync(
        ResourceLabDbContext db,
        TimeProvider clock,
        string scope,
        long size1 = 1000,
        long size2 = 2000)
    {
        var registry = new ResourceRegistryService(db, clock);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
        var res = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", scope, ResourceObjectType.Images, NewSha256Hex(), 4096, "image-adaptive", "1", "post-gc", scope, "img.jpg"));

        var key1 = $"poc_lab/mxh/{scope}/images/{res.ResourceId:N}/thumbnail.webp";
        var key2 = $"poc_lab/mxh/{scope}/images/{res.ResourceId:N}/full.webp";

        await registryObjectRegistry.RecordExpectedObjectsAsync(res.ResourceId,
        [
            new ExpectedResourceObject(key1, "thumbnail", "image/webp", true, ImageRoleFlags.Thumbnail, 320, 240),
            new ExpectedResourceObject(key2, "full", "image/webp", true, ImageRoleFlags.Feed | ImageRoleFlags.Full, 1280, 960)
        ]);

        await registryObjectRegistry.MarkObjectStoredAsync(res.ResourceId, key1, size1, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(res.ResourceId, key1);
        await registryObjectRegistry.MarkObjectStoredAsync(res.ResourceId, key2, size2, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(res.ResourceId, key2);

        var attId = await registry.MarkReadyAsync(res.ResourceId, "post-gc", scope, "img.jpg", expectedRequiredCount: 2);
        return (res.ResourceId, attId, key1, key2);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DryRun_IsStrictlyReadOnly_AndEstimatesLogicalBytesWithoutExpectedObjects_5B_I1()
    {
        var scope = "GC1-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (res1Id, att1Id, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope, 500, 1000);
            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lifecycle.SoftDeleteAttachmentAsync(att1Id);

            // Seed a Failed resource with 1 Expected object (0 bytes) and 1 Verified object (750 bytes).
            var failedRes = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                "mxh", scope, ResourceObjectType.Documents, NewSha256Hex(), 2048, "doc-pdf-lossless", "1", "post-f", scope, "doc.pdf"));
            var expKey = $"poc_lab/mxh/{scope}/documents/{failedRes.ResourceId:N}/expected.pdf";
            var verKey = $"poc_lab/mxh/{scope}/documents/{failedRes.ResourceId:N}/final.pdf";
            await registryObjectRegistry.RecordExpectedObjectsAsync(failedRes.ResourceId,
            [
                new ExpectedResourceObject(expKey, "temp", "application/pdf", false),
                new ExpectedResourceObject(verKey, "canonical", "application/pdf", true)
            ]);
            await registryObjectRegistry.MarkObjectStoredAsync(failedRes.ResourceId, verKey, 750, NewSha256Hex());
            await registryObjectRegistry.MarkObjectVerifiedAsync(failedRes.ResourceId, verKey);
            await registry.MarkFailedAsync(failedRes.ResourceId);

            // Advance past 7d recovery + 1h failed grace.
            clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));

            var storage = Substitute.For<IObjectStorageAdapter>();
            var gc = CreateGcService(
                db,
                storage,
                clock,
                new LifecycleOptions { PhysicalDeleteEnabled = false },
                guardDeleteEnabled: false);

            var dryRun = await gc.PreviewEligibleForGcAsync(maxCount: 200);

            Assert.False(dryRun.PhysicalReclamationClaimed);
            await storage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);

            var item1 = Assert.Single(dryRun.Eligible, e => e.ResourceId == res1Id);
            Assert.Equal(1500, item1.LogicalReclaimableBytes);
            Assert.Equal(2, item1.StoredOrVerifiedObjectCount);
            Assert.Equal(0, item1.ExpectedObjectCount);

            var item2 = Assert.Single(dryRun.Eligible, e => e.ResourceId == failedRes.ResourceId);
            Assert.Equal(750, item2.LogicalReclaimableBytes);
            Assert.Equal(1, item2.StoredOrVerifiedObjectCount);
            Assert.Equal(1, item2.ExpectedObjectCount);

            // Verify zero SQL writes occurred during dry-run.
            var attRow = await db.Attachments.AsNoTracking().SingleAsync(a => a.Id == att1Id);
            Assert.Equal(ResourceAttachmentStatus.SoftDeleted, attRow.Status);
            var resRow = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == res1Id);
            Assert.Equal(ResourceStatus.PendingDeletion, resRow.Status);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task PhysicalDeleteGates_And_InvalidOptions_FailClosedBeforeSqlClaim_5B_I2()
    {
        var scope = "GC2-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (resId, attId, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);

            var storage = Substitute.For<IObjectStorageAdapter>();

            var gcDisabled = CreateGcService(db, storage, clock, new LifecycleOptions { PhysicalDeleteEnabled = false }, guardDeleteEnabled: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() => gcDisabled.RunGarbageCollectionAsync());

            var guardDisabled = CreateGcService(db, storage, clock, new LifecycleOptions { PhysicalDeleteEnabled = true }, guardDeleteEnabled: false);
            await Assert.ThrowsAsync<InvalidOperationException>(() => guardDisabled.RunGarbageCollectionAsync());

            var invalidOpts = CreateGcService(db, storage, clock, new LifecycleOptions { PhysicalDeleteEnabled = true, MaxDeleteRetries = 0 }, guardDeleteEnabled: true);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invalidOpts.RunGarbageCollectionAsync());

            await storage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);
            var row = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == resId);
            Assert.Equal(ResourceStatus.PendingDeletion, row.Status);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task AtomicClaim_ExactDelete_CommitsSqlBeforeS3Delete_AndRecordsDeleteMarker_5B_I3()
    {
        var scope = "GC3-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (resId, attId, key1, key2) = await SeedTwoObjectReadyImageAsync(db, clock, scope, 1100, 2200);
            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);

            var sawCommittedDeletingBeforeFirstDelete = false;
            var deletedKeys = new List<string>();
            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.DeleteObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    var key = callInfo.ArgAt<string>(0);
                    if (deletedKeys.Count == 0)
                    {
                        await using var checkDb = CreateContext();
                        var resSnapshot = await checkDb.Resources.AsNoTracking().SingleAsync(r => r.Id == resId);
                        var pendingCount = await checkDb.ResourceObjects.AsNoTracking()
                            .CountAsync(o => o.ResourceId == resId && o.Status == ResourceObjectStatus.DeletePending);
                        sawCommittedDeletingBeforeFirstDelete =
                            resSnapshot.Status == ResourceStatus.Deleting && pendingCount == 2;
                    }

                    deletedKeys.Add(key);
                    return new ObjectDeleteResult(key, 204, key == key2 ? "dm-001" : null);
                });

            var gc = CreateGcService(db, storage, clock);
            var report = await gc.RunGarbageCollectionAsync(maxBatchSize: 20);

            Assert.True(sawCommittedDeletingBeforeFirstDelete, "SQL claim (Deleting + DeletePending) must commit BEFORE first S3 DELETE.");
            Assert.Null(report.PhysicalReclaimedBytes);
            Assert.False(report.PhysicalReclamationVerified);

            var item = Assert.Single(report.Items, i => i.ResourceId == resId);
            Assert.True(item.Completed);
            Assert.Equal(ResourceStatus.Deleted, item.FinalStatus);
            Assert.Equal(2, item.VerifiedObjectsDeletedCount);
            Assert.Equal(3300, item.LogicalReclaimedBytes);
            Assert.Equal(1, item.DeleteMarkersObserved);
            Assert.Equal(2, deletedKeys.Count);
            Assert.Contains(key1, deletedKeys);
            Assert.Contains(key2, deletedKeys);

            await using var verifyDb = CreateContext();
            var finalRes = await verifyDb.Resources.AsNoTracking().SingleAsync(r => r.Id == resId);
            Assert.Equal(ResourceStatus.Deleted, finalRes.Status);
            Assert.NotNull(finalRes.DeletedAtUtc);

            var objs = await verifyDb.ResourceObjects.AsNoTracking().Where(o => o.ResourceId == resId).ToListAsync();
            Assert.All(objs, o => Assert.Equal(ResourceObjectStatus.Deleted, o.Status));
            Assert.Equal("dm-001", objs.Single(o => o.ObjectKey == key2).DeleteMarker);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task PartialS3Failure_Retry_NoDoubleCount_ExpectedObjects_And_MaxRetries_5B_I4()
    {
        var scope = "GC4-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (resId, attId, key1, key2) = await SeedTwoObjectReadyImageAsync(db, clock, scope, 1000, 2000);
            var keyExpected = $"poc_lab/mxh/{scope}/images/{resId:N}/expected-extra.webp";
            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            await registryObjectRegistry.RecordExpectedObjectsAsync(resId, [new ExpectedResourceObject(keyExpected, "extra", "image/webp", false)]);

            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);

            var failKey2 = true;
            var failExpected = true;
            var existingKeys = new HashSet<string>(StringComparer.Ordinal) { key1, key2, keyExpected };
            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var key = callInfo.ArgAt<string>(0);
                    return existingKeys.Contains(key)
                        ? Task.FromResult<ObjectHeadResult?>(new ObjectHeadResult(key, 1000, "image/webp", "\"e\""))
                        : Task.FromResult<ObjectHeadResult?>(null);
                });
            storage.DeleteObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var key = callInfo.ArgAt<string>(0);
                    if (key == key2 && failKey2)
                    {
                        throw new HttpRequestException("Simulated transient S3 failure on key2.");
                    }

                    if (key == keyExpected && failExpected)
                    {
                        throw new HttpRequestException("Simulated transient S3 failure on expected key.");
                    }

                    existingKeys.Remove(key);
                    return Task.FromResult(new ObjectDeleteResult(key, 204, null));
                });

            var gcOpts = new LifecycleOptions { PhysicalDeleteEnabled = true, MaxDeleteRetries = 3 };
            var gc = CreateGcService(db, storage, clock, gcOpts);

            // Attempt 1: key1 succeeds (1000 bytes), key2 & keyExpected fail => Resource stays Deleting.
            var run1 = await gc.RunGarbageCollectionAsync();
            var item1 = Assert.Single(run1.Items, i => i.ResourceId == resId);
            Assert.False(item1.Completed);
            Assert.Equal(ResourceStatus.Deleting, item1.FinalStatus);
            Assert.Equal(1, item1.VerifiedObjectsDeletedCount);
            Assert.Equal(2, item1.FailedObjectsCount);
            Assert.Equal(1000, item1.LogicalReclaimedBytes);

            // Attempts 2 & 3 still fail => reaches MaxDeleteRetries (3).
            var run2 = await gc.RetryDeletingResourcesAsync();
            Assert.Equal(0, Assert.Single(run2.Items, i => i.ResourceId == resId).LogicalReclaimedBytes);
            var run3 = await gc.RetryDeletingResourcesAsync();
            Assert.Equal(0, Assert.Single(run3.Items, i => i.ResourceId == resId).LogicalReclaimedBytes);

            // Normal retry skips maxed resource.
            var skippedRun = await gc.RetryDeletingResourcesAsync(forceRetryMaxed: false);
            Assert.True(skippedRun.ExhaustedRetrySkippedCount >= 1);
            Assert.DoesNotContain(skippedRun.Items, i => i.ResourceId == resId);

            // Force admin retry with S3 recovered => counts ONLY key2 (2000), never double-counts key1 (1000) or Expected (0).
            failKey2 = false;
            failExpected = false;
            var run4 = await gc.RetryDeletingResourcesAsync(forceRetryMaxed: true);
            var item4 = Assert.Single(run4.Items, i => i.ResourceId == resId);
            Assert.True(item4.Completed);
            Assert.Equal(ResourceStatus.Deleted, item4.FinalStatus);
            Assert.Equal(1, item4.VerifiedObjectsDeletedCount);
            Assert.Equal(1, item4.ExpectedObjectsClearedCount);
            Assert.Equal(2000, item4.LogicalReclaimedBytes);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ConcurrentGcAndRetry_SameResourceId_SerializedWithoutDuplicateDeletes_5B_I5()
    {
        var scope = "GC5-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var setupDb = CreateContext();
            await setupDb.Database.MigrateAsync();

            var (resId, attId, key1, key2) = await SeedTwoObjectReadyImageAsync(setupDb, clock, scope);
            var registry = new ResourceRegistryService(setupDb, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(setupDb, clock);
            var lifecycle = new ResourceLifecycleService(setupDb, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);

            var sharedTracker = new ActiveGcResourceTracker();
            var deleteCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var firstDeleteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.DeleteObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(async callInfo =>
                {
                    var key = callInfo.ArgAt<string>(0);
                    deleteCounts.AddOrUpdate(key, 1, (_, c) => c + 1);
                    if (key == key1)
                    {
                        firstDeleteEntered.TrySetResult();
                        await releaseFirstDelete.Task;
                    }

                    return new ObjectDeleteResult(key, 204, null);
                });

            var runATask = Task.Run(async () =>
            {
                await using var dbA = CreateContext();
                var gcA = CreateGcService(dbA, storage, clock, tracker: sharedTracker);
                return await gcA.RunGarbageCollectionAsync();
            });

            await firstDeleteEntered.Task;

            // While Run A is mid-delete on resId, Run B (RetryDeletingResourcesAsync) runs concurrently on the same shared tracker.
            await using var dbB = CreateContext();
            var gcB = CreateGcService(dbB, storage, clock, tracker: sharedTracker);
            var runB = await gcB.RetryDeletingResourcesAsync();

            Assert.True(runB.SkippedInProgressCount >= 1);
            Assert.Contains(runB.Items, i => i.ResourceId == resId && i.SkippedInProgress);

            releaseFirstDelete.SetResult();
            var runA = await runATask;

            Assert.Equal(1, deleteCounts[key1]);
            Assert.Equal(1, deleteCounts[key2]);
            Assert.Contains(runA.Items, i => i.ResourceId == resId && i.Completed);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task InventoryBoundaryValidation_RejectsCrossResourceKey_ZeroDeletes_5B_I6()
    {
        var scope = "GC6-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (resId, attId, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            var otherResourceId = Guid.NewGuid();
            var foreignKey = $"poc_lab/mxh/{scope}/images/{otherResourceId:N}/foreign.webp";

            db.ResourceObjects.Add(new ResourceObject
            {
                Id = Guid.NewGuid(),
                ResourceId = resId,
                ObjectKey = foreignKey,
                Role = "foreign",
                ContentType = "image/webp",
                IsRequired = false,
                Status = ResourceObjectStatus.Verified,
                SizeBytes = 500,
                OutputHash = NewSha256Hex(),
                CreatedAtUtc = clock.GetUtcNow()
            });
            await db.SaveChangesAsync();

            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);

            var storage = Substitute.For<IObjectStorageAdapter>();
            var gc = CreateGcService(db, storage, clock);
            var report = await gc.RunGarbageCollectionAsync();

            // Zero S3 deletes allowed when any inventory key violates exact resource boundary.
            await storage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);
            var item = Assert.Single(report.Items, i => i.ResourceId == resId);
            Assert.True(item.ValidationFailed);
            Assert.Equal(ResourceStatus.PendingDeletion, item.FinalStatus);

            var row = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == resId);
            Assert.Equal(ResourceStatus.PendingDeletion, row.Status);
            Assert.Contains("InventoryBoundaryValidationFailed", row.LastDeleteError);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task SqlClaimAbortedByConcurrentRestore_ZeroS3Deletes_5B_I7()
    {
        var scope = "GC7-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var setupDb = CreateContext();
            await setupDb.Database.MigrateAsync();

            var (resId, attId, _, _) = await SeedTwoObjectReadyImageAsync(setupDb, clock, scope);
            var setupLifecycle = new ResourceLifecycleService(
                setupDb,
                new ResourceRegistryService(setupDb, clock),
                Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()),
                clock);
            await setupLifecycle.SoftDeleteAttachmentAsync(attId);
            clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));

            // Tx1 holds row lock on PendingDeletion resource; meanwhile GC starts and waits on lock.
            await using var lockDb = CreateContext();
            var lockRegistry = new ResourceRegistryService(lockDb, clock);
            var lockRegistryObjectRegistry = new ResourceObjectRegistryService(lockDb, clock);
            await using var lockTx = await lockDb.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var locked = await lockRegistry.LockResourceByIdAsync(resId);
            Assert.NotNull(locked);

            var storage = Substitute.For<IObjectStorageAdapter>();
            var gcTask = Task.Run(async () =>
            {
                await using var gcDb = CreateContext();
                var gc = CreateGcService(gcDb, storage, clock);
                return await gc.RunGarbageCollectionAsync();
            });

            await Task.Delay(300);

            // Simulate concurrent reuse/restore moving Resource back to Ready before GC claim commits.
            locked!.Status = ResourceStatus.Ready;
            locked.PendingDeletionSinceUtc = null;
            await lockDb.SaveChangesAsync();
            await lockTx.CommitAsync();

            var report = await gcTask;

            await storage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);
            Assert.Equal(0, report.ClaimedCount);
            Assert.True(report.SkippedNotEligibleCount >= 1);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UnavailableVerification_404MarksUnavailable_403TimeoutInconclusive_ConcurrentDeletingNotOverwritten_5B_I8()
    {
        var scope = "GC8-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (resId, _, key1, key2) = await SeedTwoObjectReadyImageAsync(db, clock, scope);

            // Case A: 403 Forbidden or Timeout => InconclusiveTransientError, Resource stays Ready.
            var storage403 = Substitute.For<IObjectStorageAdapter>();
            storage403.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<ObjectHeadResult?>(_ => throw new AmazonS3Exception("AccessDenied") { StatusCode = HttpStatusCode.Forbidden });

            var verifier403 = new ResourceAvailabilityVerificationService(
                db,
                new ResourceRegistryService(db, clock),
                storage403,
                clock,
                NullLogger<ResourceAvailabilityVerificationService>.Instance);

            var res403 = await verifier403.VerifyResourceAvailabilityAsync(resId);
            Assert.Equal(AvailabilityVerificationOutcome.InconclusiveTransientError, res403.Outcome);
            Assert.Equal(ResourceStatus.Ready, (await db.Resources.AsNoTracking().SingleAsync(r => r.Id == resId)).Status);

            var storageTimeout = Substitute.For<IObjectStorageAdapter>();
            storageTimeout.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<ObjectHeadResult?>(_ => throw new TimeoutException("S3 HEAD timed out"));

            var verifierTimeout = new ResourceAvailabilityVerificationService(
                db,
                new ResourceRegistryService(db, clock),
                storageTimeout,
                clock,
                NullLogger<ResourceAvailabilityVerificationService>.Instance);
            Assert.Equal(AvailabilityVerificationOutcome.InconclusiveTransientError, (await verifierTimeout.VerifyResourceAvailabilityAsync(resId)).Outcome);

            // Case B: Confirmed 404 while Ready => Marks Unavailable with reason.
            var storage404 = Substitute.For<IObjectStorageAdapter>();
            storage404.HeadObjectAsync(key1, Arg.Any<CancellationToken>())
                .Returns(new ObjectHeadResult(key1, 1000, "image/webp", "\"e1\""));
            storage404.HeadObjectAsync(key2, Arg.Any<CancellationToken>())
                .Returns((ObjectHeadResult?)null);

            var verifier404 = new ResourceAvailabilityVerificationService(
                db,
                new ResourceRegistryService(db, clock),
                storage404,
                clock,
                NullLogger<ResourceAvailabilityVerificationService>.Instance);

            var marked = await verifier404.VerifyResourceAvailabilityAsync(resId);
            Assert.Equal(AvailabilityVerificationOutcome.MarkedUnavailable, marked.Outcome);
            Assert.Equal(ResourceStatus.Unavailable, marked.CurrentStatus);
            Assert.Equal(key2, marked.MissingObjectKey);

            // Case C: Concurrent transition to Deleting while HEAD 404 is in flight => row-lock recheck prevents overwriting Deleting.
            var (resRaceId, _, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            var storageRace = Substitute.For<IObjectStorageAdapter>();
            storageRace.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    await using var raceDb = CreateContext();
                    await raceDb.Resources
                        .Where(r => r.Id == resRaceId)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ResourceStatus.Deleting));
                    return (ObjectHeadResult?)null;
                });

            var verifierRace = new ResourceAvailabilityVerificationService(
                db,
                new ResourceRegistryService(db, clock),
                storageRace,
                clock,
                NullLogger<ResourceAvailabilityVerificationService>.Instance);

            var raceResult = await verifierRace.VerifyResourceAvailabilityAsync(resRaceId);
            Assert.Equal(AvailabilityVerificationOutcome.StatusChangedConcurrently, raceResult.Outcome);
            Assert.Equal(ResourceStatus.Deleting, raceResult.CurrentStatus);
            Assert.Equal(ResourceStatus.Deleting, (await db.Resources.AsNoTracking().SingleAsync(r => r.Id == resRaceId)).Status);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [Fact]
    public void DedicatedDatabaseGuard_AllowsOnlyLifecycleTestDatabase()
    {
        ResourceLifecycleSqlServerTests.ValidateDedicatedDatabaseName("ResourceLabDb_LifecycleTests");
        ValidateDedicatedDatabaseName("resourcelabdb_lifecycletests");

        Assert.Throws<InvalidOperationException>(() => ValidateDedicatedDatabaseName("ResourceLabDb"));
        Assert.Throws<InvalidOperationException>(() => ValidateDedicatedDatabaseName("CrmCommunity"));
        Assert.Throws<InvalidOperationException>(() => ValidateDedicatedDatabaseName("master"));
        Assert.Throws<InvalidOperationException>(() => ValidateDedicatedDatabaseName(""));
        Assert.Throws<InvalidOperationException>(() => ResourceLifecycleSqlServerTests.ValidateDedicatedDatabaseName("ResourceLabDb"));
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task RetryReconcile_HeadVerification_Reconciles404AfterSqlFailure_DoesNotTreat403OrTimeoutAsMissing_REV_5B_01()
    {
        var scope = "GC9-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (resId, _, key1, key2) = await SeedTwoObjectReadyImageAsync(db, clock, scope, 1000, 2000);
            var key3 = $"poc_lab/mxh/{scope}/images/{resId:N}/extra.webp";
            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            await registryObjectRegistry.RecordExpectedObjectsAsync(resId, [new ExpectedResourceObject(key3, "extra", "image/webp", false)]);
            await registryObjectRegistry.MarkObjectStoredAsync(resId, key3, 500, NewSha256Hex());
            await registryObjectRegistry.MarkObjectVerifiedAsync(resId, key3);

            // Simulate prior SQL failure after DELETE: Resource is Deleting, all 3 objects are still DeletePending.
            await db.Resources.Where(r => r.Id == resId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ResourceStatus.Deleting)
                .SetProperty(r => r.DeleteAttemptCount, 1));
            await db.ResourceObjects.Where(o => o.ResourceId == resId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, ResourceObjectStatus.DeletePending));

            // key1: already gone on S3 (404) -> should reconcile with 0 DeleteObjectAsync calls.
            // key2: 403 on Retry 1, Timeout on Retry 2, then 404 on Retry 3.
            // key3: still exists on S3 -> DeleteObjectAsync -> post-HEAD 404.
            var key2Mode = "403";
            var key3Exists = true;
            var deleteCalls = new List<string>();

            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var key = callInfo.ArgAt<string>(0);
                    if (key == key1)
                    {
                        return Task.FromResult<ObjectHeadResult?>(null);
                    }

                    if (key == key2)
                    {
                        return key2Mode switch
                        {
                            "403" => throw new AmazonS3Exception("AccessDenied") { StatusCode = HttpStatusCode.Forbidden },
                            "timeout" => throw new TimeoutException("HEAD timed out"),
                            _ => Task.FromResult<ObjectHeadResult?>(null)
                        };
                    }

                    if (key == key3)
                    {
                        return key3Exists
                            ? Task.FromResult<ObjectHeadResult?>(new ObjectHeadResult(key3, 500, "image/webp", "\"e3\""))
                            : Task.FromResult<ObjectHeadResult?>(null);
                    }

                    return Task.FromResult<ObjectHeadResult?>(null);
                });

            storage.DeleteObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var key = callInfo.ArgAt<string>(0);
                    deleteCalls.Add(key);
                    if (key == key3)
                    {
                        key3Exists = false;
                    }

                    return Task.FromResult(new ObjectDeleteResult(key, 204, null));
                });

            var gc = CreateGcService(db, storage, clock, new LifecycleOptions { PhysicalDeleteEnabled = true, MaxDeleteRetries = 3 });

            // Retry 1 (Attempt 2): key1 reconciled via 404 (1000), key3 deleted + post-HEAD 404 (500), key2 throws 403 -> Deleting.
            var r1 = await gc.RetryDeletingResourcesAsync();
            var item1 = Assert.Single(r1.Items, i => i.ResourceId == resId);
            Assert.False(item1.Completed);
            Assert.Equal(ResourceStatus.Deleting, item1.FinalStatus);
            Assert.Equal(1500, item1.LogicalReclaimedBytes);
            Assert.Single(deleteCalls);
            Assert.Equal(key3, deleteCalls[0]);

            // Retry 2 (Attempt 3): key2 throws Timeout -> must NOT mark Deleted, must NOT double-count key1/key3.
            key2Mode = "timeout";
            var r2 = await gc.RetryDeletingResourcesAsync();
            var item2 = Assert.Single(r2.Items, i => i.ResourceId == resId);
            Assert.False(item2.Completed);
            Assert.Equal(ResourceStatus.Deleting, item2.FinalStatus);
            Assert.Equal(0, item2.LogicalReclaimedBytes);

            // Retry 3 (forceRetryMaxed = true): key2 now 404 -> reconciled (2000) without DeleteObjectAsync, Resource -> Deleted.
            key2Mode = "404";
            var r3 = await gc.RetryDeletingResourcesAsync(forceRetryMaxed: true);
            var item3 = Assert.Single(r3.Items, i => i.ResourceId == resId);
            Assert.True(item3.Completed);
            Assert.Equal(ResourceStatus.Deleted, item3.FinalStatus);
            Assert.Equal(2000, item3.LogicalReclaimedBytes);
            Assert.Single(deleteCalls); // Still only key3 ever called DeleteObjectAsync.
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task BatchSelection_DoesNotStarveEligibleOrRetryableResources_REV_5B_02()
    {
        var scope = "GC10-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);

            // Seed 3 older blocked resources: (1) Held PendingDeletion, (2) Retained SoftDeleted, (3) Un-graced Failed.
            var (heldId, heldAtt, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            await lifecycle.ReleaseAttachmentAsync(heldAtt, allowEarlyRelease: true);
            await lifecycle.SetResourceHoldAsync(heldId, true, null, "Hold blocker");

            var (retainedId, retainedAtt, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            await lifecycle.SoftDeleteAttachmentAsync(retainedAtt);

            var failedRes = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                "mxh", scope, ResourceObjectType.Documents, NewSha256Hex(), 1024, "doc-pdf-lossless", "1", "post-f", scope, "f.pdf"));
            await registry.MarkFailedAsync(failedRes.ResourceId);

            // Advance 1 minute -> failed still within 1h grace, retained still within 7d retention.
            clock.Advance(TimeSpan.FromMinutes(1));

            // Seed 1 newer eligible PendingDeletion resource.
            var (eligibleId, eligibleAtt, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            await lifecycle.ReleaseAttachmentAsync(eligibleAtt, allowEarlyRelease: true);

            var storage = Substitute.For<IObjectStorageAdapter>();
            storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns((ObjectHeadResult?)null);
            storage.DeleteObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => Task.FromResult(new ObjectDeleteResult(callInfo.ArgAt<string>(0), 204, null)));

            var gc = CreateGcService(db, storage, clock, new LifecycleOptions
            {
                PhysicalDeleteEnabled = true,
                DeleteBatchSize = 1,
                MaxDeleteRetries = 3
            });

            // Dry-run with maxCount = 1 must still find the newer eligible resource.
            var preview = await gc.PreviewEligibleForGcAsync(maxCount: 1);
            Assert.Contains(preview.Eligible, e => e.ResourceId == eligibleId);

            // GC with maxBatchSize = 1 must NOT be starved by the 3 older blocked resources.
            var gcReport = await gc.RunGarbageCollectionAsync(maxBatchSize: 1);
            Assert.Equal(1, gcReport.CompletedCount);
            Assert.Contains(gcReport.Items, i => i.ResourceId == eligibleId && i.Completed);

            // Now seed 2 older exhausted Deleting resources (attempt=3) + 1 newer retryable Deleting resource (attempt=1).
            var (ex1, ex1Att, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            await lifecycle.ReleaseAttachmentAsync(ex1Att, allowEarlyRelease: true);
            await db.Resources.Where(r => r.Id == ex1).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ResourceStatus.Deleting)
                .SetProperty(r => r.DeleteAttemptCount, 3));

            var (ex2, ex2Att, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            await lifecycle.ReleaseAttachmentAsync(ex2Att, allowEarlyRelease: true);
            await db.Resources.Where(r => r.Id == ex2).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ResourceStatus.Deleting)
                .SetProperty(r => r.DeleteAttemptCount, 3));

            clock.Advance(TimeSpan.FromSeconds(5));
            var (retryableId, retryableAtt, _, _) = await SeedTwoObjectReadyImageAsync(db, clock, scope);
            await lifecycle.ReleaseAttachmentAsync(retryableAtt, allowEarlyRelease: true);
            await db.Resources.Where(r => r.Id == retryableId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ResourceStatus.Deleting)
                .SetProperty(r => r.DeleteAttemptCount, 1));
            await db.ResourceObjects.Where(o => o.ResourceId == retryableId).ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, ResourceObjectStatus.DeletePending));

            var retryReport = await gc.RetryDeletingResourcesAsync(forceRetryMaxed: false, maxBatchSize: 1);
            Assert.True(retryReport.ExhaustedRetrySkippedCount >= 2);
            Assert.Equal(1, retryReport.CompletedCount);
            Assert.Contains(retryReport.Items, i => i.ResourceId == retryableId && i.Completed);
            Assert.Equal(ResourceStatus.Deleting, (await db.Resources.AsNoTracking().SingleAsync(r => r.Id == ex1)).Status);
            Assert.Equal(ResourceStatus.Deleting, (await db.Resources.AsNoTracking().SingleAsync(r => r.Id == ex2)).Status);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }
}
