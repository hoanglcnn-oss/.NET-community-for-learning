using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Data.ResourceLab;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Web.Data;

public static class DevDataSeeder
{
    public const string DefaultDemoPassword = "DemoUser!2026";

    public static async Task SeedAsync(IServiceProvider services, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var resourceLabDb = scope.ServiceProvider.GetRequiredService<ResourceLabDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<CommunityUser>>();
        var timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();

        await db.Database.MigrateAsync(ct);
        await resourceLabDb.Database.MigrateAsync(ct);

        if (await db.Users.AnyAsync(ct))
        {
            return;
        }

        var now = timeProvider.GetUtcNow();

        var owner = await EnsureUserAsync(userManager, "owner@demo.local", "Minh Owner", "Sales", "CRM-EMP-001", now);
        var member = await EnsureUserAsync(userManager, "member@demo.local", "Lan Member", "Customer Care", "CRM-EMP-002", now);
        var outsider = await EnsureUserAsync(userManager, "outsider@demo.local", "Tuan Outsider", "Operations", "CRM-EMP-003", now);

        var salesGroup = new Group
        {
            Id = Guid.NewGuid(),
            Name = "Sales Playbook",
            Description = "Internal notes, customer handling guides, and Q&A for the sales team.",
            CreatedByUserId = owner.Id,
            CreatedAtUtc = now.AddDays(-5)
        };

        var newsGroup = new Group
        {
            Id = Guid.NewGuid(),
            Name = "Company Announcements",
            Description = "General internal updates for all staff.",
            CreatedByUserId = owner.Id,
            CreatedAtUtc = now.AddDays(-7)
        };

        db.Groups.AddRange(salesGroup, newsGroup);

        db.GroupMembers.AddRange(
            new GroupMember { Id = Guid.NewGuid(), GroupId = salesGroup.Id, UserId = owner.Id, Role = GroupRole.Owner, JoinedAtUtc = now.AddDays(-5) },
            new GroupMember { Id = Guid.NewGuid(), GroupId = salesGroup.Id, UserId = member.Id, Role = GroupRole.Member, JoinedAtUtc = now.AddDays(-4) },
            new GroupMember { Id = Guid.NewGuid(), GroupId = newsGroup.Id, UserId = owner.Id, Role = GroupRole.Owner, JoinedAtUtc = now.AddDays(-7) },
            new GroupMember { Id = Guid.NewGuid(), GroupId = newsGroup.Id, UserId = member.Id, Role = GroupRole.Member, JoinedAtUtc = now.AddDays(-6) },
            new GroupMember { Id = Guid.NewGuid(), GroupId = newsGroup.Id, UserId = outsider.Id, Role = GroupRole.Member, JoinedAtUtc = now.AddDays(-6) }
        );

        var post1 = new Post
        {
            Id = Guid.NewGuid(),
            GroupId = salesGroup.Id,
            AuthorUserId = owner.Id,
            Content = "Welcome to Sales Playbook. Use this group to share customer handling checklists and internal documents.",
            CreatedAtUtc = now.AddDays(-2)
        };

        var post2 = new Post
        {
            Id = Guid.NewGuid(),
            GroupId = newsGroup.Id,
            AuthorUserId = owner.Id,
            Content = "CRM Community standalone prototype is live. Demo accounts are pre-seeded for Owner, Member, and Outsider.",
            CreatedAtUtc = now.AddDays(-1)
        };

        db.Posts.AddRange(post1, post2);

        db.Comments.Add(new Comment
        {
            Id = Guid.NewGuid(),
            PostId = post1.Id,
            AuthorUserId = member.Id,
            Content = "Confirmed, I can see this post as a Sales Playbook member.",
            CreatedAtUtc = now.AddHours(-12)
        });

        await db.SaveChangesAsync(ct);
    }

    private static async Task<CommunityUser> EnsureUserAsync(
        UserManager<CommunityUser> userManager,
        string email,
        string displayName,
        string department,
        string externalId,
        DateTimeOffset now)
    {
        var existing = await userManager.FindByEmailAsync(email);
        if (existing is not null)
        {
            return existing;
        }

        var user = new CommunityUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            DisplayName = displayName,
            Department = department,
            ExternalIdentityId = externalId,
            IsActive = true,
            CreatedAtUtc = now
        };

        var result = await userManager.CreateAsync(user, DefaultDemoPassword);
        if (!result.Succeeded)
        {
            var errors = string.Join("; ", result.Errors.Select(e => e.Description));
            throw new InvalidOperationException($"Failed to seed user {email}: {errors}");
        }

        return user;
    }
}
