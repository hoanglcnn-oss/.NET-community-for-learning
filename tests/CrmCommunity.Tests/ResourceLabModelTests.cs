using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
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

        var resourceEntity = model.FindEntityType(typeof(Resource))!;
        var activeIdx = resourceEntity.GetIndexes()
            .Single(i => i.GetDatabaseName() == "UX_Resources_ActiveIdentity");

        Assert.True(activeIdx.IsUnique);
        Assert.Equal("[Status] IN ('Pending', 'Ready', 'PendingDeletion')", activeIdx.GetFilter());

        var objEntity = model.FindEntityType(typeof(ResourceObject))!;
        Assert.True(objEntity.FindProperty(nameof(ResourceObject.ImageRoles))!.IsNullable);
        Assert.True(objEntity.FindProperty(nameof(ResourceObject.Width))!.IsNullable);
        Assert.True(objEntity.FindProperty(nameof(ResourceObject.Height))!.IsNullable);
    }

    [Fact]
    public void ImageProcessingOptions_DefaultsToAdaptive_AndSupportsFixedRollback_2G_Closure()
    {
        var opts = new ImageProcessingOptions();
        Assert.Equal(ImageProcessingOptions.AdaptiveProfileId, opts.ProfileId);
        Assert.Equal(ImageProcessingOptions.DefaultProfileVersion, opts.ProfileVersion);
        Assert.Equal(ImageProcessingStrategy.Adaptive, ImageProcessingOptions.ResolveStrategy(opts.ProfileId));

        Assert.Equal(ImageProcessingStrategy.Fixed, ImageProcessingOptions.ResolveStrategy(ImageProcessingOptions.FixedProfileId));
        Assert.Equal(ImageProcessingStrategy.Adaptive, ImageProcessingOptions.ResolveStrategy(ImageProcessingOptions.AdaptiveProfileId));
        Assert.Throws<ArgumentException>(() => ImageProcessingOptions.ResolveStrategy("image-unknown-v99"));
        Assert.Throws<ArgumentException>(() => ImageProcessingOptions.ResolveStrategy(null));
    }
}
