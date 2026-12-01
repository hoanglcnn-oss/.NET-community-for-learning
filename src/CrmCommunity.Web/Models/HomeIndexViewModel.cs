using CrmCommunity.Web.Data.Entities;

namespace CrmCommunity.Web.Models;

public sealed record UserGroupSummary(Guid GroupId, string GroupName, GroupRole Role);

public sealed class HomeIndexViewModel
{
    public required Guid UserId { get; init; }
    public required string DisplayName { get; init; }
    public required string Email { get; init; }
    public string? Department { get; init; }
    public string? ExternalIdentityId { get; init; }
    public required IReadOnlyList<UserGroupSummary> Groups { get; init; }
}
