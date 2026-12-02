using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Posts;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Comments;

[Authorize]
public sealed class CommentsController(
    AppDbContext db,
    ICurrentUser currentUser,
    IGroupAuthorizationService groupAuth,
    TimeProvider timeProvider,
    IValidator<CreateCommentViewModel> createValidator,
    IValidator<EditCommentViewModel> editValidator) : Controller
{
    [HttpPost("/Posts/{postId:guid}/Comments")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Guid postId, CreateCommentViewModel model, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (!await groupAuth.CanViewPostAsync(userId, postId, ct))
        {
            return Forbid();
        }

        var validation = await createValidator.ValidateAsync(model, ct);
        if (!validation.IsValid)
        {
            TempData["ErrorMessage"] = string.Join(" ", validation.Errors.Select(e => e.ErrorMessage));
            return RedirectBack(postId, model.ReturnUrl);
        }

        db.Comments.Add(new Comment
        {
            Id = Guid.NewGuid(),
            PostId = postId,
            AuthorUserId = userId,
            Content = model.Content.Trim(),
            CreatedAtUtc = timeProvider.GetUtcNow()
        });

        await db.SaveChangesAsync(ct);

        TempData["SuccessMessage"] = "Đã thêm bình luận.";
        return RedirectBack(postId, model.ReturnUrl);
    }

    [HttpGet("/Comments/{id:guid}/Edit")]
    public async Task<IActionResult> Edit(Guid id, string? returnUrl = null, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var comment = await db.Comments
            .AsNoTracking()
            .Where(c => c.Id == id && c.Post.DeletedAtUtc == null)
            .Select(c => new
            {
                c.Id,
                c.PostId,
                c.AuthorUserId,
                c.Content,
                c.Post.GroupId
            })
            .FirstOrDefaultAsync(ct);

        if (comment is null)
        {
            return NotFound();
        }

        if (comment.AuthorUserId != userId || !await groupAuth.IsActiveMemberAsync(userId, comment.GroupId, ct))
        {
            return Forbid();
        }

        return View(new EditCommentViewModel
        {
            Id = comment.Id,
            PostId = comment.PostId,
            Content = comment.Content,
            ReturnUrl = LocalReturnUrl.IsValid(returnUrl) ? returnUrl : null
        });
    }

    [HttpPost("/Comments/{id:guid}/Edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Guid id, EditCommentViewModel model, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var comment = await db.Comments
            .Include(c => c.Post)
            .FirstOrDefaultAsync(c => c.Id == id && c.Post.DeletedAtUtc == null, ct);

        if (comment is null)
        {
            return NotFound();
        }

        if (comment.AuthorUserId != userId || !await groupAuth.IsActiveMemberAsync(userId, comment.Post.GroupId, ct))
        {
            return Forbid();
        }

        model.Id = comment.Id;
        model.PostId = comment.PostId;

        var validation = await editValidator.ValidateAsync(model, ct);
        if (!validation.IsValid)
        {
            foreach (var error in validation.Errors)
            {
                ModelState.AddModelError(error.PropertyName, error.ErrorMessage);
            }

            return View(model);
        }

        comment.Content = model.Content.Trim();
        comment.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);

        TempData["SuccessMessage"] = "Đã cập nhật bình luận.";
        return RedirectBack(comment.PostId, model.ReturnUrl);
    }

    [HttpPost("/Comments/{id:guid}/Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, string? returnUrl = null, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (!await groupAuth.CanDeleteCommentAsync(userId, id, ct))
        {
            return Forbid();
        }

        var comment = await db.Comments.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (comment is null)
        {
            return NotFound();
        }

        comment.DeletedAtUtc = timeProvider.GetUtcNow();
        comment.DeletedByUserId = userId;
        await db.SaveChangesAsync(ct);

        TempData["SuccessMessage"] = "Đã xóa bình luận.";
        return RedirectBack(comment.PostId, returnUrl);
    }

    private IActionResult RedirectBack(Guid postId, string? returnUrl) =>
        LocalReturnUrl.IsValid(returnUrl)
            ? LocalRedirect(returnUrl!)
            : RedirectToAction("Details", "Posts", new { id = postId });
}
