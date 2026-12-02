using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Posts;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Groups;

[Authorize]
public sealed class GroupsController(
    AppDbContext db,
    ICurrentUser currentUser,
    IGroupAuthorizationService groupAuth,
    IPostFeedService feedService,
    TimeProvider timeProvider,
    IValidator<CreateGroupViewModel> createValidator,
    IValidator<EditGroupViewModel> editValidator,
    ILogger<GroupsController> logger) : Controller
{
    private const int DefaultPageSize = 10;

    [HttpGet("/Groups")]
    public async Task<IActionResult> Index(string? q = null, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var trimmedQuery = string.IsNullOrWhiteSpace(q) ? null : q.Trim();

        var query = db.GroupMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.RemovedAtUtc == null);

        if (trimmedQuery is not null)
        {
            query = query.Where(m => m.Group.Name.Contains(trimmedQuery));
        }

        var groups = await query
            .OrderBy(m => m.Group.Name)
            .Select(m => new GroupListItemViewModel(
                m.GroupId,
                m.Group.Name,
                m.Group.Description,
                m.Role,
                m.Group.Members.Count(gm => gm.RemovedAtUtc == null),
                m.Group.CreatedAtUtc))
            .ToListAsync(ct);

        return View(new GroupListViewModel
        {
            SearchQuery = trimmedQuery,
            Groups = groups
        });
    }

    [HttpGet("/Groups/Create")]
    public IActionResult Create()
    {
        return View(new CreateGroupViewModel());
    }

    [HttpPost("/Groups/Create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateGroupViewModel model, CancellationToken ct = default)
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
                ModelState.AddModelError(error.PropertyName, error.ErrorMessage);
            }

            return View(model);
        }

        var now = timeProvider.GetUtcNow();
        var group = new Group
        {
            Id = Guid.NewGuid(),
            Name = model.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim(),
            CreatedByUserId = userId,
            CreatedAtUtc = now
        };

        var ownerMembership = new GroupMember
        {
            Id = Guid.NewGuid(),
            GroupId = group.Id,
            UserId = userId,
            Role = GroupRole.Owner,
            JoinedAtUtc = now
        };

        db.Groups.Add(group);
        db.GroupMembers.Add(ownerMembership);
        await db.SaveChangesAsync(ct);

        logger.LogInformation("User {UserId} created group {GroupId} ({GroupName}).", userId, group.Id, group.Name);
        TempData["SuccessMessage"] = "Đã tạo nhóm mới.";
        return RedirectToAction(nameof(Details), new { id = group.Id });
    }

    [HttpGet("/Groups/{id:guid}")]
    public async Task<IActionResult> Details(
        Guid id,
        string? cursor = null,
        int pageSize = DefaultPageSize,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var myRole = await groupAuth.GetActiveRoleAsync(userId, id, ct);
        if (myRole is null)
        {
            return Forbid();
        }

        var group = await db.Groups
            .AsNoTracking()
            .Where(g => g.Id == id)
            .Select(g => new
            {
                g.Id,
                g.Name,
                g.Description,
                OwnerDisplayName = g.Members
                    .Where(m => m.RemovedAtUtc == null && m.Role == GroupRole.Owner)
                    .Select(m => m.User.DisplayName)
                    .FirstOrDefault() ?? g.CreatedByUser.DisplayName,
                ActiveMemberCount = g.Members.Count(m => m.RemovedAtUtc == null)
            })
            .FirstOrDefaultAsync(ct);

        if (group is null)
        {
            return NotFound();
        }

        var feed = await feedService.GetFeedAsync(
            userId,
            groupId: id,
            cursor,
            pageSize,
            new CreatePostViewModel
            {
                GroupId = id,
                ReturnUrl = $"/Groups/{id}"
            },
            ct);

        var membership = await BuildMembersViewModelAsync(group.Id, group.Name, userId, myRole.Value, ct);

        return View(new GroupFeedViewModel
        {
            GroupId = group.Id,
            GroupName = group.Name,
            GroupDescription = group.Description,
            OwnerDisplayName = group.OwnerDisplayName,
            MyRole = myRole.Value,
            ActiveMemberCount = group.ActiveMemberCount,
            CanModerate = GroupRolePolicy.CanModerate(myRole.Value),
            IsOwner = myRole.Value == GroupRole.Owner,
            CanLeave = GroupRolePolicy.CanLeaveGroup(myRole.Value),
            Feed = feed,
            Membership = membership
        });
    }

    [HttpGet("/Groups/{id:guid}/Edit")]
    public async Task<IActionResult> Edit(Guid id, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (!await groupAuth.CanModerateGroupAsync(userId, id, ct))
        {
            return Forbid();
        }

        var group = await db.Groups
            .AsNoTracking()
            .Where(g => g.Id == id)
            .Select(g => new EditGroupViewModel
            {
                Id = g.Id,
                Name = g.Name,
                Description = g.Description
            })
            .FirstOrDefaultAsync(ct);

        return group is null ? NotFound() : View(group);
    }

    [HttpPost("/Groups/{id:guid}/Edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Guid id, EditGroupViewModel model, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        if (!await groupAuth.CanModerateGroupAsync(userId, id, ct))
        {
            return Forbid();
        }

        var group = await db.Groups.FirstOrDefaultAsync(g => g.Id == id, ct);
        if (group is null)
        {
            return NotFound();
        }

        model.Id = group.Id;
        var validation = await editValidator.ValidateAsync(model, ct);
        if (!validation.IsValid)
        {
            foreach (var error in validation.Errors)
            {
                ModelState.AddModelError(error.PropertyName, error.ErrorMessage);
            }

            return View(model);
        }

        group.Name = model.Name.Trim();
        group.Description = string.IsNullOrWhiteSpace(model.Description) ? null : model.Description.Trim();
        await db.SaveChangesAsync(ct);

        TempData["SuccessMessage"] = "Đã cập nhật thông tin nhóm.";
        return RedirectToAction(nameof(Details), new { id = group.Id });
    }

    [HttpPost("/Groups/{id:guid}/Delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var myRole = await groupAuth.GetActiveRoleAsync(userId, id, ct);
        if (myRole is null || !GroupRolePolicy.CanDeleteGroup(myRole.Value))
        {
            return Forbid();
        }

        var group = await db.Groups.FirstOrDefaultAsync(g => g.Id == id, ct);
        if (group is null)
        {
            return NotFound();
        }

        group.DeletedAtUtc = timeProvider.GetUtcNow();
        group.DeletedByUserId = userId;
        await db.SaveChangesAsync(ct);

        logger.LogInformation("Owner {UserId} soft-deleted group {GroupId}.", userId, id);
        TempData["SuccessMessage"] = "Đã xóa nhóm.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("/Groups/{id:guid}/Members")]
    public async Task<IActionResult> Members(Guid id, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var myRole = await groupAuth.GetActiveRoleAsync(userId, id, ct);
        if (myRole is null)
        {
            return Forbid();
        }

        var group = await db.Groups
            .AsNoTracking()
            .Where(g => g.Id == id)
            .Select(g => new { g.Id, g.Name })
            .FirstOrDefaultAsync(ct);

        if (group is null)
        {
            return NotFound();
        }

        return View(await BuildMembersViewModelAsync(group.Id, group.Name, userId, myRole.Value, ct));
    }

    private async Task<GroupMembersViewModel> BuildMembersViewModelAsync(
        Guid groupId,
        string groupName,
        Guid userId,
        GroupRole myRole,
        CancellationToken ct)
    {
        var activeMembers = await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.GroupId == groupId && m.RemovedAtUtc == null)
            .OrderByDescending(m => m.Role)
            .ThenBy(m => m.JoinedAtUtc)
            .Select(m => new
            {
                m.UserId,
                m.User.DisplayName,
                Email = m.User.Email ?? m.User.UserName ?? string.Empty,
                m.User.Department,
                m.Role,
                m.JoinedAtUtc
            })
            .ToListAsync(ct);

        var memberItems = activeMembers.Select(m => new GroupMemberItemViewModel(
            m.UserId,
            m.DisplayName,
            m.Email,
            m.Department,
            m.Role,
            m.JoinedAtUtc,
            CanChangeRole: GroupRolePolicy.CanChangeRole(myRole, userId, m.UserId, m.Role, m.Role == GroupRole.Admin ? GroupRole.Member : GroupRole.Admin),
            CanRemove: GroupRolePolicy.CanRemoveMember(myRole, userId, m.UserId, m.Role)))
            .ToList();

        var canModerate = GroupRolePolicy.CanModerate(myRole);
        IReadOnlyList<AddGroupMemberOption> availableUsers = [];
        if (canModerate)
        {
            var activeMemberIds = activeMembers.Select(m => m.UserId).ToHashSet();
            availableUsers = await db.Users
                .AsNoTracking()
                .Where(u => u.IsActive && !activeMemberIds.Contains(u.Id))
                .OrderBy(u => u.DisplayName)
                .Select(u => new AddGroupMemberOption(
                    u.Id,
                    u.DisplayName,
                    u.Email ?? u.UserName ?? string.Empty,
                    u.Department))
                .ToListAsync(ct);
        }

        return new GroupMembersViewModel
        {
            GroupId = groupId,
            GroupName = groupName,
            MyRole = myRole,
            CanModerate = canModerate,
            IsOwner = myRole == GroupRole.Owner,
            Members = memberItems,
            AvailableUsers = availableUsers
        };
    }

    [HttpPost("/Groups/{id:guid}/Members/AddBatch")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddMembers(
        Guid id,
        Guid[]? targetUserIds,
        string? returnUrl = null,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var actorRole = await groupAuth.GetActiveRoleAsync(userId, id, ct);
        if (actorRole is null || !GroupRolePolicy.CanAddMember(actorRole.Value, GroupRole.Member))
        {
            return Forbid();
        }

        var distinctIds = (targetUserIds ?? [])
            .Where(x => x != Guid.Empty)
            .Distinct()
            .ToList();

        if (distinctIds.Count == 0)
        {
            TempData["ErrorMessage"] = "Vui lòng chọn ít nhất một nhân viên.";
            return RedirectToLocalOrDetails(id, returnUrl);
        }

        var existingMemberIds = await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.GroupId == id && m.RemovedAtUtc == null && distinctIds.Contains(m.UserId))
            .Select(m => m.UserId)
            .ToListAsync(ct);

        var candidateIds = distinctIds.Except(existingMemberIds).ToList();
        if (candidateIds.Count == 0)
        {
            TempData["ErrorMessage"] = "Các nhân viên được chọn đều đã ở trong nhóm.";
            return RedirectToLocalOrDetails(id, returnUrl);
        }

        var usersToAdd = await db.Users
            .AsNoTracking()
            .Where(u => u.IsActive && candidateIds.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName })
            .ToListAsync(ct);

        if (usersToAdd.Count == 0)
        {
            TempData["ErrorMessage"] = "Không tìm thấy người dùng hợp lệ để thêm vào nhóm.";
            return RedirectToLocalOrDetails(id, returnUrl);
        }

        var now = timeProvider.GetUtcNow();
        foreach (var user in usersToAdd)
        {
            db.GroupMembers.Add(new GroupMember
            {
                Id = Guid.NewGuid(),
                GroupId = id,
                UserId = user.Id,
                Role = GroupRole.Member,
                JoinedAtUtc = now
            });
        }

        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Actor {ActorUserId} batch-added {Count} users to group {GroupId}.",
            userId,
            usersToAdd.Count,
            id);

        TempData["SuccessMessage"] = usersToAdd.Count == 1
            ? $"Đã thêm {usersToAdd[0].DisplayName} vào nhóm với vai trò Member."
            : $"Đã thêm {usersToAdd.Count} thành viên vào nhóm.";

        return RedirectToLocalOrDetails(id, returnUrl);
    }

    private IActionResult RedirectToLocalOrDetails(Guid id, string? returnUrl)
    {
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost("/Groups/{id:guid}/Members/Add")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddMember(
        Guid id,
        Guid targetUserId,
        GroupRole role = GroupRole.Member,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var actorRole = await groupAuth.GetActiveRoleAsync(userId, id, ct);
        if (actorRole is null || !GroupRolePolicy.CanAddMember(actorRole.Value, role))
        {
            return Forbid();
        }

        var targetUser = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == targetUserId && u.IsActive)
            .Select(u => new { u.Id, u.DisplayName })
            .FirstOrDefaultAsync(ct);

        if (targetUser is null)
        {
            TempData["ErrorMessage"] = "Không tìm thấy người dùng hợp lệ để thêm vào nhóm.";
            return RedirectToAction(nameof(Members), new { id });
        }

        var alreadyMember = await db.GroupMembers
            .AsNoTracking()
            .AnyAsync(m => m.GroupId == id && m.UserId == targetUserId && m.RemovedAtUtc == null, ct);

        if (alreadyMember)
        {
            TempData["ErrorMessage"] = "Người dùng này đã là thành viên của nhóm.";
            return RedirectToAction(nameof(Members), new { id });
        }

        db.GroupMembers.Add(new GroupMember
        {
            Id = Guid.NewGuid(),
            GroupId = id,
            UserId = targetUserId,
            Role = role,
            JoinedAtUtc = timeProvider.GetUtcNow()
        });

        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Actor {ActorUserId} added user {TargetUserId} to group {GroupId} with role {Role}.",
            userId,
            targetUserId,
            id,
            role);

        TempData["SuccessMessage"] = $"Đã thêm {targetUser.DisplayName} vào nhóm với vai trò {role}.";
        return RedirectToAction(nameof(Members), new { id });
    }

    [HttpPost("/Groups/{id:guid}/Members/{memberUserId:guid}/Role")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeRole(
        Guid id,
        Guid memberUserId,
        GroupRole newRole,
        string? returnUrl = null,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var actorRole = await groupAuth.GetActiveRoleAsync(userId, id, ct);
        if (actorRole is null)
        {
            return Forbid();
        }

        var targetMembership = await db.GroupMembers
            .FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == memberUserId && m.RemovedAtUtc == null, ct);

        if (targetMembership is null)
        {
            return NotFound();
        }

        if (!GroupRolePolicy.CanChangeRole(actorRole.Value, userId, memberUserId, targetMembership.Role, newRole))
        {
            return Forbid();
        }

        var previousRole = targetMembership.Role;
        targetMembership.Role = newRole;
        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Owner {ActorUserId} changed role of user {TargetUserId} in group {GroupId} from {PreviousRole} to {NewRole}.",
            userId,
            memberUserId,
            id,
            previousRole,
            newRole);

        TempData["SuccessMessage"] = $"Đã đổi vai trò thành {newRole}.";
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToAction(nameof(Members), new { id });
    }

    [HttpPost("/Groups/{id:guid}/Members/{memberUserId:guid}/Remove")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveMember(
        Guid id,
        Guid memberUserId,
        string? returnUrl = null,
        CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var actorRole = await groupAuth.GetActiveRoleAsync(userId, id, ct);
        if (actorRole is null)
        {
            return Forbid();
        }

        var targetMembership = await db.GroupMembers
            .FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == memberUserId && m.RemovedAtUtc == null, ct);

        if (targetMembership is null)
        {
            return NotFound();
        }

        if (!GroupRolePolicy.CanRemoveMember(actorRole.Value, userId, memberUserId, targetMembership.Role))
        {
            return Forbid();
        }

        // Preserve historical posts/comments; revoking membership denies future access immediately.
        targetMembership.RemovedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Actor {ActorUserId} removed user {TargetUserId} from group {GroupId}.",
            userId,
            memberUserId,
            id);

        TempData["SuccessMessage"] = "Đã gỡ thành viên khỏi nhóm.";
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return LocalRedirect(returnUrl);
        }

        return RedirectToAction(nameof(Members), new { id });
    }

    [HttpPost("/Groups/{id:guid}/Leave")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Leave(Guid id, CancellationToken ct = default)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var membership = await db.GroupMembers
            .FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == userId && m.RemovedAtUtc == null, ct);

        if (membership is null)
        {
            return Forbid();
        }

        if (!GroupRolePolicy.CanLeaveGroup(membership.Role))
        {
            TempData["ErrorMessage"] = "Owner không thể tự rời nhóm.";
            return RedirectToAction(nameof(Details), new { id });
        }

        membership.RemovedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);

        logger.LogInformation("User {UserId} left group {GroupId}.", userId, id);
        TempData["SuccessMessage"] = "Bạn đã rời khỏi nhóm.";
        return RedirectToAction(nameof(Index));
    }
}
