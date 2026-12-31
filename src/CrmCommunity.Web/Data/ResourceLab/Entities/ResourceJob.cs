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
    public string? ContextId { get; set; }
    public string? ContextUnit { get; set; }
    public string? FileName { get; set; }
    public Guid? AttachmentId { get; set; }
    public string? CreatedByUserId { get; set; }

    // Danh tính transcription chỉ dùng cho STT job; video job hiện có để null
    // nên không bị ràng buộc bởi unique index active của transcription.
    public string? TranscriptionProfileId { get; set; }
    public string? TranscriptionProfileVersion { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public Resource? Resource { get; set; }
}
