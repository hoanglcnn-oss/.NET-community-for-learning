using System.Security.Claims;
using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Common.Security;

public sealed class HttpContextCurrentUser(IHttpContextAccessor httpContextAccessor) : ICurrentUser
{
    public Guid? UserId
    {
        get
        {
            var raw = httpContextAccessor.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier);
            return Guid.TryParse(raw, out var id) ? id : null;
        }
    }

    public bool IsAuthenticated =>
        httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated == true && UserId.HasValue;
}

public sealed class GroupAuthorizationService(AppDbContext db) : IGroupAuthorizationService
{
    public async Task<GroupRole?> GetActiveRoleAsync(Guid userId, Guid groupId, CancellationToken ct = default)
    {
        return await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.GroupId == groupId && m.UserId == userId && m.RemovedAtUtc == null)
            .Select(m => (GroupRole?)m.Role)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<bool> IsActiveMemberAsync(Guid userId, Guid groupId, CancellationToken ct = default)
    {
        return await db.GroupMembers
            .AsNoTracking()
            .AnyAsync(m => m.GroupId == groupId && m.UserId == userId && m.RemovedAtUtc == null, ct);
    }

    public async Task<bool> CanModerateGroupAsync(Guid userId, Guid groupId, CancellationToken ct = default)
    {
        var role = await GetActiveRoleAsync(userId, groupId, ct);
        return role is GroupRole.Admin or GroupRole.Owner;
    }

    public async Task<bool> CanViewPostAsync(Guid userId, Guid postId, CancellationToken ct = default)
    {
        return await db.Posts
            .AsNoTracking()
            .Where(p => p.Id == postId)
            .AnyAsync(p => db.GroupMembers.Any(m =>
                m.GroupId == p.GroupId && m.UserId == userId && m.RemovedAtUtc == null), ct);
    }

    public async Task<bool> CanDeletePostAsync(Guid userId, Guid postId, CancellationToken ct = default)
    {
        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Id == postId)
            .Select(p => new { p.AuthorUserId, p.GroupId })
            .FirstOrDefaultAsync(ct);

        if (post is null)
        {
            return false;
        }

        var role = await GetActiveRoleAsync(userId, post.GroupId, ct);
        if (role is null)
        {
            return false;
        }

        return post.AuthorUserId == userId || role is GroupRole.Admin or GroupRole.Owner;
    }

    public async Task<bool> CanDeleteCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
    {
        var comment = await db.Comments
            .AsNoTracking()
            .Where(c => c.Id == commentId && c.Post.DeletedAtUtc == null)
            .Select(c => new { c.AuthorUserId, c.Post.GroupId })
            .FirstOrDefaultAsync(ct);

        if (comment is null)
        {
            return false;
        }

        var role = await GetActiveRoleAsync(userId, comment.GroupId, ct);
        if (role is null)
        {
            return false;
        }

        return comment.AuthorUserId == userId || role is GroupRole.Admin or GroupRole.Owner;
    }

    public async Task<bool> CanReactToCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
    {
        return await db.Comments
            .AsNoTracking()
            .Where(c => c.Id == commentId && c.Post.DeletedAtUtc == null)
            .AnyAsync(c => db.GroupMembers.Any(m =>
                m.GroupId == c.Post.GroupId && m.UserId == userId && m.RemovedAtUtc == null), ct);
    }

    public async Task<bool> CanDownloadAttachmentAsync(Guid userId, Guid attachmentId, CancellationToken ct = default)
    {
        return await db.Attachments
            .AsNoTracking()
            .Where(a => a.Id == attachmentId && a.Status == AttachmentStatus.Ready)
            .AnyAsync(a => a.Post.DeletedAtUtc == null &&
                db.GroupMembers.Any(m =>
                    m.GroupId == a.Post.GroupId && m.UserId == userId && m.RemovedAtUtc == null), ct);
    }
}
