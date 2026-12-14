using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Features.Attachments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CrmCommunity.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class SqlServerIntegrationTests(CommunityWebAppFactory factory)
    : IClassFixture<CommunityWebAppFactory>
{
    private static readonly byte[] ValidPngBytes =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];

    [Fact]
    public async Task HealthEndpoint_Returns_Healthy_With_Real_SqlServer_And_Storage()
    {
        using var client = factory.CreateNoRedirectClient();

        var response = await client.GetAsync("/health");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", body);
    }

    [Fact]
    public async Task Thc01_RemovedMember_Gets_Immediate_403_Everywhere_While_Historical_Post_Remains()
    {
        using var ownerClient = factory.CreateNoRedirectClient();
        using var memberClient = factory.CreateNoRedirectClient();
        await IntegrationHttpHelper.SignInAsync(ownerClient, "owner@demo.local");
        await IntegrationHttpHelper.SignInAsync(memberClient, "member@demo.local");

        // 1. Owner creates an isolated group for this test
        var groupId = await CreateGroupAsync(ownerClient, $"THC01-{Guid.NewGuid():N}");

        Guid memberId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            memberId = await db.Users
                .Where(u => u.Email == "member@demo.local")
                .Select(u => u.Id)
                .SingleAsync();
        }

        // 2. Owner adds Member to the group
        var membersToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(ownerClient, $"/Groups/{groupId}/Members");
        using (var addForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = membersToken,
            ["targetUserId"] = memberId.ToString(),
            ["role"] = nameof(GroupRole.Member)
        }))
        {
            var addResp = await ownerClient.PostAsync($"/Groups/{groupId}/Members/Add", addForm);
            Assert.Equal(HttpStatusCode.Redirect, addResp.StatusCode);
        }

        // 3. Member creates a historical post
        const string historicalText = "Bài viết lịch sử của Member trước khi bị gỡ";
        await CreatePostAsync(memberClient, groupId, historicalText);

        // 4. Owner creates a post with a private PNG attachment
        const string ownerPostText = "Tài liệu nội bộ nhạy cảm";
        await CreatePostWithFileAsync(ownerClient, groupId, ownerPostText, "secret.png", ValidPngBytes);

        Guid ownerPostId;
        Guid attachmentId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            ownerPostId = await db.Posts
                .Where(p => p.GroupId == groupId && p.Content == ownerPostText)
                .Select(p => p.Id)
                .SingleAsync();

            attachmentId = await db.Attachments
                .Where(a => a.PostId == ownerPostId)
                .Select(a => a.Id)
                .SingleAsync();
        }

        // 5. While active, Member can view group, post detail, and inline image with private/no-store headers
        Assert.Equal(HttpStatusCode.OK, (await memberClient.GetAsync($"/Groups/{groupId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await memberClient.GetAsync($"/Posts/{ownerPostId}")).StatusCode);

        var fileResp = await memberClient.GetAsync($"/Attachments/{attachmentId}?inline=true");
        Assert.Equal(HttpStatusCode.OK, fileResp.StatusCode);
        Assert.Equal("nosniff", string.Join(",", fileResp.Headers.GetValues("X-Content-Type-Options")));
        Assert.NotNull(fileResp.Headers.CacheControl);
        Assert.True(fileResp.Headers.CacheControl!.Private);
        Assert.True(fileResp.Headers.CacheControl!.NoStore);
        Assert.Equal(ValidPngBytes, await fileResp.Content.ReadAsByteArrayAsync());

        // Capture a valid antiforgery token for Member before removal to test direct POST revocation
        var memberPostToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(memberClient, $"/Posts/{ownerPostId}");

        // 6. Owner removes Member from the group
        var removeToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(ownerClient, $"/Groups/{groupId}/Members");
        using (var removeForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = removeToken
        }))
        {
            var removeResp = await ownerClient.PostAsync($"/Groups/{groupId}/Members/{memberId}/Remove", removeForm);
            Assert.Equal(HttpStatusCode.Redirect, removeResp.StatusCode);
        }

        // 7. THC-01: Using the SAME existing cookie, Member gets immediate 403 across all group/post/file/interaction endpoints
        await IntegrationHttpHelper.AssertForbiddenAsync(memberClient, await memberClient.GetAsync($"/Groups/{groupId}"));
        await IntegrationHttpHelper.AssertForbiddenAsync(memberClient, await memberClient.GetAsync($"/Posts/{ownerPostId}"));
        await IntegrationHttpHelper.AssertForbiddenAsync(memberClient, await memberClient.GetAsync($"/Attachments/{attachmentId}"));

        using (var likeForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = memberPostToken
        }))
        {
            await IntegrationHttpHelper.AssertForbiddenAsync(
                memberClient,
                await memberClient.PostAsync($"/Posts/{ownerPostId}/Like", likeForm));
        }

        using (var commentForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = memberPostToken,
            ["Content"] = "Thử bình luận sau khi bị gỡ"
        }))
        {
            await IntegrationHttpHelper.AssertForbiddenAsync(
                memberClient,
                await memberClient.PostAsync($"/Posts/{ownerPostId}/Comments", commentForm));
        }

        // 8. Member's historical post remains visible to Owner inside the group
        var ownerGroupHtml = await (await ownerClient.GetAsync($"/Groups/{groupId}")).Content.ReadAsStringAsync();
        Assert.Contains(historicalText, WebUtility.HtmlDecode(ownerGroupHtml));
    }

    [Fact]
    public async Task Thc01_Outsider_Is_Isolated_And_DevSwitch_Returns_404_In_Production()
    {
        Guid salesGroupId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            salesGroupId = await db.Groups
                .Where(g => g.Name == "Sales Playbook")
                .Select(g => g.Id)
                .SingleAsync();
        }

        using var outsiderClient = factory.CreateNoRedirectClient();
        await IntegrationHttpHelper.SignInAsync(outsiderClient, "outsider@demo.local");

        var homeResp = await outsiderClient.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, homeResp.StatusCode);
        var homeHtml = await homeResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Sales Playbook", homeHtml);

        await IntegrationHttpHelper.AssertForbiddenAsync(
            outsiderClient,
            await outsiderClient.GetAsync($"/Groups/{salesGroupId}"));

        // Verify DevSwitch is disabled (404) outside Development
        await using var prodFactory = new CommunityWebAppFactory(Environments.Production);
        await prodFactory.InitializeAsync();
        using var prodClient = prodFactory.CreateNoRedirectClient();

        var loginToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(prodClient, "/Auth/Login");
        using var switchForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = loginToken,
            ["persona"] = "owner"
        });

        var switchResp = await prodClient.PostAsync("/Auth/DevSwitch", switchForm);
        Assert.Equal(HttpStatusCode.NotFound, switchResp.StatusCode);
    }

    [Fact]
    public async Task Thc02_Upload_Valid_Png_Stores_Privately_And_Rejects_Svg_And_Spoofed_MagicBytes()
    {
        using var ownerClient = factory.CreateNoRedirectClient();
        await IntegrationHttpHelper.SignInAsync(ownerClient, "owner@demo.local");

        var groupId = await CreateGroupAsync(ownerClient, $"THC02-Upload-{Guid.NewGuid():N}");
        var filesBefore = Directory.GetFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Length;

        int dbCountBefore;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbCountBefore = await db.Attachments.CountAsync();
        }

        // 1. Valid PNG upload succeeds and stores outside wwwroot
        var postText = $"Valid PNG {Guid.NewGuid():N}";
        await CreatePostWithFileAsync(ownerClient, groupId, postText, "valid.png", ValidPngBytes);

        var filesAfterValid = Directory.GetFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Length;
        Assert.Equal(filesBefore + 1, filesAfterValid);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var att = await db.Attachments
                .Where(a => a.Post.Content == postText)
                .SingleAsync();

            Assert.Equal(AttachmentStatus.Ready, att.Status);
            Assert.Equal("image/png", att.ContentType);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(ValidPngBytes)), att.Sha256Hash);
            Assert.True(File.Exists(Path.Combine(factory.StorageRoot, att.StorageKey.Replace('/', Path.DirectorySeparatorChar))));
        }

        // 2. Disallowed .svg and spoofed HTML-as-PNG are rejected with 0 files & 0 DB rows added
        var svgBytes = "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"u8.ToArray();
        await PostCreateExpectingValidationViewAsync(ownerClient, groupId, "SVG attempt", "xss.svg", svgBytes);

        var htmlBytes = "<html><script>alert(1)</script></html>"u8.ToArray();
        await PostCreateExpectingValidationViewAsync(ownerClient, groupId, "Spoof attempt", "fake.png", htmlBytes);

        var filesAfterInvalid = Directory.GetFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Length;
        Assert.Equal(filesAfterValid, filesAfterInvalid);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(dbCountBefore + 1, await db.Attachments.CountAsync());
        }
    }

    [Fact]
    public async Task Thc02_CompensatingDelete_Removes_File_When_Real_SqlServer_Throws_Constraint_Error()
    {
        var filesBefore = Directory.GetFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Length;

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<IPostAttachmentService>();

        var ownerId = await db.Users
            .Where(u => u.Email == "owner@demo.local")
            .Select(u => u.Id)
            .SingleAsync();

        await using var stream = new MemoryStream(ValidPngBytes);
        var input = new AttachmentUploadInput("orphan-check.png", ValidPngBytes.Length, stream);

        // Non-existent GroupId triggers real SQL Server FK_Posts_Groups_GroupId violation after file write
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.CreatePostAsync(ownerId, Guid.NewGuid(), "Should fail FK", input));

        var filesAfter = Directory.GetFiles(factory.StorageRoot, "*", SearchOption.AllDirectories).Length;
        Assert.Equal(filesBefore, filesAfter);
    }

    [Fact]
    public async Task SoftDelete_Post_Cascades_To_Comments_And_Attachments_And_Blocks_Direct_Access()
    {
        using var ownerClient = factory.CreateNoRedirectClient();
        await IntegrationHttpHelper.SignInAsync(ownerClient, "owner@demo.local");

        var groupId = await CreateGroupAsync(ownerClient, $"SoftDelete-{Guid.NewGuid():N}");
        var postText = $"Cascade delete post {Guid.NewGuid():N}";
        var txtBytes = "Tài liệu sẽ bị soft delete"u8.ToArray();
        await CreatePostWithFileAsync(ownerClient, groupId, postText, "note.txt", txtBytes);

        Guid postId;
        Guid attachmentId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            postId = await db.Posts
                .Where(p => p.GroupId == groupId && p.Content == postText)
                .Select(p => p.Id)
                .SingleAsync();

            attachmentId = await db.Attachments
                .Where(a => a.PostId == postId)
                .Select(a => a.Id)
                .SingleAsync();
        }

        // Add a comment on the post
        var commentToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(ownerClient, $"/Posts/{postId}");
        using (var commentForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = commentToken,
            ["Content"] = "Bình luận trước khi xóa bài"
        }))
        {
            var commentResp = await ownerClient.PostAsync($"/Posts/{postId}/Comments", commentForm);
            Assert.Equal(HttpStatusCode.Redirect, commentResp.StatusCode);
        }

        // Soft-delete the post
        var deleteToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(ownerClient, $"/Posts/{postId}");
        using (var deleteForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = deleteToken
        }))
        {
            var deleteResp = await ownerClient.PostAsync($"/Posts/Delete/{postId}", deleteForm);
            Assert.Equal(HttpStatusCode.Redirect, deleteResp.StatusCode);
        }

        // Direct attachment & post access are blocked/hidden
        Assert.Equal(HttpStatusCode.NotFound, (await ownerClient.GetAsync($"/Attachments/{attachmentId}")).StatusCode);
        await IntegrationHttpHelper.AssertForbiddenAsync(ownerClient, await ownerClient.GetAsync($"/Posts/{postId}"));

        // Verify DB rows still exist with DeletedAtUtc set
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var post = await db.Posts.IgnoreQueryFilters().SingleAsync(p => p.Id == postId);
            var comment = await db.Comments.IgnoreQueryFilters().SingleAsync(c => c.PostId == postId);
            var attachment = await db.Attachments.IgnoreQueryFilters().SingleAsync(a => a.Id == attachmentId);

            Assert.NotNull(post.DeletedAtUtc);
            Assert.NotNull(comment.DeletedAtUtc);
            Assert.NotNull(attachment.DeletedAtUtc);
            Assert.Equal(AttachmentStatus.Deleted, attachment.Status);
        }
    }

    [Fact]
    public async Task Like_HardDeletes_On_Unlike_And_FilteredUniqueIndex_Works_On_Real_SqlServer()
    {
        using var ownerClient = factory.CreateNoRedirectClient();
        await IntegrationHttpHelper.SignInAsync(ownerClient, "owner@demo.local");

        var groupId = await CreateGroupAsync(ownerClient, $"LikeTest-{Guid.NewGuid():N}");
        var postText = $"Like toggle post {Guid.NewGuid():N}";
        await CreatePostAsync(ownerClient, groupId, postText);

        Guid postId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            postId = await db.Posts
                .Where(p => p.GroupId == groupId && p.Content == postText)
                .Select(p => p.Id)
                .SingleAsync();
        }

        var token = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(ownerClient, $"/Posts/{postId}");

        // Toggle ON via AJAX
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/Posts/{postId}/Like")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token
            })
        })
        {
            req.Headers.Add("X-Requested-With", "XMLHttpRequest");
            var resp = await ownerClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("liked").GetBoolean());
            Assert.Equal(1, json.RootElement.GetProperty("likeCount").GetInt32());
        }

        // Toggle OFF via AJAX -> must hard-delete the PostReaction row
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"/Posts/{postId}/Like")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token
            })
        })
        {
            req.Headers.Add("X-Requested-With", "XMLHttpRequest");
            var resp = await ownerClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(json.RootElement.GetProperty("liked").GetBoolean());
            Assert.Equal(0, json.RootElement.GetProperty("likeCount").GetInt32());
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await db.PostReactions.IgnoreQueryFilters().CountAsync(l => l.PostId == postId));

            // Filtered unique index: multiple NULL ExternalIdentityId rows succeed
            db.Users.AddRange(
                CreateStandaloneUser("null1@demo.local", null),
                CreateStandaloneUser("null2@demo.local", null));
            await db.SaveChangesAsync();

            // Duplicate non-null ExternalIdentityId fails on real SQL Server
            db.Users.Add(CreateStandaloneUser("dup1@demo.local", "CRM-DUP-999"));
            await db.SaveChangesAsync();

            db.Users.Add(CreateStandaloneUser("dup2@demo.local", "CRM-DUP-999"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task MultiReactions_Work_For_Posts_And_Comments_With_HardDelete_And_Auth_Checks()
    {
        using var ownerClient = factory.CreateNoRedirectClient();
        using var outsiderClient = factory.CreateNoRedirectClient();
        await IntegrationHttpHelper.SignInAsync(ownerClient, "owner@demo.local");
        await IntegrationHttpHelper.SignInAsync(outsiderClient, "outsider@demo.local");

        var groupId = await CreateGroupAsync(ownerClient, $"MultiReact-{Guid.NewGuid():N}");
        var postText = $"Multi reaction post {Guid.NewGuid():N}";
        await CreatePostAsync(ownerClient, groupId, postText);

        Guid postId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            postId = await db.Posts
                .Where(p => p.GroupId == groupId && p.Content == postText)
                .Select(p => p.Id)
                .SingleAsync();
        }

        // Create a comment on the post
        var postToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(ownerClient, $"/Posts/{postId}");
        using (var commentForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = postToken,
            ["Content"] = "Bình luận để react"
        }))
        {
            var cResp = await ownerClient.PostAsync($"/Posts/{postId}/Comments", commentForm);
            Assert.Equal(HttpStatusCode.Redirect, cResp.StatusCode);
        }

        Guid commentId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            commentId = await db.Comments
                .Where(c => c.PostId == postId)
                .Select(c => c.Id)
                .SingleAsync();
        }

        // 1. Post reaction: Like -> Love -> Love (hard delete)
        var likeResp = await SendReactionAjaxAsync(ownerClient, $"/Posts/{postId}/Like", postToken, "Like");
        Assert.Equal("Like", likeResp.MyReaction);
        Assert.Equal(1, likeResp.TotalCount);

        var loveResp = await SendReactionAjaxAsync(ownerClient, $"/Posts/{postId}/Like", postToken, "Love");
        Assert.Equal("Love", loveResp.MyReaction);
        Assert.Equal(1, loveResp.TotalCount);

        var unreactPostResp = await SendReactionAjaxAsync(ownerClient, $"/Posts/{postId}/Like", postToken, "Love");
        Assert.Null(unreactPostResp.MyReaction);
        Assert.Equal(0, unreactPostResp.TotalCount);

        // 2. Comment reaction: Like -> Haha -> Haha (hard delete)
        var cLikeResp = await SendReactionAjaxAsync(ownerClient, $"/Comments/{commentId}/Reaction", postToken, "Like");
        Assert.Equal("Like", cLikeResp.MyReaction);
        Assert.Equal(1, cLikeResp.TotalCount);

        var cHahaResp = await SendReactionAjaxAsync(ownerClient, $"/Comments/{commentId}/Reaction", postToken, "Haha");
        Assert.Equal("Haha", cHahaResp.MyReaction);
        Assert.Equal(1, cHahaResp.TotalCount);

        var cUnreactResp = await SendReactionAjaxAsync(ownerClient, $"/Comments/{commentId}/Reaction", postToken, "Haha");
        Assert.Null(cUnreactResp.MyReaction);
        Assert.Equal(0, cUnreactResp.TotalCount);

        // 3. Invalid reaction type -> 400 BadRequest
        using (var badForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = postToken,
            ["reactionType"] = "NotAllowed"
        }))
        {
            var badResp = await ownerClient.PostAsync($"/Comments/{commentId}/Reaction", badForm);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // 4. Outsider cannot react to comment -> 403 Forbidden
        var outsiderToken = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(outsiderClient, "/");
        using (var outsiderForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = outsiderToken,
            ["reactionType"] = "Like"
        }))
        {
            await IntegrationHttpHelper.AssertForbiddenAsync(
                outsiderClient,
                await outsiderClient.PostAsync($"/Comments/{commentId}/Reaction", outsiderForm));
        }

        // 5. Soft-deleted comment cannot be reacted to -> 403 Forbidden
        using (var delForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = postToken
        }))
        {
            var delResp = await ownerClient.PostAsync($"/Comments/{commentId}/Delete", delForm);
            Assert.Equal(HttpStatusCode.Redirect, delResp.StatusCode);
        }

        using (var deadForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = postToken,
            ["reactionType"] = "Like"
        }))
        {
            await IntegrationHttpHelper.AssertForbiddenAsync(
                ownerClient,
                await ownerClient.PostAsync($"/Comments/{commentId}/Reaction", deadForm));
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await db.PostReactions.IgnoreQueryFilters().CountAsync(l => l.PostId == postId));
            Assert.Equal(0, await db.CommentReactions.IgnoreQueryFilters().CountAsync(r => r.CommentId == commentId));
        }
    }

    private static async Task<(string? MyReaction, int TotalCount)> SendReactionAjaxAsync(
        HttpClient client,
        string url,
        string token,
        string reactionType)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["reactionType"] = reactionType
            })
        };
        req.Headers.Add("X-Requested-With", "XMLHttpRequest");
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var myReaction = json.RootElement.TryGetProperty("myReaction", out var mr) && mr.ValueKind == JsonValueKind.String
            ? mr.GetString()
            : null;
        var total = json.RootElement.GetProperty("likeCount").GetInt32();
        return (myReaction, total);
    }

    private static CommunityUser CreateStandaloneUser(string email, string? externalIdentityId) => new()
    {
        Id = Guid.NewGuid(),
        UserName = email,
        NormalizedUserName = email.ToUpperInvariant(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        DisplayName = email,
        ExternalIdentityId = externalIdentityId,
        IsActive = true,
        CreatedAtUtc = DateTimeOffset.UtcNow
    };

    private static async Task<Guid> CreateGroupAsync(HttpClient client, string name)
    {
        var token = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(client, "/Groups/Create");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Name"] = name,
            ["Description"] = "Integration test group"
        });

        var resp = await client.PostAsync("/Groups/Create", form);
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        var location = resp.Headers.Location?.ToString() ?? string.Empty;
        var idPart = location.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
        return Guid.Parse(idPart);
    }

    private static async Task CreatePostAsync(HttpClient client, Guid groupId, string content)
    {
        var token = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(client, $"/Groups/{groupId}");
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["CreateForm.GroupId"] = groupId.ToString(),
            ["CreateForm.Content"] = content,
            ["CreateForm.ReturnUrl"] = $"/Groups/{groupId}"
        });

        var resp = await client.PostAsync("/Posts/Create", form);
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
    }

    private static async Task CreatePostWithFileAsync(
        HttpClient client,
        Guid groupId,
        string content,
        string fileName,
        byte[] fileBytes)
    {
        var token = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(client, $"/Groups/{groupId}");
        using var multipart = new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new StringContent(groupId.ToString()), "CreateForm.GroupId" },
            { new StringContent(content), "CreateForm.Content" },
            { new StringContent($"/Groups/{groupId}"), "CreateForm.ReturnUrl" }
        };

        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(fileContent, "CreateForm.Attachment", fileName);

        var resp = await client.PostAsync("/Posts/Create", multipart);
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
    }

    private static async Task PostCreateExpectingValidationViewAsync(
        HttpClient client,
        Guid groupId,
        string content,
        string fileName,
        byte[] fileBytes)
    {
        var token = await IntegrationHttpHelper.GetAntiforgeryTokenAsync(client, "/Posts");
        using var multipart = new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new StringContent(groupId.ToString()), "CreateForm.GroupId" },
            { new StringContent(content), "CreateForm.Content" },
            { new StringContent("/Posts"), "CreateForm.ReturnUrl" }
        };

        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(fileContent, "CreateForm.Attachment", fileName);

        var resp = await client.PostAsync("/Posts/Create", multipart);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }
}
