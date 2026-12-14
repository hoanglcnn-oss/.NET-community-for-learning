namespace CrmCommunity.Web.Data.ResourceLab.Entities;

public enum ResourceStatus
{
    Pending,
    Ready,
    Failed,
    PendingDeletion,
    Deleting,
    Deleted,
    Unavailable
}

public enum ResourceAttachmentStatus
{
    Active,
    SoftDeleted,
    Released
}

public enum ResourceObjectStatus
{
    Expected,
    Stored,
    Verified,
    DeletePending,
    Deleted
}

public enum ResourceJobStatus
{
    Queued,
    Running,
    Succeeded,
    Failed
}
