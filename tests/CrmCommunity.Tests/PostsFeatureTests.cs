using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Attachments;
using CrmCommunity.Web.Features.Posts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CrmCommunity.Tests;

public sealed class PostsFeatureTests
{
    [Fact]
    public void FeedCursor_Encode_Decode_RoundTrip_Preserves_Ticks_And_Guid()
    {
        var originalTime = new DateTimeOffset(2026, 12, 1, 9, 30, 15, 123, TimeSpan.FromHours(7));
        var originalId = Guid.NewGuid();

        var token = FeedCursor.Encode(originalTime, originalId);
        var decoded = FeedCursor.TryDecode(token, out var parsedTime, out var parsedId);

        Assert.True(decoded);
        Assert.Equal(originalTime.ToUniversalTime(), parsedTime);
        Assert.Equal(TimeSpan.Zero, parsedTime.Offset);
        Assert.Equal(originalId, parsedId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64-!!!")]
    [InlineData("invalid-payload")]
    public void FeedCursor_TryDecode_Rejects_Invalid_Tokens(string? raw)
    {
        var ok = FeedCursor.TryDecode(raw, out _, out _);

        Assert.False(ok);
    }

    [Fact]
    public async Task CreatePostValidator_Rejects_Empty_Group_Blank_Content_And_Too_Long_Content()
    {
        var validator = new CreatePostViewModelValidator();

        var emptyResult = await validator.ValidateAsync(new CreatePostViewModel
        {
            GroupId = Guid.Empty,
            Content = "   "
        });

        Assert.False(emptyResult.IsValid);
        Assert.Contains(emptyResult.Errors, e => e.PropertyName == nameof(CreatePostViewModel.GroupId));
        Assert.Contains(emptyResult.Errors, e => e.PropertyName == nameof(CreatePostViewModel.Content));

        var tooLongResult = await validator.ValidateAsync(new CreatePostViewModel
        {
            GroupId = Guid.NewGuid(),
            Content = new string('a', CreatePostViewModelValidator.MaxContentLength + 1)
        });

        Assert.False(tooLongResult.IsValid);
        Assert.Contains(tooLongResult.Errors, e => e.PropertyName == nameof(CreatePostViewModel.Content));

        var validResult = await validator.ValidateAsync(new CreatePostViewModel
        {
            GroupId = Guid.NewGuid(),
            Content = "Nội dung hợp lệ"
        });

        Assert.True(validResult.IsValid);
    }

    [Fact]
    public async Task EditPostValidator_Rejects_Whitespace_And_Allows_Valid_Content()
    {
        var validator = new EditPostViewModelValidator();

        var invalid = await validator.ValidateAsync(new EditPostViewModel { Content = " \r\n " });
        Assert.False(invalid.IsValid);

        var valid = await validator.ValidateAsync(new EditPostViewModel { Content = "Đã cập nhật" });
        Assert.True(valid.IsValid);
    }

    [Fact]
    public void CompositeCursor_Query_Translates_To_SqlServer_Sql()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=QueryCheckOnly;Trusted_Connection=True;")
            .Options;

        using var db = new AppDbContext(options);
        var cursorTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var cursorId = Guid.NewGuid();

        var sql = db.Posts
            .AsNoTracking()
            .Where(p => p.CreatedAtUtc < cursorTime || (p.CreatedAtUtc == cursorTime && p.Id.CompareTo(cursorId) < 0))
            .OrderByDescending(p => p.CreatedAtUtc)
            .ThenByDescending(p => p.Id)
            .Take(11)
            .ToQueryString();

        Assert.Contains("ORDER BY [p].[CreatedAtUtc] DESC, [p].[Id] DESC", sql);
        Assert.Contains("[p].[DeletedAtUtc] IS NULL", sql);
    }

    [Fact]
    public async Task Index_With_GroupId_Returns_Forbid_When_Not_Active_Member()
    {
        var controller = CreateController(isActiveMember: false);

        var result = await controller.Index(groupId: Guid.NewGuid());

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task Create_Returns_Forbid_When_Not_Active_Member()
    {
        var controller = CreateController(isActiveMember: false);

        var result = await controller.Create(new CreatePostViewModel
        {
            GroupId = Guid.NewGuid(),
            Content = "Thử đăng vào nhóm không thuộc về mình"
        });

        Assert.IsType<ForbidResult>(result);
    }

    private static PostsController CreateController(bool isActiveMember)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=ControllerTestOnly;Trusted_Connection=True;")
            .Options;

        var controller = new PostsController(
            db: new AppDbContext(options),
            currentUser: new StubCurrentUser(Guid.NewGuid()),
            groupAuth: new StubGroupAuthorizationService(isActiveMember),
            postAttachmentService: new StubPostAttachmentService(),
            feedService: new StubPostFeedService(),
            timeProvider: TimeProvider.System,
            createValidator: new CreatePostViewModelValidator(),
            editValidator: new EditPostViewModelValidator())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        return controller;
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/Posts", true)]
    [InlineData("/Groups/123", true)]
    [InlineData("//evil.com", false)]
    [InlineData("/\\evil.com", false)]
    [InlineData("https://evil.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LocalReturnUrl_IsValid_Prevents_Open_Redirects(string? url, bool expected)
    {
        Assert.Equal(expected, LocalReturnUrl.IsValid(url));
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

    private sealed class StubCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class StubGroupAuthorizationService(bool isActiveMember) : IGroupAuthorizationService
    {
        public Task<GroupRole?> GetActiveRoleAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult<GroupRole?>(isActiveMember ? GroupRole.Member : null);

        public Task<bool> IsActiveMemberAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult(isActiveMember);

        public Task<bool> CanModerateGroupAsync(Guid userId, Guid groupId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> CanViewPostAsync(Guid userId, Guid postId, CancellationToken ct = default)
            => Task.FromResult(isActiveMember);

        public Task<bool> CanDeletePostAsync(Guid userId, Guid postId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> CanDeleteCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> CanReactToCommentAsync(Guid userId, Guid commentId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> CanDownloadAttachmentAsync(Guid userId, Guid attachmentId, CancellationToken ct = default)
            => Task.FromResult(false);
    }
}
