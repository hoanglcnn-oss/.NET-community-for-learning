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

[Flags]
public enum ImageRoleFlags
{
    None = 0,
    Thumbnail = 1,
    Feed = 2,
    Full = 4
}

public static class ImageRoleFlagsExtensions
{
    public const ImageRoleFlags All = ImageRoleFlags.Thumbnail | ImageRoleFlags.Feed | ImageRoleFlags.Full;

    public static bool TryParseLogicalRole(string? role, out ImageRoleFlags flag)
    {
        switch (role?.Trim().ToLowerInvariant())
        {
            case "thumbnail":
                flag = ImageRoleFlags.Thumbnail;
                return true;
            case "feed":
                flag = ImageRoleFlags.Feed;
                return true;
            case "full":
                flag = ImageRoleFlags.Full;
                return true;
            default:
                flag = ImageRoleFlags.None;
                return false;
        }
    }

    public static bool IsValidNonEmpty(ImageRoleFlags? flags) =>
        flags.HasValue &&
        flags.Value != ImageRoleFlags.None &&
        (flags.Value & ~All) == 0;
}
