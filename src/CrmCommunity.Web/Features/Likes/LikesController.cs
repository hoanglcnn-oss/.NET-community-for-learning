using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Posts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Likes;

[Authorize]
public sealed class LikesController(
    AppDbContext db,
    ICurrentUser currentUser,
    IGroupAuthorizationService groupAuth,
    TimeProvider timeProvider) : Controller
{
    [HttpPost("/Posts/{postId:guid}/Like")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(Guid postId, string? returnUrl = null, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (!await groupAuth.CanViewPostAsync(userId, postId, ct))
        {
            return Forbid();
        }

        var existing = await db.PostLikes
            .FirstOrDefaultAsync(l => l.PostId == postId && l.UserId == userId, ct);

        bool liked;
        if (existing is not null)
        {
            // Hard-delete on unlike to keep composite PK (PostId, UserId) clean without soft-delete bloat.
            db.PostLikes.Remove(existing);
            await db.SaveChangesAsync(ct);
            liked = false;
        }
        else
        {
            db.PostLikes.Add(new PostLike
            {
                PostId = postId,
                UserId = userId,
                ReactionType = "Like",
                CreatedAtUtc = timeProvider.GetUtcNow()
            });

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Concurrent double-click inserted the same (PostId, UserId) row first: treat as idempotent like.
                db.ChangeTracker.Clear();
            }

            liked = true;
        }

        if (string.Equals(Request?.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase))
        {
            var likeCount = await db.PostLikes.AsNoTracking().CountAsync(l => l.PostId == postId, ct);
            return Json(new { liked, likeCount });
        }

        return LocalReturnUrl.IsValid(returnUrl)
            ? LocalRedirect(returnUrl!)
            : RedirectToAction("Details", "Posts", new { id = postId });
    }
}
