using CrmCommunity.Web.Data.ResourceLab.Entities;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Data.ResourceLab;

public sealed class ResourceLabDbContext(DbContextOptions<ResourceLabDbContext> options) : DbContext(options)
{
    public const string Schema = "resourcelab";

    public DbSet<Resource> Resources => Set<Resource>();
    public DbSet<ResourceAttachment> Attachments => Set<ResourceAttachment>();
    public DbSet<ResourceObject> ResourceObjects => Set<ResourceObject>();
    public DbSet<ResourceJob> ResourceJobs => Set<ResourceJob>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);

        builder.Entity<Resource>(entity =>
        {
            ///Đại diện cho tài nguyên logic được quản lý
            entity.ToTable("Resources");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.OwnerModule).HasMaxLength(64).IsRequired();
            entity.Property(x => x.OwnerScope).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ResourceType).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.SourceHash).HasColumnType("char(64)").HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(x => x.ProfileId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ProfileVersion).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.HoldReason).HasMaxLength(500);
            entity.Property(x => x.LastDeleteError).HasMaxLength(2000);
            entity.Property(x => x.UnavailableReason).HasMaxLength(500);

            entity.HasIndex(x => new { x.OwnerModule, x.OwnerScope, x.SourceHash, x.ProfileId, x.ProfileVersion })
                .IsUnique()
                .HasDatabaseName("UX_Resources_ActiveIdentity")
                .HasFilter("[Status] IN ('Pending', 'Ready', 'PendingDeletion')");

            entity.HasIndex(x => new { x.Status, x.UpdatedAtUtc })
                .HasDatabaseName("IX_Resources_Status_UpdatedAtUtc");
        });

        ///Đại diện cho một tham chiếu sử dụng tài nguyên
        builder.Entity<ResourceAttachment>(entity =>
        {
            entity.ToTable("Attachments");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.ContextId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ContextUnit).HasMaxLength(64).IsRequired();
            entity.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();

            entity.HasIndex(x => x.ResourceId);
            entity.HasIndex(x => new { x.ContextId, x.ContextUnit });
            entity.HasIndex(x => new { x.Status, x.RetainUntilUtc })
                .HasDatabaseName("IX_Attachments_Status_RetainUntilUtc");

            entity.HasOne(x => x.Resource)
                .WithMany(r => r.Attachments)
                .HasForeignKey(x => x.ResourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        ///Đại diện cho object vật lý được lưu trữ
        builder.Entity<ResourceObject>(entity =>
        {
            entity.ToTable("ResourceObjects");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.ObjectKey).HasMaxLength(512).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.OutputHash).HasColumnType("char(64)").HasMaxLength(64).IsFixedLength();
            entity.Property(x => x.DeleteMarker).HasMaxLength(128);
            entity.Property(x => x.LastDeleteError).HasMaxLength(1000);

            entity.HasIndex(x => new { x.ResourceId, x.ObjectKey }).IsUnique();

            entity.HasOne(x => x.Resource)
                .WithMany(r => r.Objects)
                .HasForeignKey(x => x.ResourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        ///Quản lý công việc xử lý bất đồng bộ
        builder.Entity<ResourceJob>(entity =>
        {
            entity.ToTable("ResourceJobs");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.JobType).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.WorkspacePath).HasMaxLength(512);
            entity.Property(x => x.LastError).HasMaxLength(2000);
            entity.Property(x => x.ContextId).HasMaxLength(128);
            entity.Property(x => x.ContextUnit).HasMaxLength(64);
            entity.Property(x => x.FileName).HasMaxLength(260);
            entity.Property(x => x.CreatedByUserId).HasMaxLength(128);

            entity.HasIndex(x => new { x.Status, x.CreatedAtUtc });
            entity.HasIndex(x => x.ResourceId);

            entity.HasOne(x => x.Resource)
                .WithMany(r => r.Jobs)
                .HasForeignKey(x => x.ResourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
