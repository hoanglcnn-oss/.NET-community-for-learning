namespace CrmCommunity.Web.Data.Entities;

public enum AttachmentStatus
{
    Pending = 0,
    Ready = 1,
    Deleted = 2
}

public sealed class Attachment
{
    public Guid Id { get; set; }
    public Guid PostId { get; set; }
    public Guid UploadedByUserId { get; set; }
    public string OriginalFileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256Hash { get; set; } = string.Empty;
    public string StorageProvider { get; set; } = "Local";
    public string StorageKey { get; set; } = string.Empty;
    public AttachmentStatus Status { get; set; } = AttachmentStatus.Pending;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public Guid? DeletedByUserId { get; set; }

    public Post Post { get; set; } = null!;
    public CommunityUser UploadedByUser { get; set; } = null!;
}
