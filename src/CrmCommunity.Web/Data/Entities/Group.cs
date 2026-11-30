namespace CrmCommunity.Web.Data.Entities;

public enum GroupRole
{
    Member = 0,
    Admin = 1,
    Owner = 2
}

public sealed class Group
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public Guid? DeletedByUserId { get; set; }

    public CommunityUser CreatedByUser { get; set; } = null!;
    public ICollection<GroupMember> Members { get; set; } = [];
    public ICollection<Post> Posts { get; set; } = [];
}

public sealed class GroupMember
{
    public Guid Id { get; set; }
    public Guid GroupId { get; set; }
    public Guid UserId { get; set; }
    public GroupRole Role { get; set; } = GroupRole.Member;
    public DateTimeOffset JoinedAtUtc { get; set; }
    public DateTimeOffset? RemovedAtUtc { get; set; }

    public Group Group { get; set; } = null!;
    public CommunityUser User { get; set; } = null!;
}
