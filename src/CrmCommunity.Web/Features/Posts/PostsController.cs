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
    TimeProvider timeProvider,
    IValidator<CreatePostViewModel> createValidator,
    IValidator<EditPostViewModel> editValidator) : Controller
{
    private const int DefaultPageSize = 10;
    private const int MaxPageSize = 50;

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

        if (groupId.HasValue && !await groupAuth.IsActiveMemberAsync(userId, groupId.Value, ct))
        {
            return Forbid();
        }

        var normalizedPageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var model = await BuildFeedViewModelAsync(userId, groupId, cursor, normalizedPageSize, createForm: null, ct);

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
            foreach (var error in validation.Errors)
            {
                var key = string.IsNullOrWhiteSpace(error.PropertyName)
                    ? string.Empty
                    : $"{nameof(PostFeedViewModel.CreateForm)}.{error.PropertyName}";
                ModelState.AddModelError(key, error.ErrorMessage);
            }

            if (model.ReturnGroupId.HasValue &&
                !await groupAuth.IsActiveMemberAsync(userId, model.ReturnGroupId.Value, ct))
            {
                return Forbid();
            }

            var feedModel = await BuildFeedViewModelAsync(
                userId,
                model.ReturnGroupId,
                cursor: null,
                DefaultPageSize,
                createForm: model,
                ct);

            return View(nameof(Index), feedModel);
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
                ModelState.AddModelError(
                    $"{nameof(PostFeedViewModel.CreateForm)}.{nameof(CreatePostViewModel.Attachment)}",
                    createResult.ErrorMessage ?? "Tệp đính kèm không hợp lệ.");

                if (model.ReturnGroupId.HasValue &&
                    !await groupAuth.IsActiveMemberAsync(userId, model.ReturnGroupId.Value, ct))
                {
                    return Forbid();
                }

                var feedModel = await BuildFeedViewModelAsync(
                    userId,
                    model.ReturnGroupId,
                    cursor: null,
                    DefaultPageSize,
                    createForm: model,
                    ct);

                return View(nameof(Index), feedModel);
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
        return RedirectToAction(nameof(Index), new { groupId = model.ReturnGroupId });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id, CancellationToken ct = default)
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
            Content = post.Content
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
        return RedirectToAction(nameof(Index), new { groupId = post.GroupId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, Guid? returnGroupId = null, CancellationToken ct = default)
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

        var activeAttachments = await db.Attachments
            .Where(a => a.PostId == id)
            .ToListAsync(ct);

        foreach (var attachment in activeAttachments)
        {
            attachment.Status = AttachmentStatus.Deleted;
            attachment.DeletedAtUtc = now;
            attachment.DeletedByUserId = userId;
        }

        await db.SaveChangesAsync(ct);

        TempData["SuccessMessage"] = "Đã xóa bài viết.";
        return RedirectToAction(nameof(Index), new { groupId = returnGroupId });
    }

    private async Task<PostFeedViewModel> BuildFeedViewModelAsync(
        Guid userId,
        Guid? groupId,
        string? cursor,
        int pageSize,
        CreatePostViewModel? createForm,
        CancellationToken ct)
    {
        var groups = await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.RemovedAtUtc == null)
            .OrderBy(m => m.Group.Name)
            .Select(m => new UserGroupOption(m.GroupId, m.Group.Name, m.Role))
            .ToListAsync(ct);

        var roleByGroup = groups.ToDictionary(g => g.GroupId, g => g.Role);

        var query = db.Posts.AsNoTracking();
        query = groupId.HasValue
            ? query.Where(p => p.GroupId == groupId.Value)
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
                .Select(a => new
                {
                    a.Id,
                    a.PostId,
                    a.OriginalFileName,
                    a.ContentType,
                    a.SizeBytes
                })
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

        var posts = pageRows.Select(p =>
        {
            roleByGroup.TryGetValue(p.GroupId, out var role);
            var isAuthor = p.AuthorUserId == userId;
            var canDelete = isAuthor || role is GroupRole.Admin or GroupRole.Owner;
            var postAttachments = attachmentsByPost.TryGetValue(p.Id, out var list)
                ? (IReadOnlyList<PostAttachmentViewModel>)list
                : [];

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
                Attachments: postAttachments);
        }).ToList();

        var nextCursor = hasMore && posts.Count > 0
            ? FeedCursor.Encode(posts[^1].CreatedAtUtc, posts[^1].Id)
            : null;

        var selectedGroupName = groupId.HasValue
            ? groups.FirstOrDefault(g => g.GroupId == groupId.Value)?.GroupName
            : null;

        var defaultGroupId = groupId ?? (groups.Count > 0 ? groups[0].GroupId : Guid.Empty);
        var resolvedCreateForm = createForm ?? new CreatePostViewModel
        {
            GroupId = defaultGroupId,
            ReturnGroupId = groupId
        };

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
