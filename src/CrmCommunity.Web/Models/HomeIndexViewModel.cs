using CrmCommunity.Web.Features.Posts;

namespace CrmCommunity.Web.Models;

public sealed class HomeIndexViewModel
{
    public required Guid UserId { get; init; }
    public required string DisplayName { get; init; }
    public required string Email { get; init; }
    public string? Department { get; init; }
    public string? ExternalIdentityId { get; init; }
    public required PostFeedViewModel Feed { get; init; }
}
