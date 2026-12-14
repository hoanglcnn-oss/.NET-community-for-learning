using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Attachments;
using CrmCommunity.Web.Features.Likes;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Posts;

public interface IPostFeedService
{
    Task<PostFeedViewModel> GetFeedAsync(
        Guid userId,
        Guid? groupId,
        string? cursor,
        int pageSize,
        CreatePostViewModel? createForm = null,
        CancellationToken ct = default);
}

/// <summary>
/// Fan-out-on-Read feed shared by the Aggregated Home Feed (groupId = null) and the Group Feed.
/// Always scoped by LIVE membership on SQL; keyset pagination on (CreatedAtUtc, Id).
/// </summary>
public sealed class PostFeedService(AppDbContext db) : IPostFeedService
{
    private const int MaxPageSize = 50;

    public async Task<PostFeedViewModel> GetFeedAsync(
        Guid userId,
        Guid? groupId,
        string? cursor,
        int pageSize,
        CreatePostViewModel? createForm = null,
        CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var groups = await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.RemovedAtUtc == null)
            .OrderBy(m => m.Group.Name)
            .Select(m => new UserGroupOption(m.GroupId, m.Group.Name, m.Role))
            .ToListAsync(ct);

        var roleByGroup = groups.ToDictionary(g => g.GroupId, g => g.Role);

        var query = db.Posts.AsNoTracking();
        query = groupId.HasValue
            ? query.Where(p => p.GroupId == groupId.Value &&
                db.GroupMembers.Any(m => m.GroupId == p.GroupId && m.UserId == userId && m.RemovedAtUtc == null))
            : query.Where(p => db.GroupMembers.Any(m =>
                m.GroupId == p.GroupId && m.UserId == userId && m.RemovedAtUtc == null));

        string? appliedCursor = null;
        if (FeedCursor.TryDecode(cursor, out var cursorTime, out var cursorId))
        {
            appliedCursor = cursor;
            query = query.Where(p =>
                p.CreatedAtUtc < cursorTime ||
                (p.CreatedAtUtc == cursorTime && p.Id.CompareTo(cursorId) < 0));
        }

        var rows = await query
            .OrderByDescending(p => p.CreatedAtUtc)
            .ThenByDescending(p => p.Id)
            .Take(pageSize + 1)
            .Select(p => new
            {
                p.Id,
                p.GroupId,
                GroupName = p.Group.Name,
                p.AuthorUserId,
                AuthorDisplayName = p.AuthorUser.DisplayName,
                AuthorDepartment = p.AuthorUser.Department,
                p.Content,
                p.CreatedAtUtc,
                p.UpdatedAtUtc
            })
            .ToListAsync(ct);

        var hasMore = rows.Count > pageSize;
        var pageRows = hasMore ? rows.Take(pageSize).ToList() : rows;
        var postIds = pageRows.Select(p => p.Id).ToList();

        var attachmentsByPost = postIds.Count == 0
            ? new Dictionary<Guid, List<PostAttachmentViewModel>>()
            : (await db.Attachments
                .AsNoTracking()
                .Where(a => postIds.Contains(a.PostId) && a.Status == AttachmentStatus.Ready)
                .OrderBy(a => a.CreatedAtUtc)
                .Select(a => new { a.Id, a.PostId, a.OriginalFileName, a.ContentType, a.SizeBytes })
                .ToListAsync(ct))
                .GroupBy(a => a.PostId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(a => new PostAttachmentViewModel(
                        a.Id,
                        a.OriginalFileName,
                        a.ContentType,
                        a.SizeBytes,
                        AttachmentPolicy.IsInlineImageContentType(a.ContentType))).ToList());

        var reactionRows = postIds.Count == 0
            ? []
            : await db.PostReactions
                .AsNoTracking()
                .Where(l => postIds.Contains(l.PostId))
                .GroupBy(l => new { l.PostId, l.ReactionType })
                .Select(g => new { g.Key.PostId, g.Key.ReactionType, Count = g.Count() })
                .ToListAsync(ct);

        var myReactions = postIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.PostReactions
                .AsNoTracking()
                .Where(l => postIds.Contains(l.PostId) && l.UserId == userId)
                .ToDictionaryAsync(l => l.PostId, l => l.ReactionType, ct);

        var countsByPost = reactionRows
            .GroupBy(r => r.PostId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyDictionary<string, int>)g.ToDictionary(
                    x => x.ReactionType,
                    x => x.Count,
                    StringComparer.OrdinalIgnoreCase));

        var commentCounts = postIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await db.Comments
                .AsNoTracking()
                .Where(c => postIds.Contains(c.PostId))
                .GroupBy(c => c.PostId)
                .Select(g => new { PostId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.PostId, x => x.Count, ct);

        var posts = pageRows.Select(p =>
        {
            roleByGroup.TryGetValue(p.GroupId, out var role);
            var isAuthor = p.AuthorUserId == userId;
            var canDelete = isAuthor || role is GroupRole.Admin or GroupRole.Owner;
            var postAttachments = attachmentsByPost.TryGetValue(p.Id, out var list)
                ? (IReadOnlyList<PostAttachmentViewModel>)list
                : [];

            var counts = countsByPost.TryGetValue(p.Id, out var dict)
                ? dict
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            myReactions.TryGetValue(p.Id, out var myReaction);
            var totalReactions = counts.Values.Sum();
            var reactionSummary = new ReactionSummaryViewModel(totalReactions, myReaction, counts);

            return new PostFeedItemViewModel(
                p.Id,
                p.GroupId,
                p.GroupName,
                p.AuthorUserId,
                p.AuthorDisplayName,
                p.AuthorDepartment,
                p.Content,
                p.CreatedAtUtc,
                p.UpdatedAtUtc,
                CanEdit: isAuthor,
                CanDelete: canDelete,
                Attachments: postAttachments,
                LikeCount: totalReactions,
                IsLikedByCurrentUser: myReaction is not null,
                CommentCount: commentCounts.GetValueOrDefault(p.Id),
                Reactions: reactionSummary);
        }).ToList();

        var nextCursor = hasMore && posts.Count > 0
            ? FeedCursor.Encode(posts[^1].CreatedAtUtc, posts[^1].Id)
            : null;

        var selectedGroupName = groupId.HasValue
            ? groups.FirstOrDefault(g => g.GroupId == groupId.Value)?.GroupName
            : null;

        var resolvedCreateForm = createForm ?? new CreatePostViewModel();
        if (resolvedCreateForm.GroupId == Guid.Empty)
        {
            resolvedCreateForm.GroupId = groupId ?? (groups.Count > 0 ? groups[0].GroupId : Guid.Empty);
        }

        return new PostFeedViewModel
        {
            SelectedGroupId = groupId,
            SelectedGroupName = selectedGroupName,
            Groups = groups,
            Posts = posts,
            CurrentCursor = appliedCursor,
            NextCursor = nextCursor,
            HasMore = hasMore,
            PageSize = pageSize,
            CreateForm = resolvedCreateForm
        };
    }
}
