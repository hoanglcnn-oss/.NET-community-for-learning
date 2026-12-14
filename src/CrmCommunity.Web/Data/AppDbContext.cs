using CrmCommunity.Web.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<CommunityUser, IdentityRole<Guid>, Guid>(options)
{
    public const string Schema = "community";

    public DbSet<Group> Groups => Set<Group>();
    public DbSet<GroupMember> GroupMembers => Set<GroupMember>();
    public DbSet<Post> Posts => Set<Post>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<PostReaction> PostReactions => Set<PostReaction>();
    public DbSet<CommentReaction> CommentReactions => Set<CommentReaction>();
    public DbSet<Attachment> Attachments => Set<Attachment>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);

        builder.Entity<CommunityUser>(entity =>
        {
            entity.ToTable("Users");
            entity.Property(x => x.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Department).HasMaxLength(100);
            entity.Property(x => x.ExternalIdentityId).HasMaxLength(200);
            entity.HasIndex(x => x.ExternalIdentityId)
                .IsUnique()
                .HasFilter("[ExternalIdentityId] IS NOT NULL");
        });

        builder.Entity<Group>(entity =>
        {
            entity.ToTable("Groups");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(500);
            entity.HasOne(x => x.CreatedByUser)
                .WithMany()
                .HasForeignKey(x => x.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasQueryFilter(x => x.DeletedAtUtc == null);
        });

        builder.Entity<GroupMember>(entity =>
        {
            entity.ToTable("GroupMembers");
            entity.HasKey(x => x.Id);
            entity.HasOne(x => x.Group)
                .WithMany(g => g.Members)
                .HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.GroupId, x.UserId })
                .IsUnique()
                .HasFilter("[RemovedAtUtc] IS NULL");
            entity.HasIndex(x => new { x.UserId, x.GroupId })
                .HasFilter("[RemovedAtUtc] IS NULL");
            entity.HasQueryFilter(x => x.Group.DeletedAtUtc == null);
        });

        builder.Entity<Post>(entity =>
        {
            entity.ToTable("Posts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Content).HasMaxLength(5000).IsRequired();
            entity.HasOne(x => x.Group)
                .WithMany(g => g.Posts)
                .HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.AuthorUser)
                .WithMany()
                .HasForeignKey(x => x.AuthorUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.GroupId, x.CreatedAtUtc, x.Id })
                .IsDescending(false, true, true)
                .HasFilter("[DeletedAtUtc] IS NULL");
            entity.HasIndex(x => new { x.CreatedAtUtc, x.Id })
                .IsDescending(true, true)
                .HasFilter("[DeletedAtUtc] IS NULL");
            entity.HasQueryFilter(x => x.DeletedAtUtc == null);
        });

        builder.Entity<Comment>(entity =>
        {
            entity.ToTable("Comments");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Content).HasMaxLength(1000).IsRequired();
            entity.HasOne(x => x.Post)
                .WithMany(p => p.Comments)
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.AuthorUser)
                .WithMany()
                .HasForeignKey(x => x.AuthorUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.PostId, x.CreatedAtUtc, x.Id })
                .HasFilter("[DeletedAtUtc] IS NULL");
            entity.HasQueryFilter(x => x.DeletedAtUtc == null);
        });

        builder.Entity<PostReaction>(entity =>
        {
            entity.ToTable("PostReactions", t => t.HasCheckConstraint(
                "CK_PostReactions_ReactionType",
                "[ReactionType] IN ('Like', 'Love', 'Haha', 'Wow', 'Sad', 'Angry')"));
            entity.HasKey(x => new { x.PostId, x.UserId });
            entity.Property(x => x.ReactionType).HasMaxLength(32).IsRequired();
            entity.HasOne(x => x.Post)
                .WithMany(p => p.Reactions)
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasQueryFilter(x => x.Post.DeletedAtUtc == null);
        });

        builder.Entity<CommentReaction>(entity =>
        {
            entity.ToTable("CommentReactions", t => t.HasCheckConstraint(
                "CK_CommentReactions_ReactionType",
                "[ReactionType] IN ('Like', 'Love', 'Haha', 'Wow', 'Sad', 'Angry')"));
            entity.HasKey(x => new { x.CommentId, x.UserId });
            entity.Property(x => x.ReactionType).HasMaxLength(32).IsRequired();
            entity.HasOne(x => x.Comment)
                .WithMany(c => c.Reactions)
                .HasForeignKey(x => x.CommentId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasQueryFilter(x => x.Comment.DeletedAtUtc == null && x.Comment.Post.DeletedAtUtc == null);
        });

        builder.Entity<Attachment>(entity =>
        {
            entity.ToTable("Attachments");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OriginalFileName).HasMaxLength(255).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Sha256Hash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.StorageProvider).HasMaxLength(32).IsRequired();
            entity.Property(x => x.StorageKey).HasMaxLength(260).IsRequired();
            entity.HasIndex(x => x.StorageKey).IsUnique();
            entity.HasOne(x => x.Post)
                .WithMany(p => p.Attachments)
                .HasForeignKey(x => x.PostId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(x => x.UploadedByUser)
                .WithMany()
                .HasForeignKey(x => x.UploadedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasQueryFilter(x => x.DeletedAtUtc == null);
        });
    }
}
