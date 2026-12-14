using CrmCommunity.Web.Data.ResourceLab;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Tests;

public class ResourceLabModelTests
{
    [Fact]
    public void ResourceLabDbContext_ConfiguresFourTables_RestrictFKs_AndFilteredUniqueIndex()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer("Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=Dummy123!;TrustServerCertificate=True;")
            .Options;

        using var db = new ResourceLabDbContext(options);
        var model = db.Model;

        Assert.Equal(ResourceLabDbContext.Schema, model.GetDefaultSchema());

        var tableNames = model.GetEntityTypes()
            .Select(et => et.GetTableName()!)
            .OrderBy(n => n)
            .ToArray();

        Assert.Equal(new[] { "Attachments", "ResourceJobs", "ResourceObjects", "Resources" }, tableNames);

        foreach (var fk in model.GetEntityTypes().SelectMany(et => et.GetForeignKeys()))
        {
            Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
        }

        var resourceEntity = model.FindEntityType(typeof(CrmCommunity.Web.Data.ResourceLab.Entities.Resource))!;
        var activeIdx = resourceEntity.GetIndexes()
            .Single(i => i.GetDatabaseName() == "UX_Resources_ActiveIdentity");

        Assert.True(activeIdx.IsUnique);
        Assert.Equal("[Status] IN ('Pending', 'Ready', 'PendingDeletion')", activeIdx.GetFilter());
    }
}
