using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Attachments;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Posts;

[Authorize]
public sealed class PostsController(
    AppDbContext db,
    ICurrentUser currentUser,
    IGroupAuthorizationService groupAuth,
    IPostAttachmentService postAttachmentService,
    IPostFeedService feedService,
    TimeProvider timeProvider,
    IValidator<CreatePostViewModel> createValidator,
    IValidator<EditPostViewModel> editValidator) : Controller
{
    private const int DefaultPageSize = 10;

    [HttpGet]
    public async Task<IActionResult> Index(
        Guid? groupId = null,
        string? cursor = null,
        int pageSize = DefaultPageSize,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (groupId.HasValue)
        {
            if (!await groupAuth.IsActiveMemberAsync(userId, groupId.Value, ct))
            {
                return Forbid();
            }

            return RedirectToAction("Details", "Groups", new { id = groupId.Value, cursor, pageSize });
        }

        var model = await feedService.GetFeedAsync(
            userId,
            groupId: null,
            cursor,
            pageSize,
            new CreatePostViewModel { ReturnUrl = "/Posts" },
            ct);

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(
        [Bind(Prefix = nameof(PostFeedViewModel.CreateForm))] CreatePostViewModel model,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var validation = await createValidator.ValidateAsync(model, ct);
        if (!validation.IsValid)
        {
            return await RejectCreateAsync(
                userId,
                model,
                validation.Errors.Select(e => (e.PropertyName, e.ErrorMessage)),
                ct);
        }

        if (!await groupAuth.IsActiveMemberAsync(userId, model.GroupId, ct))
        {
            return Forbid();
        }

        AttachmentUploadInput? uploadInput = null;
        Stream? uploadStream = null;
        try
        {
            if (model.Attachment is not null)
            {
                uploadStream = model.Attachment.OpenReadStream();
                uploadInput = new AttachmentUploadInput(
                    model.Attachment.FileName,
                    model.Attachment.Length,
                    uploadStream);
            }

            var createResult = await postAttachmentService.CreatePostAsync(
                userId,
                model.GroupId,
                model.Content,
                uploadInput,
                ct);

            if (!createResult.Succeeded)
            {
                return await RejectCreateAsync(
                    userId,
                    model,
                    [(nameof(CreatePostViewModel.Attachment), createResult.ErrorMessage ?? "Tệp đính kèm không hợp lệ.")],
                    ct);
            }
        }
        finally
        {
            if (uploadStream is not null)
            {
                await uploadStream.DisposeAsync();
            }
        }

        TempData["SuccessMessage"] = "Đã đăng bài viết.";
        return LocalReturnUrl.IsValid(model.ReturnUrl)
            ? LocalRedirect(model.ReturnUrl!)
            : RedirectToAction("Index", "Home");
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id, string? returnUrl = null, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var post = await db.Posts
            .AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => new
            {
                p.Id,
                p.GroupId,
                GroupName = p.Group.Name,
                p.AuthorUserId,
                p.Content
            })
            .FirstOrDefaultAsync(ct);

        if (post is null)
        {
            return NotFound();
        }

        if (post.AuthorUserId != userId || !await groupAuth.IsActiveMemberAsync(userId, post.GroupId, ct))
        {
            return Forbid();
        }

        return View(new EditPostViewModel
        {
            Id = post.Id,
            GroupId = post.GroupId,
            GroupName = post.GroupName,
            Content = post.Content,
            ReturnUrl = LocalReturnUrl.IsValid(returnUrl) ? returnUrl : null
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Guid id, EditPostViewModel model, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var post = await db.Posts
            .Include(p => p.Group)
            .FirstOrDefaultAsync(p => p.Id == id, ct);

        if (post is null)
        {
            return NotFound();
        }

        if (post.AuthorUserId != userId || !await groupAuth.IsActiveMemberAsync(userId, post.GroupId, ct))
        {
            return Forbid();
        }

        model.Id = post.Id;
        model.GroupId = post.GroupId;
        model.GroupName = post.Group.Name;

        var validation = await editValidator.ValidateAsync(model, ct);
        if (!validation.IsValid)
        {
            foreach (var error in validation.Errors)
            {
                ModelState.AddModelError(error.PropertyName, error.ErrorMessage);
            }

            return View(model);
        }

        post.Content = model.Content.Trim();
        post.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);

        TempData["SuccessMessage"] = "Đã cập nhật bài viết.";
        return RedirectAfterMutation(model.ReturnUrl, post.GroupId);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, string? returnUrl = null, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var post = await db.Posts.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (post is null)
        {
            return NotFound();
        }

        if (!await groupAuth.CanDeletePostAsync(userId, id, ct))
        {
            return Forbid();
        }

        var now = timeProvider.GetUtcNow();
        post.DeletedAtUtc = now;
        post.DeletedByUserId = userId;

        var attachments = await db.Attachments
            .Where(a => a.PostId == id)
            .ToListAsync(ct);

        foreach (var attachment in attachments)
        {
            attachment.Status = AttachmentStatus.Deleted;
            attachment.DeletedAtUtc = now;
            attachment.DeletedByUserId = userId;
        }

        await db.SaveChangesAsync(ct);

        TempData["SuccessMessage"] = "Đã xóa bài viết.";
        return RedirectAfterMutation(returnUrl, post.GroupId);
    }

    private IActionResult RedirectAfterMutation(string? returnUrl, Guid groupId) =>
        LocalReturnUrl.IsValid(returnUrl)
            ? LocalRedirect(returnUrl!)
            : RedirectToAction("Details", "Groups", new { id = groupId });

    private async Task<IActionResult> RejectCreateAsync(
        Guid userId,
        CreatePostViewModel model,
        IEnumerable<(string Property, string Message)> errors,
        CancellationToken ct)
    {
        var errorList = errors.ToList();

        // Coming from a Group Feed: surface the error there instead of re-rendering the aggregated feed.
        if (LocalReturnUrl.IsGroupUrl(model.ReturnUrl))
        {
            TempData["ErrorMessage"] = string.Join(" ", errorList.Select(e => e.Message));
            return LocalRedirect(model.ReturnUrl!);
        }

        foreach (var (property, message) in errorList)
        {
            var key = string.IsNullOrWhiteSpace(property)
                ? string.Empty
                : $"{nameof(PostFeedViewModel.CreateForm)}.{property}";
            ModelState.AddModelError(key, message);
        }

        var feedModel = await feedService.GetFeedAsync(
            userId,
            groupId: null,
            cursor: null,
            DefaultPageSize,
            model,
            ct);

        return View(nameof(Index), feedModel);
    }
}
