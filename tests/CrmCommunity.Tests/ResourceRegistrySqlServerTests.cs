using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Tests;

public sealed class ResourceRegistrySqlServerTests
{
    private static string GetConnectionString() =>
        Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
        ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";

    private static ResourceLabDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(
                GetConnectionString(),
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    private static string NewSha256Hex() =>
        Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));

    private static async Task RecordAndVerifyDummyObjectAsync(
        ResourceRegistryService service,
        ResourceObjectRegistryService serviceObjectRegistry,
        Guid resourceId,
        string scope)
    {
        var key = $"poc_lab/mxh/{scope}/images/{resourceId:N}/full.webp";
        await serviceObjectRegistry.RecordExpectedObjectsAsync(resourceId, [new ExpectedResourceObject(key, "full", "image/webp", true)]);
        await serviceObjectRegistry.MarkObjectStoredAsync(resourceId, key, 100, NewSha256Hex());
        await serviceObjectRegistry.MarkObjectVerifiedAsync(resourceId, key);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ReserveOrReuseAsync_ScopedDedup_ReusesReadyInSameScope_SeparatesDifferentScopeOrProfile()
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync();

        var service = new ResourceRegistryService(db, TimeProvider.System);
        var serviceObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var hash = NewSha256Hex();
        var scopeA = "LAB-" + Guid.NewGuid().ToString("N")[..8];
        var scopeB = "LAB-" + Guid.NewGuid().ToString("N")[..8];

        var req1 = new ReserveResourceRequest("mxh", scopeA, ResourceObjectType.Images, hash, 1024, "img-webp", "v1", "post-1", scopeA, "a.png");
        var res1 = await service.ReserveOrReuseAsync(req1);
        Assert.Equal(ReservationOutcome.ReservedNew, res1.Outcome);
        Assert.Equal(ResourceStatus.Pending, res1.ResourceStatus);

        await RecordAndVerifyDummyObjectAsync(service, serviceObjectRegistry, res1.ResourceId, scopeA);
        var att1 = await service.MarkReadyAsync(res1.ResourceId, "post-1", scopeA, "a.png", expectedRequiredCount: 1);
        Assert.NotEqual(Guid.Empty, att1);

        // Same module + scope + hash + profile => reuse Ready
        var req2 = req1 with { ContextId = "post-2", FileName = "renamed.png" };
        var res2 = await service.ReserveOrReuseAsync(req2);
        Assert.Equal(ReservationOutcome.ReusedReady, res2.Outcome);
        Assert.Equal(res1.ResourceId, res2.ResourceId);
        Assert.NotNull(res2.AttachmentId);
        Assert.NotEqual(att1, res2.AttachmentId);

        // Different scope => new Resource
        var resOtherScope = await service.ReserveOrReuseAsync(req1 with { OwnerScope = scopeB, ContextUnit = scopeB });
        Assert.Equal(ReservationOutcome.ReservedNew, resOtherScope.Outcome);
        Assert.NotEqual(res1.ResourceId, resOtherScope.ResourceId);

        // Different profile => new Resource
        var resOtherProfile = await service.ReserveOrReuseAsync(req1 with { ProfileVersion = "v2" });
        Assert.Equal(ReservationOutcome.ReservedNew, resOtherProfile.Outcome);
        Assert.NotEqual(res1.ResourceId, resOtherProfile.ResourceId);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ReserveOrReuseAsync_ConcurrentSameIdentity_CreatesSinglePendingResource()
    {
        await using (var setupDb = CreateContext())
        {
            await setupDb.Database.MigrateAsync();
        }

        var hash = NewSha256Hex();
        var scope = "CONC-" + Guid.NewGuid().ToString("N")[..8];
        var req = new ReserveResourceRequest("mxh", scope, ResourceObjectType.Images, hash, 2048, "img-webp", "v1", "post-c", scope, "c.png");

        using var barrier = new Barrier(2);
        var task1 = Task.Run(async () =>
        {
            await using var db1 = CreateContext();
            var svc1 = new ResourceRegistryService(db1, TimeProvider.System);
            var svc1ObjectRegistry = new ResourceObjectRegistryService(db1, TimeProvider.System);
            barrier.SignalAndWait();
            return await svc1.ReserveOrReuseAsync(req);
        });

        var task2 = Task.Run(async () =>
        {
            await using var db2 = CreateContext();
            var svc2 = new ResourceRegistryService(db2, TimeProvider.System);
            var svc2ObjectRegistry = new ResourceObjectRegistryService(db2, TimeProvider.System);
            barrier.SignalAndWait();
            return await svc2.ReserveOrReuseAsync(req);
        });

        var results = await Task.WhenAll(task1, task2);
        Assert.Equal(1, results.Count(r => r.Outcome == ReservationOutcome.ReservedNew));
        Assert.Equal(1, results.Count(r => r.Outcome == ReservationOutcome.AlreadyPending));
        Assert.Equal(results[0].ResourceId, results[1].ResourceId);

        await using var verifyDb = CreateContext();
        var count = await verifyDb.Resources.CountAsync(r => r.OwnerScope == scope && r.SourceHash == hash);
        Assert.Equal(1, count);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task ReserveOrReuseAsync_FailedDoesNotBlockNewReservation_AndPendingDeletionRestores()
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync();

        var service = new ResourceRegistryService(db, TimeProvider.System);
        var serviceObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var hash = NewSha256Hex();
        var scope = "STATE-" + Guid.NewGuid().ToString("N")[..8];
        var req = new ReserveResourceRequest("mxh", scope, ResourceObjectType.Documents, hash, 4096, "pdf-opt", "v1", "post-s", scope, "doc.pdf");

        var first = await service.ReserveOrReuseAsync(req);
        await service.MarkFailedAsync(first.ResourceId);

        // Failed must not block new reservation
        var second = await service.ReserveOrReuseAsync(req);
        Assert.Equal(ReservationOutcome.ReservedNew, second.Outcome);
        Assert.NotEqual(first.ResourceId, second.ResourceId);

        // Mark Ready -> set PendingDeletion -> ReserveOrReuse restores to Ready
        await RecordAndVerifyDummyObjectAsync(service, serviceObjectRegistry, second.ResourceId, scope);
        await service.MarkReadyAsync(second.ResourceId, "post-s", scope, "doc.pdf", expectedRequiredCount: 1);
        var resEntity = await db.Resources.SingleAsync(r => r.Id == second.ResourceId);
        resEntity.Status = ResourceStatus.PendingDeletion;
        await db.SaveChangesAsync();

        var restored = await service.ReserveOrReuseAsync(req with { ContextId = "post-s2" });
        Assert.Equal(ReservationOutcome.RestoredFromPendingDeletion, restored.Outcome);
        Assert.Equal(ResourceStatus.Ready, restored.ResourceStatus);
        Assert.Equal(second.ResourceId, restored.ResourceId);
    }
}
