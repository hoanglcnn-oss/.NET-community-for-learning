namespace CrmCommunity.Web.Data.ResourceLab.Entities;

public sealed class ResourceAttachment
{
    public Guid Id { get; set; }
    public string ContextId { get; set; } = string.Empty;
    public string ContextUnit { get; set; } = string.Empty;
    public Guid ResourceId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public ResourceAttachmentStatus Status { get; set; } = ResourceAttachmentStatus.Active;
    public DateTimeOffset? SoftDeletedAtUtc { get; set; }
    public DateTimeOffset? RetainUntilUtc { get; set; }
    public DateTimeOffset? ReleasedAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public Resource Resource { get; set; } = null!;
}
