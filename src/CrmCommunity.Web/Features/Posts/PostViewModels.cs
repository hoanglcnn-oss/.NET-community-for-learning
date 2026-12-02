using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Comments;
using CrmCommunity.Web.Features.Likes;

namespace CrmCommunity.Web.Features.Posts;

public sealed record UserGroupOption(Guid GroupId, string GroupName, GroupRole Role);

public sealed record PostAttachmentViewModel(
    Guid Id,
    string OriginalFileName,
    string ContentType,
    long SizeBytes,
    bool IsImage);

public sealed record PostFeedItemViewModel(
    Guid Id,
    Guid GroupId,
    string GroupName,
    Guid AuthorUserId,
    string AuthorDisplayName,
    string? AuthorDepartment,
    string Content,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc,
    bool CanEdit,
    bool CanDelete,
    IReadOnlyList<PostAttachmentViewModel> Attachments,
    int LikeCount = 0,
    bool IsLikedByCurrentUser = false,
    int CommentCount = 0,
    ReactionSummaryViewModel? Reactions = null);

public sealed class PostDetailViewModel
{
    public required PostFeedItemViewModel Post { get; init; }
    public required IReadOnlyList<CommentItemViewModel> Comments { get; init; }
    public int TotalCommentCount { get; init; }
    public int DisplayedCommentCount { get; init; }
    public bool HasMoreComments { get; init; }
    public int NextCommentTake { get; init; }
    public string? ReturnUrl { get; init; }
    public string? CurrentUserDisplayName { get; init; }
}

public sealed class CreatePostViewModel
{
    public Guid GroupId { get; set; }
    public string Content { get; set; } = string.Empty;
    public IFormFile? Attachment { get; set; }
    public string? ReturnUrl { get; set; }
}

public sealed class EditPostViewModel
{
    public Guid Id { get; set; }
    public Guid GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? ReturnUrl { get; set; }
}

public sealed class PostFeedViewModel
{
    public Guid? SelectedGroupId { get; init; }
    public string? SelectedGroupName { get; init; }
    public required IReadOnlyList<UserGroupOption> Groups { get; init; }
    public required IReadOnlyList<PostFeedItemViewModel> Posts { get; init; }
    public string? CurrentCursor { get; init; }
    public string? NextCursor { get; init; }
    public bool HasMore { get; init; }
    public int PageSize { get; init; }
    public required CreatePostViewModel CreateForm { get; init; }
}

public sealed record PostFeedListPartialModel(
    PostFeedViewModel Feed,
    string ReturnUrl,
    bool ShowGroupBadge,
    string PagingController,
    string PagingAction,
    Guid? PagingRouteId);

public static class RelativeTimeFormatter
{
    public static string Format(DateTimeOffset createdAtUtc, DateTimeOffset? nowUtc = null)
    {
        var elapsed = (nowUtc ?? DateTimeOffset.UtcNow) - createdAtUtc.ToUniversalTime();
        if (elapsed.TotalMinutes < 1)
        {
            return "Vừa xong";
        }

        if (elapsed.TotalHours < 1)
        {
            return $"{Math.Max(1, (int)elapsed.TotalMinutes)} phút";
        }

        if (elapsed.TotalDays < 1)
        {
            return $"{(int)elapsed.TotalHours} giờ";
        }

        if (elapsed.TotalDays < 7)
        {
            return $"{(int)elapsed.TotalDays} ngày";
        }

        return createdAtUtc.ToLocalTime().ToString("dd/MM/yyyy");
    }
}
