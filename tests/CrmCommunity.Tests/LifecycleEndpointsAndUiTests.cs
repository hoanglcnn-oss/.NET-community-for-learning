using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CrmCommunity.Tests;

[Collection("LifecycleSqlTests")]
public sealed partial class LifecycleEndpointsAndUiTests
{
    private const string DedicatedLifecycleDatabase = "ResourceLabDb_LifecycleTests";

    private static string GetConnectionString()
    {
        var explicitConn = Environment.GetEnvironmentVariable("RESOURCELAB_LIFECYCLE_SQL_CONNECTION");
        if (!string.IsNullOrWhiteSpace(explicitConn))
        {
            var explicitBuilder = new SqlConnectionStringBuilder(explicitConn);
            ResourceLifecycleSqlServerTests.ValidateDedicatedDatabaseName(explicitBuilder.InitialCatalog);
            return explicitBuilder.ConnectionString;
        }

        var baseConn = Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
            ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";
        var builder = new SqlConnectionStringBuilder(baseConn)
        {
            InitialCatalog = DedicatedLifecycleDatabase
        };

        ResourceLifecycleSqlServerTests.ValidateDedicatedDatabaseName(builder.InitialCatalog);
        return builder.ConnectionString;
    }

    private static ResourceLabDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(
                GetConnectionString(),
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    private static async Task CleanupResourcesAsync(params Guid[] resourceIds)
    {
        if (resourceIds.Length == 0)
        {
            return;
        }

        await using var db = CreateContext();
        await db.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
        await db.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
        await db.ResourceJobs.Where(j => j.ResourceId.HasValue && resourceIds.Contains(j.ResourceId.Value)).ExecuteDeleteAsync();
        await db.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
    }

    private static string NewSha256Hex() =>
        Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));

    private static async Task<(Guid ResourceId, Guid AttachmentId)> SeedReadyImageAsync(
        ResourceLabDbContext db,
        string unit,
        string fileName)
    {
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var res = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", unit, ResourceObjectType.Images, NewSha256Hex(), 2048, "image-adaptive", "1", $"ctx-{unit}", unit, fileName));
        var key = $"poc_lab/mxh/{unit}/images/{res.ResourceId:N}/full.webp";
        await registryObjectRegistry.RecordExpectedObjectsAsync(res.ResourceId,
            [new ExpectedResourceObject(key, "full", "image/webp", true, ImageRoleFlagsExtensions.All, 800, 600)]);
        await registryObjectRegistry.MarkObjectStoredAsync(res.ResourceId, key, 1024, NewSha256Hex());
        await registryObjectRegistry.MarkObjectVerifiedAsync(res.ResourceId, key);
        var attId = await registry.MarkReadyAsync(res.ResourceId, $"ctx-{unit}", unit, fileName, expectedRequiredCount: 1);
        return (res.ResourceId, attId);
    }

    private static WebApplicationFactory<Program> CreateFactory(IObjectStorageAdapter mockStorage)
    {
        var conn = GetConnectionString();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = conn,
                    ["ConnectionStrings:ResourceLabConnection"] = conn,
                    ["Lifecycle:PhysicalDeleteEnabled"] = "false",
                    ["Lifecycle:OrphanReverifyDelay"] = "00:00:00",
                    ["ObjectStorage:DeleteEnabled"] = "false",
                    ["VideoProcessing:WorkerEnabled"] = "false"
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
                        opts.DefaultAuthenticateScheme = TestHeaderAuthHandler.SchemeName;
                        opts.DefaultChallengeScheme = TestHeaderAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, _ => { });
            });
        });
    }

    private static async Task<(string Html, string Token)> FetchPageAndAntiForgeryTokenAsync(HttpClient client)
    {
        var pageResp = await client.GetAsync("/ResourceLab");
        pageResp.EnsureSuccessStatusCode();
        var html = await pageResp.Content.ReadAsStringAsync();

        var match = AntiForgeryInputRegex().Match(html);
        Assert.True(match.Success, "Expected __RequestVerificationToken hidden input in /ResourceLab HTML.");
        return (html, match.Groups[1].Value);
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client,
        string url,
        string? antiForgeryToken,
        params (string Key, string Value)[] fields)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)))
        };

        if (!string.IsNullOrEmpty(antiForgeryToken))
        {
            req.Headers.Add("RequestVerificationToken", antiForgeryToken);
        }

        return await client.SendAsync(req);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task LifecycleEndpoints_EnforceAntiforgery_Authorization_AndNoCrossUnitLeakage_5D_I1()
    {
        await using var seedDb = CreateContext();
        await seedDb.Database.MigrateAsync();

        var (resLab1, attLab1) = await SeedReadyImageAsync(seedDb, "LAB00001", "lab1-secret-5d.jpg");
        var (resLab2, attLab2) = await SeedReadyImageAsync(seedDb, "LAB00002", "lab2-shared-5d.jpg");

        var mockStorage = Substitute.For<IObjectStorageAdapter>();

        try
        {
            await using var factory = CreateFactory(mockStorage);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            // 1. Missing antiforgery token on POST -> 400 BadRequest.
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestHeaderAuthHandler.SchemeName, "owner@demo.local");
            var missingTokenResp = await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attLab1}/soft-delete", antiForgeryToken: null);
            Assert.Equal(HttpStatusCode.BadRequest, missingTokenResp.StatusCode);

            // 2. outsider@demo.local (LAB00002 only): overview must NOT leak LAB00001 or global Resources.
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestHeaderAuthHandler.SchemeName, "outsider@demo.local");
            var (_, outsiderToken) = await FetchPageAndAntiForgeryTokenAsync(client);

            var overviewResp = await client.GetAsync("/resourcelab/lifecycle/overview");
            Assert.Equal(HttpStatusCode.OK, overviewResp.StatusCode);
            var overviewJson = await overviewResp.Content.ReadAsStringAsync();

            Assert.Contains(attLab2.ToString(), overviewJson);
            Assert.DoesNotContain(attLab1.ToString(), overviewJson);
            Assert.DoesNotContain("lab1-secret-5d.jpg", overviewJson);

            using (var doc = JsonDocument.Parse(overviewJson))
            {
                Assert.False(doc.RootElement.GetProperty("isLifecycleAdmin").GetBoolean());
                Assert.Equal(0, doc.RootElement.GetProperty("resources").GetArrayLength());
            }

            // outsider cannot mutate LAB00001 attachment -> 403 Forbidden.
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attLab1}/soft-delete", outsiderToken)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attLab1}/restore", outsiderToken)).StatusCode);

            // 3. member@demo.local (allowed LAB00001 & LAB00002, but NOT LifecycleAdmin) -> 403 on all admin endpoints.
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestHeaderAuthHandler.SchemeName, "member@demo.local");
            var (_, memberToken) = await FetchPageAndAntiForgeryTokenAsync(client);

            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attLab1}/release", memberToken, ("confirmEarlyRelease", "true"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/resources/{resLab1}/hold", memberToken, ("isOnHold", "true"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/resources/{resLab1}/verify-availability", memberToken)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, "/resourcelab/lifecycle/gc/dry-run", memberToken)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, "/resourcelab/lifecycle/gc/execute", memberToken, ("confirmPhysicalDelete", "true"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, "/resourcelab/lifecycle/gc/retry-deleting", memberToken, ("confirmPhysicalDelete", "true"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await PostFormAsync(client, "/resourcelab/lifecycle/orphan/dry-run", memberToken)).StatusCode);

            await mockStorage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);
        }
        finally
        {
            await CleanupResourcesAsync(resLab1, resLab2);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task LifecycleEndpoints_OwnerFlow_ServerConfirmationGates_AndUiRendering_5D_I2()
    {
        await using var seedDb = CreateContext();
        await seedDb.Database.MigrateAsync();

        var (resId, attId) = await SeedReadyImageAsync(seedDb, "LAB00001", "owner-5d.jpg");

        var mockStorage = Substitute.For<IObjectStorageAdapter>();
        mockStorage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult<ObjectHeadResult?>(
                new ObjectHeadResult(callInfo.ArgAt<string>(0), 1024, "image/webp", "\"e1\"")));
        mockStorage.ListAllObjectsAsync(Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new StorageObjectListResult([], IsTruncated: false, PagesFetched: 1, "poc_lab/"));

        try
        {
            await using var factory = CreateFactory(mockStorage);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestHeaderAuthHandler.SchemeName, "owner@demo.local");

            var (html, token) = await FetchPageAndAntiForgeryTokenAsync(client);
            Assert.Contains("id=\"lifecycle-tab\"", html);
            Assert.Contains("id=\"lifecycleAttachmentsBody\"", html);
            Assert.Contains("refreshLifecycleOverview", html);
            Assert.Contains("syncAllTabs", html);
            Assert.Contains("id=\"deliveryListContainer\"", html);
            Assert.Contains("id=\"documentsListContainer\"", html);
            Assert.Contains("id=\"media-tab\"", html);
            Assert.Contains("id=\"savedMediaList\"", html);
            Assert.Contains("id=\"mediaFilter\"", html);
            Assert.Contains("id=\"gcDryRunMaxCount\"", html);
            Assert.Contains("id=\"lifecycleSummaryContainer\"", html);
            Assert.Contains("id=\"lifecycleRawJsonDetails\"", html);
            Assert.Contains("System-Wide Batch Scope:", html);
            Assert.Contains("DRY-RUN ONLY — READ-ONLY (NO S3 DELETE)", html);

            // Soft-delete -> Restore -> Soft-delete
            Assert.Equal(HttpStatusCode.OK,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attId}/soft-delete", token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attId}/restore", token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attId}/soft-delete", token)).StatusCode);

            // Hold & Verify Availability (REV-5D-02: missing/invalid isOnHold must return 400 BadRequest)
            Assert.Equal(HttpStatusCode.BadRequest,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/resources/{resId}/hold", token)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/resources/{resId}/hold", token, ("isOnHold", "notabool"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/resources/{resId}/hold", token, ("isOnHold", "true"), ("reason", "5D UI"))).StatusCode);

            // Release Early requires explicit confirmation server-side
            Assert.Equal(HttpStatusCode.BadRequest,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attId}/release", token, ("confirmEarlyRelease", "false"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await PostFormAsync(client, $"/resourcelab/lifecycle/attachments/{attId}/release", token, ("confirmEarlyRelease", "true"))).StatusCode);

            // GC Dry-Run -> 200 OK (read-only), including explicit maxCount override
            var gcDryResp = await PostFormAsync(client, "/resourcelab/lifecycle/gc/dry-run", token, ("maxCount", "5"));
            Assert.Equal(HttpStatusCode.OK, gcDryResp.StatusCode);
            using (var gcDryDoc = JsonDocument.Parse(await gcDryResp.Content.ReadAsStringAsync()))
            {
                Assert.True(gcDryDoc.RootElement.TryGetProperty("eligible", out var eligibleProp) && eligibleProp.ValueKind == JsonValueKind.Array);
                Assert.True(gcDryDoc.RootElement.TryGetProperty("blocked", out var blockedProp) && blockedProp.ValueKind == JsonValueKind.Array);
                Assert.True(gcDryDoc.RootElement.TryGetProperty("totalLogicalReclaimableBytes", out _));
                Assert.False(gcDryDoc.RootElement.GetProperty("physicalReclamationClaimed").GetBoolean());
            }

            // GC Execute without confirmation -> 400 BadRequest; with confirmation while PhysicalDeleteEnabled=false -> 409 Conflict
            Assert.Equal(HttpStatusCode.BadRequest,
                (await PostFormAsync(client, "/resourcelab/lifecycle/gc/execute", token, ("confirmPhysicalDelete", "false"))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,
                (await PostFormAsync(client, "/resourcelab/lifecycle/gc/execute", token, ("confirmPhysicalDelete", "true"))).StatusCode);

            // Retry Deleting with forceRetryMaxed=true requires confirmForceRetryMaxed=true
            Assert.Equal(HttpStatusCode.BadRequest,
                (await PostFormAsync(client, "/resourcelab/lifecycle/gc/retry-deleting", token,
                    ("confirmPhysicalDelete", "true"), ("forceRetryMaxed", "true"), ("confirmForceRetryMaxed", "false"))).StatusCode);

            // Orphan Dry-Run -> 200 OK, strictly dry-run only
            var orphanResp = await PostFormAsync(client, "/resourcelab/lifecycle/orphan/dry-run", token);
            Assert.Equal(HttpStatusCode.OK, orphanResp.StatusCode);
            using var orphanDoc = JsonDocument.Parse(await orphanResp.Content.ReadAsStringAsync());
            Assert.True(orphanDoc.RootElement.GetProperty("dryRunOnly").GetBoolean());
            Assert.False(orphanDoc.RootElement.GetProperty("autoDeletePerformed").GetBoolean());

            await mockStorage.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);
        }
        finally
        {
            await CleanupResourcesAsync(resId);
        }
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex AntiForgeryInputRegex();

    private sealed class TestHeaderAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestHeaderAuth";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var headerValues))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var raw = headerValues.ToString();
            if (!raw.StartsWith(SchemeName + " ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var email = raw[(SchemeName.Length + 1)..].Trim();
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, email),
                new Claim(ClaimTypes.Name, email),
                new Claim(ClaimTypes.Email, email)
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }
}
