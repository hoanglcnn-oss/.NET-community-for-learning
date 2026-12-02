using CrmCommunity.Web.Features.Likes;

namespace CrmCommunity.Web.Features.Comments;

public sealed record CommentItemViewModel(
    Guid Id,
    Guid PostId,
    Guid AuthorUserId,
    string AuthorDisplayName,
    string? AuthorDepartment,
    string Content,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? UpdatedAtUtc,
    bool CanEdit,
    bool CanDelete,
    ReactionSummaryViewModel? Reactions = null);

public sealed class CreateCommentViewModel
{
    public string Content { get; set; } = string.Empty;
    public string? ReturnUrl { get; set; }
}

public sealed class EditCommentViewModel
{
    public Guid Id { get; set; }
    public Guid PostId { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? ReturnUrl { get; set; }
}
