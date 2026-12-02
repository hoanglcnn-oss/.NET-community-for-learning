using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Attachments;
using CrmCommunity.Web.Features.Comments;
using CrmCommunity.Web.Features.Likes;
using CrmCommunity.Web.Features.Posts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrmCommunity.Tests;

public sealed class CommentsAndLikesFeatureTests
{
    [Fact]
    public async Task CommentValidators_Reject_Blank_And_TooLong_Content()
    {
        var createValidator = new CreateCommentViewModelValidator();
        var editValidator = new EditCommentViewModelValidator();

        Assert.False((await createValidator.ValidateAsync(new CreateCommentViewModel { Content = "   " })).IsValid);
        Assert.False((await createValidator.ValidateAsync(new CreateCommentViewModel
        {
            Content = new string('a', CreateCommentViewModelValidator.MaxContentLength + 1)
        })).IsValid);
        Assert.True((await createValidator.ValidateAsync(new CreateCommentViewModel { Content = "Bình luận hợp lệ" })).IsValid);

        Assert.False((await editValidator.ValidateAsync(new EditCommentViewModel { Content = "\t\n" })).IsValid);
        Assert.True((await editValidator.ValidateAsync(new EditCommentViewModel { Content = "Đã sửa" })).IsValid);
    }

    [Fact]
    public void Comments_Query_Applies_SoftDelete_Filter_And_Chronological_Ordering()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=CommentQueryCheckOnly;Trusted_Connection=True;")
            .Options;

        using var db = new AppDbContext(options);
        var postId = Guid.NewGuid();

        var sql = db.Comments
            .AsNoTracking()
            .Where(c => c.PostId == postId)
            .OrderBy(c => c.CreatedAtUtc)
            .ThenBy(c => c.Id)
            .Take(20)
            .ToQueryString();

        Assert.Contains("[c].[DeletedAtUtc] IS NULL", sql);
        Assert.Contains("ORDER BY [c].[CreatedAtUtc], [c].[Id]", sql);
    }

    [Fact]
    public async Task LikesController_Toggle_Returns_Forbid_When_User_Cannot_View_Post()
    {
        var controller = CreateLikesController(canViewPost: false);

        var result = await controller.Toggle(Guid.NewGuid());

        Assert.IsType<ForbidResult>(result);
    }

    [Theory]
    [InlineData(null, true, "Like")]
    [InlineData("", true, "Like")]
    [InlineData("love", true, "Love")]
    [InlineData("HAHA", true, "Haha")]
    [InlineData("invalid-emoji", false, "")]
    public void ReactionCatalog_TryNormalize_Validates_And_Normalizes(string? raw, bool expectedOk, string expectedCanonical)
    {
        var ok = ReactionCatalog.TryNormalize(raw, out var canonical);

        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedCanonical, canonical);
    }

    [Fact]
    public async Task LikesController_Rejects_Invalid_ReactionType_And_Unauthorized_Comment_Reaction()
    {
        var controller = CreateLikesController(canViewPost: true, canReactToComment: false);

        var badPostResult = await controller.Toggle(Guid.NewGuid(), reactionType: "Hack");
        Assert.IsType<BadRequestObjectResult>(badPostResult);

        var badCommentResult = await controller.ToggleComment(Guid.NewGuid(), reactionType: "Hack");
        Assert.IsType<BadRequestObjectResult>(badCommentResult);

        var forbidCommentResult = await controller.ToggleComment(Guid.NewGuid(), reactionType: "Love");
        Assert.IsType<ForbidResult>(forbidCommentResult);
    }

    [Fact]
    public async Task CommentsController_Create_And_Delete_Return_Forbid_When_Unauthorized()
    {
        var controller = CreateCommentsController(canViewPost: false, canDeleteComment: false);

        var createResult = await controller.Create(Guid.NewGuid(), new CreateCommentViewModel { Content = "Test" });
        Assert.IsType<ForbidResult>(createResult);

        var deleteResult = await controller.Delete(Guid.NewGuid());
        Assert.IsType<ForbidResult>(deleteResult);
    }

    [Fact]
    public async Task PostsController_Details_Returns_Forbid_When_User_Cannot_View_Post()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=PostDetailGuardOnly;Trusted_Connection=True;")
            .Options;

        var controller = new PostsController(
            db: new AppDbContext(options),
            currentUser: new StubCurrentUser(Guid.NewGuid()),
            groupAuth: new StubGroupAuthorizationService(canViewPost: false, canDeleteComment: false),
            postAttachmentService: new StubPostAttachmentService(),
            feedService: new StubPostFeedService(),
            timeProvider: TimeProvider.System,
            createValidator: new CreatePostViewModelValidator(),
            editValidator: new EditPostViewModelValidator())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.Details(Guid.NewGuid());

        Assert.IsType<ForbidResult>(result);
    }

    private static LikesController CreateLikesController(bool canViewPost, bool canReactToComment = false)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=LikesGuardOnly;Trusted_Connection=True;")
            .Options;

        return new LikesController(
            db: new AppDbContext(options),
            currentUser: new StubCurrentUser(Guid.NewGuid()),
            groupAuth: new StubGroupAuthorizationService(canViewPost, canDeleteComment: false, canReactToComment),
            timeProvider: TimeProvider.System,
            logger: NullLogger<LikesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static CommentsController CreateCommentsController(bool canViewPost, bool canDeleteComment)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=CommentsGuardOnly;Trusted_Connection=True;")
            .Options;

        return new CommentsController(
            db: new AppDbContext(options),
            currentUser: new StubCurrentUser(Guid.NewGuid()),
            groupAuth: new StubGroupAuthorizationService(canViewPost, canDeleteComment),
            timeProvider: TimeProvider.System,
            createValidator: new CreateCommentViewModelValidator(),
            editValidator: new EditCommentViewModelValidator())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class StubGroupAuthorizationService(
        bool canViewPost,
        bool canDeleteComment,
        bool canReactToComment = false) : IGroupAuthorizationService
    {
        public Task<GroupRole?> GetActiveRoleAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult<GroupRole?>(canViewPost ? GroupRole.Member : null);

        public Task<bool> IsActiveMemberAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult(canViewPost);

        public Task<bool> CanModerateGroupAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> CanViewPostAsync(Guid userId, Guid postId, CancellationToken ct = default)
            => Task.FromResult(canViewPost);

        public Task<bool> CanDeletePostAsync(Guid userId, Guid postId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> CanDeleteCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
            => Task.FromResult(canDeleteComment);

        public Task<bool> CanReactToCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
            => Task.FromResult(canReactToComment);

        public Task<bool> CanDownloadAttachmentAsync(Guid userId, Guid attachmentId, CancellationToken ct = default)
            => Task.FromResult(canViewPost);
    }

    private sealed class StubPostAttachmentService : IPostAttachmentService
    {
        public Task<CreatePostResult> CreatePostAsync(
            Guid userId,
            Guid groupId,
            string content,
            AttachmentUploadInput? attachment,
            CancellationToken ct = default)
            => Task.FromResult(new CreatePostResult(true, Guid.NewGuid()));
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
