using System.Diagnostics;
using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Controllers;

public sealed class HomeController(ICurrentUser currentUser, AppDbContext db) : Controller
{
    [Authorize]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if (currentUser.UserId is not { } userId)
        {
            return Challenge();
        }

        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.Id,
                u.DisplayName,
                Email = u.Email ?? u.UserName ?? string.Empty,
                u.Department,
                u.ExternalIdentityId
            })
            .FirstOrDefaultAsync(ct);

        if (user is null)
        {
            return Challenge();
        }

        var groups = await db.GroupMembers
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.RemovedAtUtc == null)
            .OrderBy(m => m.Group.Name)
            .Select(m => new UserGroupSummary(m.GroupId, m.Group.Name, m.Role))
            .ToListAsync(ct);

        return View(new HomeIndexViewModel
        {
            UserId = user.Id,
            DisplayName = user.DisplayName,
            Email = user.Email,
            Department = user.Department,
            ExternalIdentityId = user.ExternalIdentityId,
            Groups = groups
        });
    }

    [Authorize]
    public IActionResult Privacy()
    {
        return View();
    }

    [AllowAnonymous]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
