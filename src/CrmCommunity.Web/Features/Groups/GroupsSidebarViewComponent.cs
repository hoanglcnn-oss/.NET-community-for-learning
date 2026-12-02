using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Features.Groups;

public sealed record GroupSidebarItemViewModel(
    Guid Id,
    string Name,
    GroupRole Role,
    int ActiveMemberCount);

public sealed class GroupsSidebarViewModel
{
    public required IReadOnlyList<GroupSidebarItemViewModel> Groups { get; init; }
    public Guid? ActiveGroupId { get; init; }
    public bool IsGroupsIndex { get; init; }
}

public sealed class GroupsSidebarViewComponent(
    AppDbContext db,
    ICurrentUser currentUser) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        if (currentUser.UserId is not { } userId)
        {
            return Content(string.Empty);
        }

        var routeValues = ViewContext.RouteData.Values;
        var action = routeValues["action"]?.ToString() ?? "";
        Guid? activeGroupId = null;
        if (routeValues.TryGetValue("id", out var idObj) &&
            Guid.TryParse(idObj?.ToString(), out var parsedId))
        {
            activeGroupId = parsedId;
        }

        var groups = await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.RemovedAtUtc == null)
            .OrderBy(m => m.Group.Name)
            .Select(m => new GroupSidebarItemViewModel(
                m.GroupId,
                m.Group.Name,
                m.Role,
                m.Group.Members.Count(gm => gm.RemovedAtUtc == null)))
            .ToListAsync(HttpContext.RequestAborted);

        return View(new GroupsSidebarViewModel
        {
            Groups = groups,
            ActiveGroupId = activeGroupId,
            IsGroupsIndex = string.Equals(action, "Index", StringComparison.OrdinalIgnoreCase)
        });
    }
}
