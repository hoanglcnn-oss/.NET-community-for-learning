namespace CrmCommunity.Web.Data.ResourceLab.Entities;

public sealed class ResourceJob
{
    public Guid Id { get; set; }
    public Guid? ResourceId { get; set; }
    public string JobType { get; set; } = string.Empty;
    public ResourceJobStatus Status { get; set; } = ResourceJobStatus.Queued;
    public string? WorkspacePath { get; set; }
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public Resource? Resource { get; set; }
}
