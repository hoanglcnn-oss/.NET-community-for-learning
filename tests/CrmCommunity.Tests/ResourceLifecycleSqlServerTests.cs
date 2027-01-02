using System.Data;
using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Lifecycle;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Tests;

[Collection("LifecycleSqlTests")]
public sealed class ResourceLifecycleSqlServerTests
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
                $"Lifecycle SQL tests are strictly restricted to '{DedicatedLifecycleDatabase}', got '{catalog}'.");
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

    private static async Task<(Guid ResourceId, Guid AttachmentId)> SeedReadyResourceAsync(
        ResourceLabDbContext db,
        TimeProvider timeProvider,
        string scope,
        string hash,
        string contextId = "post-1")
    {
        var registry = new ResourceRegistryService(db, timeProvider);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, timeProvider);
        var req = new ReserveResourceRequest("mxh", scope, ResourceObjectType.Images, hash, 2048, "image-adaptive", "1", contextId, scope, "photo.jpg");
        var res = await registry.ReserveOrReuseAsync(req);
        var key = $"poc_lab/mxh/{scope}/images/{res.ResourceId:N}/full.webp";
        await registryObjectRegistry.RecordExpectedObjectsAsync(res.ResourceId, [new ExpectedResourceObject(key, "full", "image/webp", true, ImageRoleFlagsExtensions.All, 800, 600)]);
        await registryObjectRegistry.MarkObjectStoredAsync(res.ResourceId, key, 1024, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(res.ResourceId, key);
        var attId = await registry.MarkReadyAsync(res.ResourceId, contextId, scope, "photo.jpg", expectedRequiredCount: 1);
        return (res.ResourceId, attId);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task SoftDelete_And_Restore_MultiReference_StateMachine_5A_I1()
    {
        var scope = "LC1-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var hash = NewSha256Hex();
            var (resourceId, att1) = await SeedReadyResourceAsync(db, clock, scope, hash, "post-1");

            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var reuse = await registry.ReserveOrReuseAsync(
                new ReserveResourceRequest("mxh", scope, ResourceObjectType.Images, hash, 2048, "image-adaptive", "1", "post-2", scope, "photo2.jpg"));
            var att2 = reuse.AttachmentId!.Value;

            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);

            // Soft-delete 1st attachment: 2nd is still Active => Resource remains Ready.
            var sd1 = await lifecycle.SoftDeleteAttachmentAsync(att1);
            Assert.Equal(AttachmentMutationOutcome.SoftDeleted, sd1.Outcome);
            Assert.Equal(ResourceAttachmentStatus.SoftDeleted, sd1.AttachmentStatus);
            Assert.Equal(ResourceStatus.Ready, sd1.ResourceStatus);
            Assert.Equal(clock.GetUtcNow().AddDays(7), sd1.RetainUntilUtc);

            var eligWhileReady = await lifecycle.EvaluateGcEligibilityAsync(resourceId);
            Assert.False(eligWhileReady.IsEligible);
            Assert.Equal(GcBlockReason.StatusNotEligible, eligWhileReady.BlockReason);

            // Soft-delete 2nd attachment: 0 Active => Resource moves Ready -> PendingDeletion, still protected by retention.
            var sd2 = await lifecycle.SoftDeleteAttachmentAsync(att2);
            Assert.Equal(AttachmentMutationOutcome.SoftDeleted, sd2.Outcome);
            Assert.Equal(ResourceStatus.PendingDeletion, sd2.ResourceStatus);

            var eligWhileRetained = await lifecycle.EvaluateGcEligibilityAsync(resourceId);
            Assert.False(eligWhileRetained.IsEligible);
            Assert.Equal(GcBlockReason.HasRetainedReferences, eligWhileRetained.BlockReason);
            Assert.Equal(2, eligWhileRetained.RetainedSoftDeletedCount);

            // Restore att1 before 7-day expiry => Resource moves PendingDeletion -> Ready, PendingDeletionSinceUtc cleared.
            clock.Advance(TimeSpan.FromDays(3));
            var restored = await lifecycle.RestoreAttachmentAsync(att1);
            Assert.Equal(AttachmentMutationOutcome.Restored, restored.Outcome);
            Assert.Equal(ResourceAttachmentStatus.Active, restored.AttachmentStatus);
            Assert.Equal(ResourceStatus.Ready, restored.ResourceStatus);

            var resRow = await db.Resources.AsNoTracking().SingleAsync(r => r.Id == resourceId);
            Assert.Null(resRow.PendingDeletionSinceUtc);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DemandDrivenExpiry_TransitionsExpiredSoftDeletedToReleased_AndBlocksDirectRestore_5A_I2()
    {
        var scope = "LC2-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var hash = NewSha256Hex();
            var (resourceId, att1) = await SeedReadyResourceAsync(db, clock, scope, hash, "post-1");
            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var att2 = (await registry.ReserveOrReuseAsync(
                new ReserveResourceRequest("mxh", scope, ResourceObjectType.Images, hash, 2048, "image-adaptive", "1", "post-2", scope, "p2.jpg"))).AttachmentId!.Value;

            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lifecycle.SoftDeleteAttachmentAsync(att1);
            await lifecycle.SoftDeleteAttachmentAsync(att2);

            // Advance past 7-day recovery window without any background timer.
            clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));

            // Direct Restore on att1 materializes expiry -> ExpiredAndReleased, cannot restore.
            var restoreAfterExpiry = await lifecycle.RestoreAttachmentAsync(att1);
            Assert.Equal(AttachmentMutationOutcome.ExpiredAndReleased, restoreAfterExpiry.Outcome);
            Assert.Equal(ResourceAttachmentStatus.Released, restoreAfterExpiry.AttachmentStatus);

            // Attempting Restore again on Released attachment -> CannotRestoreReleased.
            var restoreAgain = await lifecycle.RestoreAttachmentAsync(att1);
            Assert.Equal(AttachmentMutationOutcome.CannotRestoreReleased, restoreAgain.Outcome);

            // Demand-driven sweep on a separate expired SoftDeleted resource releases its expired attachments.
            var (res2Id, att3) = await SeedReadyResourceAsync(db, clock, scope, NewSha256Hex(), "post-3");
            await lifecycle.SoftDeleteAttachmentAsync(att3);
            clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));

            var summary = await lifecycle.ExpireRetainedAttachmentsAsync();
            Assert.True(summary.AttachmentsReleased >= 1);

            var eligAfterExpiry = await lifecycle.EvaluateGcEligibilityAsync(resourceId);
            Assert.True(eligAfterExpiry.IsEligible);
            Assert.Equal(GcBlockReason.None, eligAfterExpiry.BlockReason);
            Assert.Equal(0, eligAfterExpiry.RetainedSoftDeletedCount);

            var eligRes2AfterExpiry = await lifecycle.EvaluateGcEligibilityAsync(res2Id);
            Assert.True(eligRes2AfterExpiry.IsEligible);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task EarlyRelease_RequiresOwnerPrivilege_5A_I3()
    {
        var scope = "LC3-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var (resourceId, attId) = await SeedReadyResourceAsync(db, clock, scope, NewSha256Hex());

            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);

            await lifecycle.SoftDeleteAttachmentAsync(attId);

            // Non-owner cannot bypass 7-day retention.
            var nonOwnerRelease = await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: false);
            Assert.Equal(AttachmentMutationOutcome.EarlyReleaseForbidden, nonOwnerRelease.Outcome);
            Assert.Equal(ResourceAttachmentStatus.SoftDeleted, nonOwnerRelease.AttachmentStatus);

            // Owner can explicitly bypass retention -> Released -> immediately GC eligible.
            var ownerRelease = await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);
            Assert.Equal(AttachmentMutationOutcome.Released, ownerRelease.Outcome);
            Assert.Equal(ResourceAttachmentStatus.Released, ownerRelease.AttachmentStatus);
            Assert.Equal(ResourceStatus.PendingDeletion, ownerRelease.ResourceStatus);

            var elig = await lifecycle.EvaluateGcEligibilityAsync(resourceId);
            Assert.True(elig.IsEligible);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task Holds_And_FailedResources_RespectRefsHoldsJobsAndGrace_5A_I4()
    {
        var scope = "LC4-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero));
            await using var db = CreateContext();
            await db.Database.MigrateAsync();

            var registry = new ResourceRegistryService(db, clock);
            var registryObjectRegistry = new ResourceObjectRegistryService(db, clock);
            var lifecycle = new ResourceLifecycleService(db, registry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);

            // Case A: PendingDeletion blocked by timed Hold until expiry.
            var (readyResId, attId) = await SeedReadyResourceAsync(db, clock, scope, NewSha256Hex());
            await lifecycle.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);
            var holdUntil = clock.GetUtcNow().AddHours(2);
            var holdRes = await lifecycle.SetResourceHoldAsync(readyResId, true, holdUntil, "Audit hold");
            Assert.True(holdRes.Updated);

            var eligOnHold = await lifecycle.EvaluateGcEligibilityAsync(readyResId);
            Assert.False(eligOnHold.IsEligible);
            Assert.Equal(GcBlockReason.OnHold, eligOnHold.BlockReason);

            clock.Advance(TimeSpan.FromHours(3));
            var eligAfterHold = await lifecycle.EvaluateGcEligibilityAsync(readyResId);
            Assert.True(eligAfterHold.IsEligible);

            // Case B: Failed resource respects active jobs, holds, and 1-hour FailedGracePeriod.
            var jobId = Guid.NewGuid();
            var vidReserve = await registry.ReserveVideoOrReuseAsync(
                new ReserveResourceRequest("mxh", scope, ResourceObjectType.Videos, NewSha256Hex(), 4096, "video-hls-h264", "1", "post-v", scope, "clip.mp4"),
                jobId,
                "VideoHls",
                $"processing/{jobId:N}",
                "owner@demo.local");
            var failedResId = vidReserve.ResourceId;

            // Mark Resource Failed while job is still Queued -> blocked by HasConflictingJob.
            await registry.MarkFailedAsync(failedResId);
            var eligWithJob = await lifecycle.EvaluateGcEligibilityAsync(failedResId);
            Assert.False(eligWithJob.IsEligible);
            Assert.Equal(GcBlockReason.HasConflictingJob, eligWithJob.BlockReason);

            // Transition job to Failed -> now blocked by FailedGracePeriodNotElapsed (1h).
            var jobEntity = await db.ResourceJobs.SingleAsync(j => j.Id == jobId);
            jobEntity.Status = ResourceJobStatus.Failed;
            await db.SaveChangesAsync();

            var eligBeforeGrace = await lifecycle.EvaluateGcEligibilityAsync(failedResId);
            Assert.False(eligBeforeGrace.IsEligible);
            Assert.Equal(GcBlockReason.FailedGracePeriodNotElapsed, eligBeforeGrace.BlockReason);

            // Put on hold, advance past 1h grace -> still blocked by OnHold.
            await lifecycle.SetResourceHoldAsync(failedResId, true, null, "Investigating failure");
            clock.Advance(TimeSpan.FromHours(2));
            var eligFailedOnHold = await lifecycle.EvaluateGcEligibilityAsync(failedResId);
            Assert.False(eligFailedOnHold.IsEligible);
            Assert.Equal(GcBlockReason.OnHold, eligFailedOnHold.BlockReason);

            // Clear hold and advance past FailedGracePeriod -> now eligible.
            await lifecycle.SetResourceHoldAsync(failedResId, false);
            clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
            var eligFailedClear = await lifecycle.EvaluateGcEligibilityAsync(failedResId);
            Assert.True(eligFailedClear.IsEligible);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task SharedRowLock_SerializesRestoreAndReuseAgainstDeletingClaim_5A_I5()
    {
        var scope = "LC5-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero));
            await using var setupDb = CreateContext();
            await setupDb.Database.MigrateAsync();

            var hash = NewSha256Hex();
            var (resourceId, attId) = await SeedReadyResourceAsync(setupDb, clock, scope, hash);
            var setupRegistry = new ResourceRegistryService(setupDb, clock);
            var setupRegistryObjectRegistry = new ResourceObjectRegistryService(setupDb, clock);
            var setupLifecycle = new ResourceLifecycleService(setupDb, setupRegistry, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await setupLifecycle.SoftDeleteAttachmentAsync(attId);

            // Tx1 simulates GC Claim acquiring UPDLOCK, ROWLOCK on the PendingDeletion resource.
            await using var claimDb = CreateContext();
            var claimRegistry = new ResourceRegistryService(claimDb, clock);
            var claimRegistryObjectRegistry = new ResourceObjectRegistryService(claimDb, clock);
            await using var claimTx = await claimDb.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var lockedResource = await claimRegistry.LockResourceByIdAsync(resourceId);
            Assert.NotNull(lockedResource);
            Assert.Equal(ResourceStatus.PendingDeletion, lockedResource!.Status);

            // While Tx1 holds the row lock, launch Restore AND ReserveOrReuse concurrently.
            var restoreTask = Task.Run(async () =>
            {
                await using var restoreDb = CreateContext();
                var reg = new ResourceRegistryService(restoreDb, clock);
                var regObjectRegistry = new ResourceObjectRegistryService(restoreDb, clock);
                var lc = new ResourceLifecycleService(restoreDb, reg, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
                return await lc.RestoreAttachmentAsync(attId);
            });

            var reuseTask = Task.Run(async () =>
            {
                await using var reuseDb = CreateContext();
                var reg = new ResourceRegistryService(reuseDb, clock);
                var regObjectRegistry = new ResourceObjectRegistryService(reuseDb, clock);
                return await reg.ReserveOrReuseAsync(
                    new ReserveResourceRequest("mxh", scope, ResourceObjectType.Images, hash, 2048, "image-adaptive", "1", "post-new", scope, "new.jpg"));
            });

            await Task.Delay(300);
            Assert.False(restoreTask.IsCompleted);
            Assert.False(reuseTask.IsCompleted);

            // Tx1 transitions PendingDeletion -> Deleting and commits.
            lockedResource.Status = ResourceStatus.Deleting;
            lockedResource.DeleteClaimedAtUtc = clock.GetUtcNow();
            await claimDb.SaveChangesAsync();
            await claimTx.CommitAsync();

            var restoreResult = await restoreTask;
            var reuseResult = await reuseTask;

            Assert.Equal(AttachmentMutationOutcome.ResourceNotRestorable, restoreResult.Outcome);
            Assert.Equal(ResourceStatus.Deleting, restoreResult.ResourceStatus);

            Assert.Equal(ReservationOutcome.ReservedNew, reuseResult.Outcome);
            Assert.NotEqual(resourceId, reuseResult.ResourceId);

            await using var verifyDb = CreateContext();
            var claimedRow = await verifyDb.Resources.AsNoTracking().SingleAsync(r => r.Id == resourceId);
            Assert.Equal(ResourceStatus.Deleting, claimedRow.Status);
            Assert.Equal(0, await verifyDb.Attachments.CountAsync(a => a.ResourceId == resourceId && a.Status == ResourceAttachmentStatus.Active));
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ConcurrentReserveAndLifecycleMutations_PreserveSqlInvariants_5A_I6()
    {
        var scope = "LC6-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero));
            await using var setupDb = CreateContext();
            await setupDb.Database.MigrateAsync();

            var hash = NewSha256Hex();
            var (resourceId, attId) = await SeedReadyResourceAsync(setupDb, clock, scope, hash);
            var setupLifecycle = new ResourceLifecycleService(
                setupDb,
                new ResourceRegistryService(setupDb, clock),
                Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()),
                clock);
            await setupLifecycle.SoftDeleteAttachmentAsync(attId);

            using var barrier = new Barrier(3);

            var tReserve = Task.Run(async () =>
            {
                await using var db = CreateContext();
                var reg = new ResourceRegistryService(db, clock);
                var regObjectRegistry = new ResourceObjectRegistryService(db, clock);
                barrier.SignalAndWait();
                return await reg.ReserveOrReuseAsync(
                    new ReserveResourceRequest("mxh", scope, ResourceObjectType.Images, hash, 2048, "image-adaptive", "1", "post-race", scope, "race.jpg"));
            });

            var tRelease = Task.Run(async () =>
            {
                await using var db = CreateContext();
                var reg = new ResourceRegistryService(db, clock);
                var regObjectRegistry = new ResourceObjectRegistryService(db, clock);
                var lc = new ResourceLifecycleService(db, reg, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
                barrier.SignalAndWait();
                return await lc.ReleaseAttachmentAsync(attId, allowEarlyRelease: true);
            });

            var tHold = Task.Run(async () =>
            {
                await using var db = CreateContext();
                var reg = new ResourceRegistryService(db, clock);
                var regObjectRegistry = new ResourceObjectRegistryService(db, clock);
                var lc = new ResourceLifecycleService(db, reg, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
                barrier.SignalAndWait();
                return await lc.SetResourceHoldAsync(resourceId, true, null, "Race hold");
            });

            await Task.WhenAll(tReserve, tRelease, tHold);

            await using var verifyDb = CreateContext();
            var finalResource = await verifyDb.Resources.AsNoTracking().SingleAsync(r => r.Id == resourceId);
            var activeCount = await verifyDb.Attachments.CountAsync(a => a.ResourceId == resourceId && a.Status == ResourceAttachmentStatus.Active);

            Assert.Equal(1, activeCount);
            Assert.Equal(ResourceStatus.Ready, finalResource.Status);
            Assert.True(finalResource.IsOnHold);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task RowLockReads_RefreshStaleTrackedResourceAndAttachments_AcrossTwoDbContexts_REV_5A_01()
    {
        var scope = "REV5A1-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero));

            await using (var setupDb = CreateContext())
            {
                await setupDb.Database.MigrateAsync();
            }

            // Sub-case A: db1 pre-tracks Ready Resource + Active Attachment; db2 releases it; db1 must see Released/PendingDeletion.
            await using var db1A = CreateContext();
            var hashA = NewSha256Hex();
            var (resA, attA) = await SeedReadyResourceAsync(db1A, clock, scope, hashA, "post-rev-a");

            Assert.Contains(db1A.ChangeTracker.Entries<Resource>(), e => e.Entity.Id == resA && e.Entity.Status == ResourceStatus.Ready);
            Assert.Contains(db1A.ChangeTracker.Entries<ResourceAttachment>(), e => e.Entity.Id == attA && e.Entity.Status == ResourceAttachmentStatus.Active);

            await using (var db2A = CreateContext())
            {
                var reg2 = new ResourceRegistryService(db2A, clock);
                var reg2ObjectRegistry = new ResourceObjectRegistryService(db2A, clock);
                var lc2 = new ResourceLifecycleService(db2A, reg2, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
                var rel = await lc2.ReleaseAttachmentAsync(attA, allowEarlyRelease: true);
                Assert.Equal(AttachmentMutationOutcome.Released, rel.Outcome);
            }

            var reg1A = new ResourceRegistryService(db1A, clock);
            var reg1AObjectRegistry = new ResourceObjectRegistryService(db1A, clock);
            var lc1A = new ResourceLifecycleService(db1A, reg1A, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);

            var restoreStale = await lc1A.RestoreAttachmentAsync(attA);
            Assert.Equal(AttachmentMutationOutcome.CannotRestoreReleased, restoreStale.Outcome);
            Assert.Equal(ResourceAttachmentStatus.Released, restoreStale.AttachmentStatus);
            Assert.Equal(ResourceStatus.PendingDeletion, restoreStale.ResourceStatus);

            var softDeleteStale = await lc1A.SoftDeleteAttachmentAsync(attA);
            Assert.Equal(AttachmentMutationOutcome.AlreadyReleased, softDeleteStale.Outcome);

            // Sub-case B: db1 pre-tracks PendingDeletion Resource + SoftDeleted Attachment; db2 moves Resource to Deleting;
            // db1 must see Deleting and ReserveOrReuseAsync must create a brand-new Resource instead of restoring stale PendingDeletion.
            await using var db1B = CreateContext();
            var hashB = NewSha256Hex();
            var (resB, attB) = await SeedReadyResourceAsync(db1B, clock, scope, hashB, "post-rev-b");
            var reg1B = new ResourceRegistryService(db1B, clock);
            var reg1BObjectRegistry = new ResourceObjectRegistryService(db1B, clock);
            var lc1B = new ResourceLifecycleService(db1B, reg1B, Microsoft.Extensions.Options.Options.Create(new LifecycleOptions()), clock);
            await lc1B.SoftDeleteAttachmentAsync(attB);

            Assert.Contains(db1B.ChangeTracker.Entries<Resource>(), e => e.Entity.Id == resB && e.Entity.Status == ResourceStatus.PendingDeletion);

            await using (var db2B = CreateContext())
            {
                await db2B.Resources
                    .Where(r => r.Id == resB)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, ResourceStatus.Deleting)
                        .SetProperty(r => r.DeleteClaimedAtUtc, clock.GetUtcNow()));
            }

            var restoreDeleting = await lc1B.RestoreAttachmentAsync(attB);
            Assert.Equal(AttachmentMutationOutcome.ResourceNotRestorable, restoreDeleting.Outcome);
            Assert.Equal(ResourceStatus.Deleting, restoreDeleting.ResourceStatus);

            var reserveAfterDeleting = await reg1B.ReserveOrReuseAsync(
                new ReserveResourceRequest("mxh", scope, ResourceObjectType.Images, hashB, 2048, "image-adaptive", "1", "post-rev-b2", scope, "new.jpg"));
            Assert.Equal(ReservationOutcome.ReservedNew, reserveAfterDeleting.Outcome);
            Assert.NotEqual(resB, reserveAfterDeleting.ResourceId);
        }
        finally
        {
            await CleanupScopeAsync(scope);
        }
    }
}
