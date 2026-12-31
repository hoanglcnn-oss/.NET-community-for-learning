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
    public DbSet<AudioTranscription> AudioTranscriptions => Set<AudioTranscription>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);

        // Tài nguyên logic được quản lý theo scope,
        // source hash và processing profile.
        builder.Entity<Resource>(entity =>
        {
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

            // Chỉ cho phép một Resource đang hoạt động
            // cho cùng ownership scope, source hash và processing profile.
            // Resource đã rời khỏi nhóm trạng thái này không chặn lần tạo mới.
            entity.HasIndex(x => new { x.OwnerModule, x.OwnerScope, x.SourceHash, x.ProfileId, x.ProfileVersion })
                .IsUnique()
                .HasDatabaseName("UX_Resources_ActiveIdentity")
                .HasFilter("[Status] IN ('Pending', 'Ready', 'PendingDeletion')");

            entity.HasIndex(x => new { x.Status, x.UpdatedAtUtc })
                .HasDatabaseName("IX_Resources_Status_UpdatedAtUtc");
        });

        // Tham chiếu sử dụng Resource trong một business context.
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

        // Metadata của object vật lý được lưu trong Object Storage.
        builder.Entity<ResourceObject>(entity =>
        {
            entity.ToTable("ResourceObjects");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.ObjectKey).HasMaxLength(512).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.OutputHash).HasColumnType("char(64)").HasMaxLength(64).IsFixedLength();
            entity.Property(x => x.DurationSeconds).HasColumnType("float");
            entity.Property(x => x.AudioMetadataJson).HasColumnType("nvarchar(max)");
            entity.Property(x => x.DeleteMarker).HasMaxLength(128);
            entity.Property(x => x.LastDeleteError).HasMaxLength(1000);

            entity.HasIndex(x => new { x.ResourceId, x.ObjectKey }).IsUnique();

            entity.HasOne(x => x.Resource)
                .WithMany(r => r.Objects)
                .HasForeignKey(x => x.ResourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Bản ghi công việc xử lý tài nguyên bất đồng bộ.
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
            entity.Property(x => x.TranscriptionProfileId).HasMaxLength(64);
            entity.Property(x => x.TranscriptionProfileVersion).HasMaxLength(32);

            entity.HasIndex(x => new { x.Status, x.CreatedAtUtc });
            entity.HasIndex(x => x.ResourceId);

            // Chỉ cho phép tối đa một STT job đang Active (Queued/Running) cho cùng
            // transcription identity (ResourceId + profile + version). Đây là lớp bảo vệ
            // thứ hai ở database sau row-lock Resource; unique-violation được service bắt
            // và trả về job hiện có thay vì tạo job trùng.
            // Điều kiện lọc loại trừ video job (TranscriptionProfileId IS NULL) và job
            // đã terminal (Succeeded/Failed) để retry có thể tạo job mới.
            entity.HasIndex(x => new { x.ResourceId, x.JobType, x.TranscriptionProfileId, x.TranscriptionProfileVersion })
                .IsUnique()
                .HasDatabaseName("UX_ResourceJobs_ActiveTranscriptionIdentity")
                .HasFilter("[Status] IN ('Queued', 'Running') AND [JobType] = 'audio-transcription' AND [ResourceId] IS NOT NULL AND [TranscriptionProfileId] IS NOT NULL AND [TranscriptionProfileVersion] IS NOT NULL");

            entity.HasOne(x => x.Resource)
                .WithMany(r => r.Jobs)
                .HasForeignKey(x => x.ResourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Kết quả transcription theo transcription identity; mỗi identity chỉ có một bản ghi.
        builder.Entity<AudioTranscription>(entity =>
        {
            entity.ToTable("AudioTranscriptions");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.TranscriptionProfileId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.TranscriptionProfileVersion).HasMaxLength(32).IsRequired();
            entity.Property(x => x.TranscriptText).HasColumnType("nvarchar(max)").IsRequired();
            entity.Property(x => x.SegmentsJson).HasColumnType("nvarchar(max)").IsRequired();

            // Unique constraint chống lưu trùng transcript cho cùng Resource + profile + version.
            entity.HasIndex(x => new { x.ResourceId, x.TranscriptionProfileId, x.TranscriptionProfileVersion })
                .IsUnique()
                .HasDatabaseName("UX_AudioTranscriptions_Identity");

            entity.HasOne(x => x.Resource)
                .WithMany(r => r.AudioTranscriptions)
                .HasForeignKey(x => x.ResourceId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
