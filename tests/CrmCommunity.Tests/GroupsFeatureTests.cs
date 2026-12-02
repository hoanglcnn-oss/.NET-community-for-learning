using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Groups;
using CrmCommunity.Web.Features.Posts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrmCommunity.Tests;

public sealed class GroupsFeatureTests
{
    [Theory]
    [InlineData(GroupRole.Owner, GroupRole.Member, true)]
    [InlineData(GroupRole.Owner, GroupRole.Admin, true)]
    [InlineData(GroupRole.Owner, GroupRole.Owner, false)]
    [InlineData(GroupRole.Admin, GroupRole.Member, true)]
    [InlineData(GroupRole.Admin, GroupRole.Admin, false)]
    [InlineData(GroupRole.Member, GroupRole.Member, false)]
    public void GroupRolePolicy_CanAddMember_Enforces_Role_Hierarchy(
        GroupRole actorRole,
        GroupRole targetRole,
        bool expected)
    {
        Assert.Equal(expected, GroupRolePolicy.CanAddMember(actorRole, targetRole));
    }

    [Fact]
    public void GroupRolePolicy_CanChangeRole_Only_Allows_Owner_Changing_NonOwner_Between_Member_And_Admin()
    {
        var actorId = Guid.NewGuid();
        var otherId = Guid.NewGuid();

        Assert.True(GroupRolePolicy.CanChangeRole(GroupRole.Owner, actorId, otherId, GroupRole.Member, GroupRole.Admin));
        Assert.True(GroupRolePolicy.CanChangeRole(GroupRole.Owner, actorId, otherId, GroupRole.Admin, GroupRole.Member));

        // Cannot promote to Owner or change self or non-owner acting
        Assert.False(GroupRolePolicy.CanChangeRole(GroupRole.Owner, actorId, otherId, GroupRole.Member, GroupRole.Owner));
        Assert.False(GroupRolePolicy.CanChangeRole(GroupRole.Owner, actorId, actorId, GroupRole.Owner, GroupRole.Admin));
        Assert.False(GroupRolePolicy.CanChangeRole(GroupRole.Admin, actorId, otherId, GroupRole.Member, GroupRole.Admin));
        Assert.False(GroupRolePolicy.CanChangeRole(GroupRole.Member, actorId, otherId, GroupRole.Member, GroupRole.Admin));
    }

    [Fact]
    public void GroupRolePolicy_CanRemoveMember_Enforces_Permissions_And_Self_Protection()
    {
        var actorId = Guid.NewGuid();
        var targetId = Guid.NewGuid();

        Assert.True(GroupRolePolicy.CanRemoveMember(GroupRole.Owner, actorId, targetId, GroupRole.Member));
        Assert.True(GroupRolePolicy.CanRemoveMember(GroupRole.Owner, actorId, targetId, GroupRole.Admin));
        Assert.False(GroupRolePolicy.CanRemoveMember(GroupRole.Owner, actorId, actorId, GroupRole.Owner));

        Assert.True(GroupRolePolicy.CanRemoveMember(GroupRole.Admin, actorId, targetId, GroupRole.Member));
        Assert.False(GroupRolePolicy.CanRemoveMember(GroupRole.Admin, actorId, targetId, GroupRole.Admin));
        Assert.False(GroupRolePolicy.CanRemoveMember(GroupRole.Admin, actorId, targetId, GroupRole.Owner));

        Assert.False(GroupRolePolicy.CanRemoveMember(GroupRole.Member, actorId, targetId, GroupRole.Member));
    }

    [Fact]
    public void GroupRolePolicy_Leave_And_Delete_Rules()
    {
        Assert.False(GroupRolePolicy.CanLeaveGroup(GroupRole.Owner));
        Assert.True(GroupRolePolicy.CanLeaveGroup(GroupRole.Admin));
        Assert.True(GroupRolePolicy.CanLeaveGroup(GroupRole.Member));

        Assert.True(GroupRolePolicy.CanDeleteGroup(GroupRole.Owner));
        Assert.False(GroupRolePolicy.CanDeleteGroup(GroupRole.Admin));
        Assert.False(GroupRolePolicy.CanDeleteGroup(GroupRole.Member));
    }

    [Fact]
    public async Task GroupValidators_Reject_Invalid_Name_And_TooLong_Description()
    {
        var createValidator = new CreateGroupViewModelValidator();
        var editValidator = new EditGroupViewModelValidator();

        var tooShort = await createValidator.ValidateAsync(new CreateGroupViewModel { Name = " A " });
        Assert.False(tooShort.IsValid);

        var tooLongDesc = await editValidator.ValidateAsync(new EditGroupViewModel
        {
            Id = Guid.NewGuid(),
            Name = "Sales Team",
            Description = new string('x', CreateGroupViewModelValidator.MaxDescriptionLength + 1)
        });
        Assert.False(tooLongDesc.IsValid);

        var valid = await createValidator.ValidateAsync(new CreateGroupViewModel
        {
            Name = "Kinh doanh",
            Description = "Nhóm trao đổi nội bộ"
        });
        Assert.True(valid.IsValid);
    }

    [Fact]
    public async Task GroupsController_Denies_NonMember_And_Member_Moderation_Actions()
    {
        var nonMemberController = CreateController(activeRole: null);
        Assert.IsType<ForbidResult>(await nonMemberController.Details(Guid.NewGuid()));
        Assert.IsType<ForbidResult>(await nonMemberController.Members(Guid.NewGuid()));

        var memberController = CreateController(activeRole: GroupRole.Member);
        Assert.IsType<ForbidResult>(await memberController.Edit(Guid.NewGuid()));
        Assert.IsType<ForbidResult>(await memberController.Delete(Guid.NewGuid()));
        Assert.IsType<ForbidResult>(await memberController.AddMember(Guid.NewGuid(), Guid.NewGuid(), GroupRole.Member));

        var adminController = CreateController(activeRole: GroupRole.Admin);
        Assert.IsType<ForbidResult>(await adminController.Delete(Guid.NewGuid()));
        Assert.IsType<ForbidResult>(await adminController.AddMember(Guid.NewGuid(), Guid.NewGuid(), GroupRole.Admin));
    }

    private static GroupsController CreateController(GroupRole? activeRole)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=GroupsTestOnly;Trusted_Connection=True;")
            .Options;

        return new GroupsController(
            db: new AppDbContext(options),
            currentUser: new StubCurrentUser(Guid.NewGuid()),
            groupAuth: new StubGroupAuthorizationService(activeRole),
            feedService: new StubPostFeedService(),
            timeProvider: TimeProvider.System,
            createValidator: new CreateGroupViewModelValidator(),
            editValidator: new EditGroupViewModelValidator(),
            logger: NullLogger<GroupsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
    }

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class StubGroupAuthorizationService(GroupRole? activeRole) : IGroupAuthorizationService
    {
        public Task<GroupRole?> GetActiveRoleAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult(activeRole);

        public Task<bool> IsActiveMemberAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult(activeRole.HasValue);

        public Task<bool> CanModerateGroupAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult(activeRole is GroupRole.Owner or GroupRole.Admin);

        public Task<bool> CanViewPostAsync(Guid userId, Guid postId, CancellationToken ct = default)
            => Task.FromResult(activeRole.HasValue);

        public Task<bool> CanDeletePostAsync(Guid userId, Guid postId, CancellationToken ct = default)
            => Task.FromResult(activeRole is GroupRole.Owner or GroupRole.Admin);

        public Task<bool> CanDeleteCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
            => Task.FromResult(activeRole is GroupRole.Owner or GroupRole.Admin);

        public Task<bool> CanReactToCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
            => Task.FromResult(activeRole.HasValue);

        public Task<bool> CanDownloadAttachmentAsync(Guid userId, Guid attachmentId, CancellationToken ct = default)
            => Task.FromResult(activeRole.HasValue);
    }

    private sealed class StubPostFeedService : IPostFeedService
    {
        public Task<PostFeedViewModel> GetFeedAsync(
            Guid userId,
            Guid? groupId,
            string? cursor,
            int pageSize,
            CreatePostViewModel? createForm = null,
            CancellationToken ct = default)
            => Task.FromResult(new PostFeedViewModel
            {
                Groups = [],
                Posts = [],
                PageSize = pageSize,
                CreateForm = createForm ?? new CreatePostViewModel()
            });
    }
}
