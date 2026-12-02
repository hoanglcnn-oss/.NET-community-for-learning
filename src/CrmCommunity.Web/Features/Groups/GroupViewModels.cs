using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Posts;

namespace CrmCommunity.Web.Features.Groups;

public sealed record GroupListItemViewModel(
    Guid Id,
    string Name,
    string? Description,
    GroupRole MyRole,
    int ActiveMemberCount,
    DateTimeOffset CreatedAtUtc);

public sealed class GroupListViewModel
{
    public string? SearchQuery { get; init; }
    public required IReadOnlyList<GroupListItemViewModel> Groups { get; init; }
}

public sealed class CreateGroupViewModel
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public sealed class EditGroupViewModel
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public sealed class GroupFeedViewModel
{
    public Guid GroupId { get; init; }
    public required string GroupName { get; init; }
    public string? GroupDescription { get; init; }
    public string? OwnerDisplayName { get; init; }
    public GroupRole MyRole { get; init; }
    public int ActiveMemberCount { get; init; }
    public bool CanModerate { get; init; }
    public bool IsOwner { get; init; }
    public bool CanLeave { get; init; }
    public required PostFeedViewModel Feed { get; init; }
    public GroupMembersViewModel? Membership { get; init; }
}

public sealed record GroupMemberItemViewModel(
    Guid UserId,
    string DisplayName,
    string Email,
    string? Department,
    GroupRole Role,
    DateTimeOffset JoinedAtUtc,
    bool CanChangeRole,
    bool CanRemove);

public sealed record AddGroupMemberOption(
    Guid UserId,
    string DisplayName,
    string Email,
    string? Department);

public sealed class GroupMembersViewModel
{
    public Guid GroupId { get; init; }
    public required string GroupName { get; init; }
    public GroupRole MyRole { get; init; }
    public bool CanModerate { get; init; }
    public bool IsOwner { get; init; }
    public required IReadOnlyList<GroupMemberItemViewModel> Members { get; init; }
    public required IReadOnlyList<AddGroupMemberOption> AvailableUsers { get; init; }
}
