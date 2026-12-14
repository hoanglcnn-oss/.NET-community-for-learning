namespace CrmCommunity.Web.Data.Entities;

public sealed class Post
{
    public Guid Id { get; set; }
    public Guid GroupId { get; set; }
    public Guid AuthorUserId { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public Guid? DeletedByUserId { get; set; }

    public Group Group { get; set; } = null!;
    public CommunityUser AuthorUser { get; set; } = null!;
    public ICollection<Comment> Comments { get; set; } = [];
    public ICollection<PostReaction> Reactions { get; set; } = [];
    public ICollection<Attachment> Attachments { get; set; } = [];
}

public sealed class Comment
{
    public Guid Id { get; set; }
    public Guid PostId { get; set; }
    public Guid AuthorUserId { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }
    public DateTimeOffset? DeletedAtUtc { get; set; }
    public Guid? DeletedByUserId { get; set; }

    public Post Post { get; set; } = null!;
    public CommunityUser AuthorUser { get; set; } = null!;
    public ICollection<CommentReaction> Reactions { get; set; } = [];
}

public sealed class PostReaction
{
    public Guid PostId { get; set; }
    public Guid UserId { get; set; }
    public string ReactionType { get; set; } = "Like";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }

    public Post Post { get; set; } = null!;
    public CommunityUser User { get; set; } = null!;
}

public sealed class CommentReaction
{
    public Guid CommentId { get; set; }
    public Guid UserId { get; set; }
    public string ReactionType { get; set; } = "Like";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? UpdatedAtUtc { get; set; }

    public Comment Comment { get; set; } = null!;
    public CommunityUser User { get; set; } = null!;
}
