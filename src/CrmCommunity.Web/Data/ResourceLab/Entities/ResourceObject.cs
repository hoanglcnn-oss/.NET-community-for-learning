namespace CrmCommunity.Web.Data.ResourceLab.Entities;

public sealed class ResourceObject
{
    public Guid Id { get; set; }
    public Guid ResourceId { get; set; }
    public string ObjectKey { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string ContentType { get; set; } = string.Empty;
    public bool IsRequired { get; set; } = true;
    public ResourceObjectStatus Status { get; set; } = ResourceObjectStatus.Expected;
    public string? OutputHash { get; set; }
    public ImageRoleFlags? ImageRoles { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public double? DurationSeconds { get; set; }
    public string? AudioMetadataJson { get; set; }
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public string? DeleteMarker { get; set; }
    public string? LastDeleteError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }

    public Resource Resource { get; set; } = null!;
}
