using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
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
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        await using var seedDb = new ResourceLabDbContext(options);
        await seedDb.Database.MigrateAsync();

        var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(seedDb, TimeProvider.System);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
        var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", "LAB00001", ResourceObjectType.Images, hash, 1024, "image-webp", "1", "post-2d", "LAB00001", "secret-board.webp"));

        var thumbKey = $"poc_lab/mxh/LAB00001/images/{reserve.ResourceId:N}/thumbnail.webp";
        var feedKey = $"poc_lab/mxh/LAB00001/images/{reserve.ResourceId:N}/feed.webp";
        var fullKey = $"poc_lab/mxh/LAB00001/images/{reserve.ResourceId:N}/full.webp";
        var outHash = Convert.ToHexStringLower(SHA256.HashData("webp-bytes"u8.ToArray()));

        await registryObjectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [
            new ExpectedResourceObject(thumbKey, "thumbnail", "image/webp", true),
            new ExpectedResourceObject(feedKey, "feed", "image/webp", true),
            new ExpectedResourceObject(fullKey, "full", "image/webp", true)
        ]);
        foreach (var k in new[] { thumbKey, feedKey, fullKey })
        {
            await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, k, 10, outHash);
            await registryObjectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, k);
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
                services.AddDbContext<ResourceLabDbContext>(o => o.UseSqlServer(
                    conn,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema)));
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

            // 2D/2F/2G-D: Legacy Fixed (ImageRoles == null, Width == null) falls back to direct feed src without fake descriptors
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");
            var uiResp = await client.GetAsync("/ResourceLab");
            Assert.Equal(HttpStatusCode.OK, uiResp.StatusCode);
            var html = await uiResp.Content.ReadAsStringAsync();
            Assert.Contains($"/resourcelab/attachments/{attachmentId}/variants/feed", html);
            Assert.DoesNotContain("2560w", html);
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

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DeliveryEndpoints_RoleCoverageAndIntrinsicSrcset_ServeAdaptiveAndFixedSafely_2G_D()
    {
        var conn = GetSqlConnectionString();
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(conn, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        await using var seedDb = new ResourceLabDbContext(options);
        await seedDb.Database.MigrateAsync();

        var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(seedDb, TimeProvider.System);
        var outHash = Convert.ToHexStringLower(SHA256.HashData("webp-bytes"u8.ToArray()));
        var createdResources = new List<Guid>();
        var createdAttachments = new List<Guid>();

        try
        {
            // 1. New Fixed with intrinsic Width/Height + ImageRoles (320, 960, 2560) -> Feed srcset has 320w & 960w, NO 2560w
            var h1 = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
            var r1 = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                "mxh", "LAB00001", ResourceObjectType.Images, h1, 5000,
                ImageProcessingOptions.FixedProfileId, "1", "post-2g-1", "LAB00001", "fixed-intrinsic.jpg"));
            createdResources.Add(r1.ResourceId);
            await registryObjectRegistry.RecordExpectedObjectsAsync(r1.ResourceId, [
                new ExpectedResourceObject($"poc_lab/mxh/LAB00001/images/{r1.ResourceId:N}/thumbnail.webp", "thumbnail", "image/webp", true, ImageRoleFlags.Thumbnail, 320, 200),
                new ExpectedResourceObject($"poc_lab/mxh/LAB00001/images/{r1.ResourceId:N}/feed.webp", "feed", "image/webp", true, ImageRoleFlags.Feed, 960, 600),
                new ExpectedResourceObject($"poc_lab/mxh/LAB00001/images/{r1.ResourceId:N}/full.webp", "full", "image/webp", true, ImageRoleFlags.Full, 2560, 1600)
            ]);
            foreach (var role in new[] { "thumbnail", "feed", "full" })
            {
                var k = $"poc_lab/mxh/LAB00001/images/{r1.ResourceId:N}/{role}.webp";
                await registryObjectRegistry.MarkObjectStoredAsync(r1.ResourceId, k, 100, outHash);
                await registryObjectRegistry.MarkObjectVerifiedAsync(r1.ResourceId, k);
            }
            var attFixed = await registry.MarkReadyAsync(r1.ResourceId, "post-2g-1", "LAB00001", "fixed-intrinsic.jpg", 3);
            createdAttachments.Add(attFixed);

            // 2. Adaptive 2-object (thumbnail 320x240 + shared feed|full 800x600)
            var h2 = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
            var r2 = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                "mxh", "LAB00001", ResourceObjectType.Images, h2, 2000,
                ImageProcessingOptions.AdaptiveProfileId, "1", "post-2g-2", "LAB00001", "adaptive-shared.png"));
            createdResources.Add(r2.ResourceId);
            var k2Thumb = $"poc_lab/mxh/LAB00001/images/{r2.ResourceId:N}/thumbnail.webp";
            var k2Full = $"poc_lab/mxh/LAB00001/images/{r2.ResourceId:N}/full.webp";
            await registryObjectRegistry.RecordExpectedObjectsAsync(r2.ResourceId, [
                new ExpectedResourceObject(k2Thumb, "thumbnail", "image/webp", true, ImageRoleFlags.Thumbnail, 320, 240),
                new ExpectedResourceObject(k2Full, "full", "image/webp", true, ImageRoleFlags.Feed | ImageRoleFlags.Full, 800, 600)
            ]);
            foreach (var k in new[] { k2Thumb, k2Full })
            {
                await registryObjectRegistry.MarkObjectStoredAsync(r2.ResourceId, k, 100, outHash);
                await registryObjectRegistry.MarkObjectVerifiedAsync(r2.ResourceId, k);
            }
            var attAdapt2 = await registry.MarkReadyAsync(r2.ResourceId, "post-2g-2", "LAB00001", "adaptive-shared.png", 2);
            createdAttachments.Add(attAdapt2);

            // 3. Adaptive 1-object (shared thumbnail|feed|full 72x72 PNG)
            var h3 = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
            var r3 = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
                "mxh", "LAB00001", ResourceObjectType.Images, h3, 989,
                ImageProcessingOptions.AdaptiveProfileId, "1", "post-2g-3", "LAB00001", "adaptive-tiny.png"));
            createdResources.Add(r3.ResourceId);
            var k3Single = $"poc_lab/mxh/LAB00001/images/{r3.ResourceId:N}/full.png";
            await registryObjectRegistry.RecordExpectedObjectsAsync(r3.ResourceId, [
                new ExpectedResourceObject(k3Single, "full", "image/png", true, ImageRoleFlagsExtensions.All, 72, 72)
            ]);
            await registryObjectRegistry.MarkObjectStoredAsync(r3.ResourceId, k3Single, 989, outHash);
            await registryObjectRegistry.MarkObjectVerifiedAsync(r3.ResourceId, k3Single);
            var attAdapt1 = await registry.MarkReadyAsync(r3.ResourceId, "post-2g-3", "LAB00001", "adaptive-tiny.png", 1);
            createdAttachments.Add(attAdapt1);

            var requestedKeys = new List<string>();
            var mockStorage = Substitute.For<IObjectStorageAdapter>();
            mockStorage.OpenReadAsync(Arg.Any<string>(), null, Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var key = call.ArgAt<string>(0);
                    lock (requestedKeys) { requestedKeys.Add(key); }
                    return Task.FromResult<ObjectReadResult?>(
                        new ObjectReadResult(new MemoryStream("webp-bytes"u8.ToArray()), 10, "image/webp", "\"etag-2g\"", 200));
                });

            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = conn,
                    ["ConnectionStrings:ResourceLabConnection"] = conn
                }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<DbContextOptions<ResourceLabDbContext>>();
                    services.AddDbContext<ResourceLabDbContext>(o => o.UseSqlServer(
                    conn,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema)));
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

            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");

            // Shared feed|full resolves to k2Full for both /feed and /full
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/resourcelab/attachments/{attAdapt2}/variants/feed")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/resourcelab/attachments/{attAdapt2}/variants/full")).StatusCode);
            Assert.Equal(2, requestedKeys.Count(k => k == k2Full));

            // Shared single object resolves /thumbnail, /feed, /full
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/resourcelab/attachments/{attAdapt1}/variants/thumbnail")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/resourcelab/attachments/{attAdapt1}/variants/feed")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/resourcelab/attachments/{attAdapt1}/variants/full")).StatusCode);
            Assert.Equal(3, requestedKeys.Count(k => k == k3Single));

            // UI HTML: Fixed has 320w & 960w, Adaptive-2 has 320w & 800w, Adaptive-1 has direct feed without duplicate srcset, zero 2560w
            var uiHtml = await (await client.GetAsync("/ResourceLab")).Content.ReadAsStringAsync();
            Assert.Contains($"/resourcelab/attachments/{attFixed}/variants/thumbnail 320w, /resourcelab/attachments/{attFixed}/variants/feed 960w", uiHtml);
            Assert.Contains($"/resourcelab/attachments/{attAdapt2}/variants/thumbnail 320w, /resourcelab/attachments/{attAdapt2}/variants/feed 800w", uiHtml);
            Assert.DoesNotContain("2560w", uiHtml);

            // Outsider still gets 403 on shared Adaptive object
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "outsider@demo.local");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/resourcelab/attachments/{attAdapt1}/variants/feed")).StatusCode);
        }
        finally
        {
            if (createdAttachments.Count > 0)
                await seedDb.Attachments.Where(a => createdAttachments.Contains(a.Id)).ExecuteDeleteAsync();
            if (createdResources.Count > 0)
            {
                await seedDb.ResourceObjects.Where(o => createdResources.Contains(o.ResourceId)).ExecuteDeleteAsync();
                await seedDb.Resources.Where(r => createdResources.Contains(r.Id)).ExecuteDeleteAsync();
            }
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
