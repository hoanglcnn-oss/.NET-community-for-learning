using System.Security.Claims;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Tests;

public class ResourceLabModelTests
{
    [Fact]
    public void ResourceLabDbContext_ConfiguresTables_RestrictFKs_AndFilteredUniqueIndex()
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

        Assert.Equal(new[] { "Attachments", "AudioTranscriptions", "ResourceJobs", "ResourceObjects", "Resources" }, tableNames);

        foreach (var fk in model.GetEntityTypes().SelectMany(et => et.GetForeignKeys()))
        {
            Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
        }

        var resourceEntity = model.FindEntityType(typeof(Resource))!;
        var activeIdx = resourceEntity.GetIndexes()
            .Single(i => i.GetDatabaseName() == "UX_Resources_ActiveIdentity");

        Assert.True(activeIdx.IsUnique);
        Assert.Equal("[Status] IN ('Pending', 'Ready', 'PendingDeletion')", activeIdx.GetFilter());

        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.PendingDeletionSinceUtc)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.IsOnHold)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.HoldUntilUtc)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.HoldReason)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.DeleteClaimedAtUtc)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.DeleteAttemptCount)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.LastDeleteError)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.DeletedAtUtc)));
        Assert.NotNull(resourceEntity.FindProperty(nameof(Resource.UnavailableReason)));
        Assert.Contains(resourceEntity.GetIndexes(), i => i.GetDatabaseName() == "IX_Resources_Status_UpdatedAtUtc");

        var attachmentEntity = model.FindEntityType(typeof(ResourceAttachment))!;
        Assert.NotNull(attachmentEntity.FindProperty(nameof(ResourceAttachment.SoftDeletedAtUtc)));
        Assert.NotNull(attachmentEntity.FindProperty(nameof(ResourceAttachment.RetainUntilUtc)));
        Assert.NotNull(attachmentEntity.FindProperty(nameof(ResourceAttachment.ReleasedAtUtc)));
        Assert.Contains(attachmentEntity.GetIndexes(), i => i.GetDatabaseName() == "IX_Attachments_Status_RetainUntilUtc");

        var objEntity = model.FindEntityType(typeof(ResourceObject))!;
        Assert.True(objEntity.FindProperty(nameof(ResourceObject.ImageRoles))!.IsNullable);
        Assert.True(objEntity.FindProperty(nameof(ResourceObject.Width))!.IsNullable);
        Assert.True(objEntity.FindProperty(nameof(ResourceObject.Height))!.IsNullable);
        Assert.NotNull(objEntity.FindProperty(nameof(ResourceObject.DeletedAtUtc)));
        Assert.NotNull(objEntity.FindProperty(nameof(ResourceObject.DeleteMarker)));
        Assert.NotNull(objEntity.FindProperty(nameof(ResourceObject.LastDeleteError)));

        var jobEntity = model.FindEntityType(typeof(ResourceJob))!;
        Assert.True(jobEntity.FindProperty(nameof(ResourceJob.TranscriptionProfileId))!.IsNullable);
        Assert.True(jobEntity.FindProperty(nameof(ResourceJob.TranscriptionProfileVersion))!.IsNullable);
        var activeTranscriptionIdx = jobEntity.GetIndexes()
            .Single(i => i.GetDatabaseName() == "UX_ResourceJobs_ActiveTranscriptionIdentity");
        Assert.True(activeTranscriptionIdx.IsUnique);
        Assert.Equal(
            "[Status] IN ('Queued', 'Running') AND [JobType] = 'audio-transcription' AND [ResourceId] IS NOT NULL AND [TranscriptionProfileId] IS NOT NULL AND [TranscriptionProfileVersion] IS NOT NULL",
            activeTranscriptionIdx.GetFilter());

        var transcriptionEntity = model.FindEntityType(typeof(AudioTranscription))!;
        Assert.Equal("AudioTranscriptions", transcriptionEntity.GetTableName());
        var transcriptIdx = transcriptionEntity.GetIndexes()
            .Single(i => i.GetDatabaseName() == "UX_AudioTranscriptions_Identity");
        Assert.True(transcriptIdx.IsUnique);
        Assert.Equal(
            new[] { nameof(AudioTranscription.ResourceId), nameof(AudioTranscription.TranscriptionProfileId), nameof(AudioTranscription.TranscriptionProfileVersion) },
            transcriptIdx.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(typeof(string), transcriptionEntity.FindProperty(nameof(AudioTranscription.SegmentsJson))!.ClrType);
    }

    [Fact]
    public void LifecycleOptions_And_PoCAdminPolicy_EnforceSafeDefaults()
    {
        var opts = new LifecycleOptions();
        opts.Validate();
        Assert.Equal(TimeSpan.FromDays(7), opts.RecoveryPeriod);
        Assert.Equal(TimeSpan.FromHours(24), opts.OrphanGracePeriod);
        Assert.Equal(TimeSpan.FromHours(1), opts.FailedGracePeriod);
        Assert.False(opts.PhysicalDeleteEnabled);

        var policy = new PoCResourceAccessPolicy();
        var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "owner@demo.local")], "TestAuth"));
        var member = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "member@demo.local")], "TestAuth"));
        var outsider = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "outsider@demo.local")], "TestAuth"));
        var anon = new ClaimsPrincipal(new ClaimsIdentity());

        Assert.True(policy.IsLifecycleAdmin(owner));
        Assert.False(policy.IsLifecycleAdmin(member));
        Assert.False(policy.IsLifecycleAdmin(outsider));
        Assert.False(policy.IsLifecycleAdmin(anon));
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
