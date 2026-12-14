using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Posts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Likes;

[Authorize]
public sealed class LikesController(
    AppDbContext db,
    ICurrentUser currentUser,
    IGroupAuthorizationService groupAuth,
    TimeProvider timeProvider,
    ILogger<LikesController> logger) : Controller
{
    [HttpPost("/Posts/{postId:guid}/Like")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(
        Guid postId,
        string? reactionType = null,
        string? returnUrl = null,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (!ReactionCatalog.TryNormalize(reactionType, out var canonical))
        {
            logger.LogWarning("Rejected invalid post reaction '{ReactionType}' from user {UserId}.", reactionType, userId);
            return BadRequest("Loại cảm xúc không hợp lệ.");
        }

        if (!await groupAuth.CanViewPostAsync(userId, postId, ct))
        {
            return Forbid();
        }

        var existing = await db.PostReactions
            .FirstOrDefaultAsync(l => l.PostId == postId && l.UserId == userId, ct);

        try
        {
            if (existing is not null)
            {
                if (string.Equals(existing.ReactionType, canonical, StringComparison.OrdinalIgnoreCase))
                {
                    db.PostReactions.Remove(existing);
                }
                else
                {
                    existing.ReactionType = canonical;
                    existing.UpdatedAtUtc = timeProvider.GetUtcNow();
                }
            }
            else
            {
                db.PostReactions.Add(new PostReaction
                {
                    PostId = postId,
                    UserId = userId,
                    ReactionType = canonical,
                    CreatedAtUtc = timeProvider.GetUtcNow()
                });
            }

            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            logger.LogWarning(ex, "Concurrency race toggling post reaction for Post {PostId}, User {UserId}.", postId, userId);
            db.ChangeTracker.Clear();
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            logger.LogWarning(ex, "Duplicate-key race toggling post reaction for Post {PostId}, User {UserId}.", postId, userId);
            db.ChangeTracker.Clear();
        }

        if (IsAjaxRequest())
        {
            var summary = await LoadPostReactionSummaryAsync(postId, userId, ct);
            return Json(BuildJsonPayload(summary));
        }

        return LocalReturnUrl.IsValid(returnUrl)
            ? LocalRedirect(returnUrl!)
            : RedirectToAction("Details", "Posts", new { id = postId });
    }

    [HttpPost("/Comments/{commentId:guid}/Reaction")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleComment(
        Guid commentId,
        string? reactionType = null,
        string? returnUrl = null,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (!ReactionCatalog.TryNormalize(reactionType, out var canonical))
        {
            logger.LogWarning("Rejected invalid comment reaction '{ReactionType}' from user {UserId}.", reactionType, userId);
            return BadRequest("Loại cảm xúc không hợp lệ.");
        }

        if (!await groupAuth.CanReactToCommentAsync(userId, commentId, ct))
        {
            return Forbid();
        }

        var existing = await db.CommentReactions
            .FirstOrDefaultAsync(r => r.CommentId == commentId && r.UserId == userId, ct);

        try
        {
            if (existing is not null)
            {
                if (string.Equals(existing.ReactionType, canonical, StringComparison.OrdinalIgnoreCase))
                {
                    db.CommentReactions.Remove(existing);
                }
                else
                {
                    existing.ReactionType = canonical;
                    existing.UpdatedAtUtc = timeProvider.GetUtcNow();
                }
            }
            else
            {
                db.CommentReactions.Add(new CommentReaction
                {
                    CommentId = commentId,
                    UserId = userId,
                    ReactionType = canonical,
                    CreatedAtUtc = timeProvider.GetUtcNow()
                });
            }

            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            logger.LogWarning(ex, "Concurrency race toggling comment reaction for Comment {CommentId}, User {UserId}.", commentId, userId);
            db.ChangeTracker.Clear();
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            logger.LogWarning(ex, "Duplicate-key race toggling comment reaction for Comment {CommentId}, User {UserId}.", commentId, userId);
            db.ChangeTracker.Clear();
        }

        if (IsAjaxRequest())
        {
            var summary = await LoadCommentReactionSummaryAsync(commentId, userId, ct);
            return Json(BuildJsonPayload(summary));
        }

        if (LocalReturnUrl.IsValid(returnUrl))
        {
            return LocalRedirect(returnUrl!);
        }

        var postId = await db.Comments
            .AsNoTracking()
            .Where(c => c.Id == commentId)
            .Select(c => c.PostId)
            .FirstOrDefaultAsync(ct);

        return postId == Guid.Empty
            ? RedirectToAction("Index", "Home")
            : RedirectToAction("Details", "Posts", new { id = postId });
    }

    private async Task<ReactionSummaryViewModel> LoadPostReactionSummaryAsync(
        Guid postId,
        Guid userId,
        CancellationToken ct)
    {
        var grouped = await db.PostReactions
            .AsNoTracking()
            .Where(l => l.PostId == postId)
            .GroupBy(l => l.ReactionType)
            .Select(g => new { ReactionType = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var myReaction = await db.PostReactions
            .AsNoTracking()
            .Where(l => l.PostId == postId && l.UserId == userId)
            .Select(l => l.ReactionType)
            .FirstOrDefaultAsync(ct);

        var countsByType = grouped.ToDictionary(x => x.ReactionType, x => x.Count, StringComparer.OrdinalIgnoreCase);
        return new ReactionSummaryViewModel(countsByType.Values.Sum(), myReaction, countsByType);
    }

    private async Task<ReactionSummaryViewModel> LoadCommentReactionSummaryAsync(
        Guid commentId,
        Guid userId,
        CancellationToken ct)
    {
        var grouped = await db.CommentReactions
            .AsNoTracking()
            .Where(r => r.CommentId == commentId)
            .GroupBy(r => r.ReactionType)
            .Select(g => new { ReactionType = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var myReaction = await db.CommentReactions
            .AsNoTracking()
            .Where(r => r.CommentId == commentId && r.UserId == userId)
            .Select(r => r.ReactionType)
            .FirstOrDefaultAsync(ct);

        var countsByType = grouped.ToDictionary(x => x.ReactionType, x => x.Count, StringComparer.OrdinalIgnoreCase);
        return new ReactionSummaryViewModel(countsByType.Values.Sum(), myReaction, countsByType);
    }

    private static object BuildJsonPayload(ReactionSummaryViewModel summary) => new
    {
        liked = summary.MyReaction is not null,
        likeCount = summary.TotalCount,
        myReaction = summary.MyReaction,
        countsByType = summary.CountsByType
    };

    private bool IsAjaxRequest() =>
        string.Equals(Request?.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

    private static bool IsUniqueConstraintViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException { Number: 2627 or 2601 };
}
