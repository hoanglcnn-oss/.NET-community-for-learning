using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Registry;
using CrmCommunity.Web.Services.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CrmCommunity.Tests;

public sealed class ImageDeliveryAndUiTests
{
    private static string GetSqlConnectionString() =>
        Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
        ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";

    [Fact]
    public void PoCResourceAccessPolicy_EnforcesExpectedUnitAccess()
    {
        var policy = new PoCResourceAccessPolicy();

        var member = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "member@demo.local")], "Test"));
        var outsider = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "outsider@demo.local")], "Test"));
        var anon = new ClaimsPrincipal(new ClaimsIdentity());

        Assert.True(policy.CanAccessUnit(member, "LAB00001"));
        Assert.True(policy.CanAccessUnit(member, "LAB00002"));

        Assert.False(policy.CanAccessUnit(outsider, "LAB00001"));
        Assert.True(policy.CanAccessUnit(outsider, "LAB00002"));

        Assert.False(policy.CanAccessUnit(anon, "LAB00001"));
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DeliveryEndpoints_EnforceAuthorization_ResponsiveUi_CacheAndPresigned_2D_I1_I2_I3()
    {
        var conn = GetSqlConnectionString();
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>().UseSqlServer(conn).Options;
        await using var seedDb = new ResourceLabDbContext(options);
        await seedDb.Database.MigrateAsync();

        var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
        var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", "LAB00001", ResourceObjectType.Images, hash, 1024, "image-webp-v1", "1", "post-2d", "LAB00001", "secret-board.webp"));

        var thumbKey = $"poc_lab/mxh/LAB00001/images/{reserve.ResourceId:N}/thumbnail.webp";
        var feedKey = $"poc_lab/mxh/LAB00001/images/{reserve.ResourceId:N}/feed.webp";
        var fullKey = $"poc_lab/mxh/LAB00001/images/{reserve.ResourceId:N}/full.webp";
        var outHash = Convert.ToHexStringLower(SHA256.HashData("webp-bytes"u8.ToArray()));

        await registry.RecordExpectedObjectsAsync(reserve.ResourceId, [
            new ExpectedResourceObject(thumbKey, "thumbnail", "image/webp", true),
            new ExpectedResourceObject(feedKey, "feed", "image/webp", true),
            new ExpectedResourceObject(fullKey, "full", "image/webp", true)
        ]);
        foreach (var k in new[] { thumbKey, feedKey, fullKey })
        {
            await registry.MarkObjectStoredAsync(reserve.ResourceId, k, 10, outHash);
            await registry.MarkObjectVerifiedAsync(reserve.ResourceId, k);
        }

        var attachmentId = await registry.MarkReadyAsync(
            reserve.ResourceId, "post-2d", "LAB00001", "secret-board.webp", expectedRequiredCount: 3);

        var mockStorage = Substitute.For<IObjectStorageAdapter>();
        mockStorage.OpenReadAsync(Arg.Any<string>(), null, Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult<ObjectReadResult?>(
                new ObjectReadResult(new MemoryStream("webp-bytes"u8.ToArray()), 10, "image/webp", "\"etag-2d\"", 200)));
        mockStorage.GetPresignedReadUrl(Arg.Any<string>(), Arg.Any<TimeSpan?>())
            .Returns("https://vnpt-s3.gdata.com.vn/dofa/poc_lab/mock-presigned.webp");

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = conn,
                    ["ConnectionStrings:ResourceLabConnection"] = conn
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<ResourceLabDbContext>>();
                services.AddDbContext<ResourceLabDbContext>(o => o.UseSqlServer(conn));
                services.RemoveAll<IObjectStorageAdapter>();
                services.AddSingleton(mockStorage);
                services.AddAuthentication(opts =>
                    {
                        opts.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        opts.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        });

        try
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            // 2D-I1: member@demo.local gets 200 on meta & variant
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");
            var memberMeta = await client.GetAsync($"/resourcelab/attachments/{attachmentId}/meta");
            var memberMetaBody = await memberMeta.Content.ReadAsStringAsync();
            Assert.True(memberMeta.StatusCode == HttpStatusCode.OK, $"Expected 200, got {(int)memberMeta.StatusCode}: {memberMetaBody}");
            Assert.Contains("secret-board.webp", memberMetaBody);

            // 2D-I3: Backend proxy Cache-Control & ETag + Presigned mode
            var memberVariant = await client.GetAsync($"/resourcelab/attachments/{attachmentId}/variants/feed");
            Assert.Equal(HttpStatusCode.OK, memberVariant.StatusCode);
            Assert.True(memberVariant.Headers.CacheControl?.Private);
            Assert.Equal(TimeSpan.FromSeconds(300), memberVariant.Headers.CacheControl?.MaxAge);
            Assert.Equal("\"etag-2d\"", memberVariant.Headers.ETag?.ToString());

            var presignedResp = await client.GetAsync($"/resourcelab/attachments/{attachmentId}/variants/feed?mode=presigned");
            Assert.Equal(HttpStatusCode.OK, presignedResp.StatusCode);
            var presignedJson = await presignedResp.Content.ReadAsStringAsync();
            Assert.Contains("mock-presigned.webp", presignedJson);

            // 2D-I1: outsider@demo.local gets 403 and no metadata leak
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "outsider@demo.local");
            var outsiderMeta = await client.GetAsync($"/resourcelab/attachments/{attachmentId}/meta");
            Assert.Equal(HttpStatusCode.Forbidden, outsiderMeta.StatusCode);
            var outsiderMetaBody = await outsiderMeta.Content.ReadAsStringAsync();
            Assert.DoesNotContain("secret-board.webp", outsiderMetaBody);
            Assert.DoesNotContain(reserve.ResourceId.ToString(), outsiderMetaBody);

            var outsiderVariant = await client.GetAsync($"/resourcelab/attachments/{attachmentId}/variants/feed");
            Assert.Equal(HttpStatusCode.Forbidden, outsiderVariant.StatusCode);

            // 2F-C2: Feed View renders feed variant directly with loading="lazy" (no Full-only srcset), and Full View keeps explicit link
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");
            var uiResp = await client.GetAsync("/ResourceLab");
            Assert.Equal(HttpStatusCode.OK, uiResp.StatusCode);
            var html = await uiResp.Content.ReadAsStringAsync();
            Assert.Contains($"/resourcelab/attachments/{attachmentId}/variants/feed", html);
            Assert.DoesNotContain("2560w", html);
            Assert.DoesNotContain("srcset=", html);
            Assert.Contains("loading=\"lazy\"", html);
            Assert.Contains($"/resourcelab/attachments/{attachmentId}/variants/full", html);
        }
        finally
        {
            await seedDb.Attachments.Where(a => a.Id == attachmentId).ExecuteDeleteAsync();
            await seedDb.ResourceObjects.Where(o => o.ResourceId == reserve.ResourceId).ExecuteDeleteAsync();
            await seedDb.Resources.Where(r => r.Id == reserve.ResourceId).ExecuteDeleteAsync();
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestBearer";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var header) ||
                !AuthenticationHeaderValue.TryParse(header, out var parsed) ||
                string.IsNullOrWhiteSpace(parsed.Parameter))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, parsed.Parameter)], SchemeName);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
