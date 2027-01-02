using CrmCommunity.Web.Services.ResourceManagement.Storage;

namespace CrmCommunity.Web.Data.ResourceLab.Entities;

public sealed class Resource
{
    public Guid Id { get; set; }
    public string OwnerModule { get; set; } = string.Empty;
    public string OwnerScope { get; set; } = string.Empty;
    public ResourceObjectType ResourceType { get; set; }
    public string SourceHash { get; set; } = string.Empty;
    public long SourceSizeBytes { get; set; }
    public string ProfileId { get; set; } = string.Empty;
    public string ProfileVersion { get; set; } = string.Empty;
    public ResourceStatus Status { get; set; } = ResourceStatus.Pending;
    public DateTimeOffset? PendingDeletionSinceUtc { get; set; }
    public bool IsOnHold { get; set; }
    public DateTimeOffset? HoldUntilUtc { get; set; }
    public string? HoldReason { get; set; }
    public DateTimeOffset? DeleteClaimedAtUtc { get; set; }
    public int DeleteAttemptCount { get; set; }
    public string? LastDeleteError { get; set; }
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public string? UnavailableReason { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public ICollection<ResourceAttachment> Attachments { get; set; } = [];
    public ICollection<ResourceObject> Objects { get; set; } = [];
    public ICollection<ResourceJob> Jobs { get; set; } = [];
    public ICollection<AudioTranscription> AudioTranscriptions { get; set; } = [];
}
