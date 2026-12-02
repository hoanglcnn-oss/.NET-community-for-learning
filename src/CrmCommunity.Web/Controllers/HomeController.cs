using System.Diagnostics;
using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Features.Posts;
using CrmCommunity.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Controllers;

public sealed class HomeController(
    ICurrentUser currentUser,
    AppDbContext db,
    IPostFeedService feedService) : Controller
{
    private const int DefaultPageSize = 10;

    [Authorize]
    public async Task<IActionResult> Index(
        string? cursor = null,
        int pageSize = DefaultPageSize,
        CancellationToken ct = default)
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

        var feed = await feedService.GetFeedAsync(
            userId,
            groupId: null,
            cursor,
            pageSize,
            new CreatePostViewModel { ReturnUrl = "/" },
            ct);

        return View(new HomeIndexViewModel
        {
            UserId = user.Id,
            DisplayName = user.DisplayName,
            Email = user.Email,
            Department = user.Department,
            ExternalIdentityId = user.ExternalIdentityId,
            Feed = feed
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
