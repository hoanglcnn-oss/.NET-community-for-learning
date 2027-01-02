using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.Document;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CrmCommunity.Tests;

public sealed class DocumentUploadPipelineTests : SqlIntegrationTestBase, IDisposable
{
    private readonly string _workspaceRoot;

    public DocumentUploadPipelineTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-3b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            try
            {
                Directory.Delete(_workspaceRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    private ResourceLabDbContext CreateDbContext()
    {
        return CurrentDatabase.CreateContext();
    }

    private static string ResolveSlice03DatasetDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "test-assets", "slice03");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate test-assets/slice03 directory.");
    }

    private static string ResolveQpdfPath()
    {
        var env = Environment.GetEnvironmentVariable("QPDF_PATH");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }

        const string defaultWin = @"C:\Program Files\qpdf\bin\qpdf.exe";
        if (File.Exists(defaultWin))
        {
            return defaultWin;
        }

        return "qpdf";
    }

    private static string ResolveGsPath()
    {
        var env = Environment.GetEnvironmentVariable("GS_PATH");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
        {
            return env;
        }

        const string defaultWin = @"C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe";
        if (File.Exists(defaultWin))
        {
            return defaultWin;
        }

        return "gswin64c";
    }

    private static DocumentProcessingOptions CreateDefaultDocOptions() => new()
    {
        QpdfExecutablePath = ResolveQpdfPath(),
        GhostscriptExecutablePath = ResolveGsPath()
    };

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_HappyPath_Doc01_RecordsExpectedBeforePut_VerifiesHead_CommitsReady_CleansWorkspace_3B_I1()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var expectedObservedBeforeFirstPut = false;
        var storage = CreateMockStorage(storedObjects, async key =>
        {
            await using var checkDb = CreateDbContext();
            expectedObservedBeforeFirstPut = await checkDb.ResourceObjects
                .AnyAsync(o => o.ObjectKey == key && o.Status == ResourceObjectStatus.Expected);
        });

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));
        var spyProcessor = new CountingDocumentProcessor(realProcessor);

        var scope = "DOC-3B-I1-" + Guid.NewGuid().ToString("N")[..8];
        var doc01Path = Path.Combine(ResolveSlice03DatasetDir(), "doc01.pdf");
        var doc01Bytes = await File.ReadAllBytesAsync(doc01Path);

        try
        {
            var pipeline = CreatePipeline(db, storage, spyProcessor);
            await using var inputStream = new MemoryStream(doc01Bytes);
            var result = await pipeline.UploadAsync(new DocumentUploadRequest(
                Content: inputStream,
                FileName: "doc01.pdf",
                OwnerModule: "mxh",
                OwnerScope: scope,
                ContextId: "post-doc-i1",
                ContextUnit: scope));

            Assert.Equal(DocumentUploadOutcome.PublishedNew, result.Outcome);
            Assert.NotNull(result.ResourceId);
            Assert.NotNull(result.AttachmentId);
            Assert.NotNull(result.CanonicalObject);
            Assert.True(expectedObservedBeforeFirstPut);
            Assert.Equal(1, spyProcessor.InspectCount);
            Assert.Equal(1, spyProcessor.ProcessCount);

            var canonical = result.CanonicalObject!;
            Assert.Equal("canonical", canonical.Role);
            Assert.Equal("application/pdf", canonical.ContentType);
            Assert.Equal(13, canonical.PageCount);
            Assert.EndsWith($"/documents/{result.ResourceId:N}/final.pdf", canonical.ObjectKey, StringComparison.Ordinal);
            Assert.True(storedObjects.ContainsKey(canonical.ObjectKey));

            await using var verifyDb = CreateDbContext();
            var resource = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
            Assert.Equal(ResourceStatus.Ready, resource.Status);
            Assert.Equal(ResourceObjectType.Documents, resource.ResourceType);

            var dbObj = await verifyDb.ResourceObjects.SingleAsync(o => o.ResourceId == result.ResourceId);
            Assert.Equal(ResourceObjectStatus.Verified, dbObj.Status);
            Assert.Equal("canonical", dbObj.Role);
            Assert.Equal("application/pdf", dbObj.ContentType);
            Assert.True(dbObj.IsRequired);
            Assert.Null(dbObj.ImageRoles);
            Assert.Null(dbObj.Width);
            Assert.Null(dbObj.Height);

            var attachment = await verifyDb.Attachments.SingleAsync(a => a.Id == result.AttachmentId);
            Assert.Equal(result.ResourceId, attachment.ResourceId);

            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_MandatoryPreserve_SignedAndFormUnderLossless_PreservesExactSha256_3B_I2()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var storage = CreateMockStorage(storedObjects);
        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));

        var scope = "DOC-3B-I2-" + Guid.NewGuid().ToString("N")[..8];
        var dsDir = ResolveSlice03DatasetDir();

        try
        {
            var pipeline = CreatePipeline(db, storage, realProcessor);

            foreach (var (fileName, expectedClass) in new[]
            {
                ("doc05.pdf", PdfClassification.Signed),
                ("ex-01.pdf", PdfClassification.UnsignedInteractiveForm)
            })
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(dsDir, fileName));
                var sourceSha = Convert.ToHexStringLower(SHA256.HashData(bytes));

                await using var ms = new MemoryStream(bytes);
                var result = await pipeline.UploadAsync(new DocumentUploadRequest(
                    Content: ms,
                    FileName: fileName,
                    OwnerModule: "mxh",
                    OwnerScope: scope,
                    ContextId: "post-doc-i2",
                    ContextUnit: scope,
                    ProfileIdOverride: DocumentProcessingOptions.LosslessProfileId));

                Assert.Equal(DocumentUploadOutcome.PublishedNew, result.Outcome);
                Assert.NotNull(result.CanonicalObject);
                Assert.True(result.CanonicalObject!.IsPreserved);
                Assert.False(result.CanonicalObject.OptimizationSubprocessExecuted);
                Assert.Equal(expectedClass, result.CanonicalObject.Classification);
                Assert.Equal(sourceSha, result.CanonicalObject.OutputHashSha256);

                var storedSha = Convert.ToHexStringLower(SHA256.HashData(storedObjects[result.CanonicalObject.ObjectKey].Bytes));
                Assert.Equal(sourceSha, storedSha);
            }

            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_ScopedDedup_ProfileIsolation_AndConcurrentUploads_3B_I3()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var putCount = 0;
        var storage = CreateMockStorage(storedObjects, _ =>
        {
            Interlocked.Increment(ref putCount);
            return Task.CompletedTask;
        });

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));
        var spyProcessor = new CountingDocumentProcessor(realProcessor);

        var scope = "DOC-3B-I3-" + Guid.NewGuid().ToString("N")[..8];
        var doc01Bytes = await File.ReadAllBytesAsync(Path.Combine(ResolveSlice03DatasetDir(), "doc01.pdf"));

        try
        {
            var pipeline = CreatePipeline(db, storage, spyProcessor);

            // 1. First upload under Lossless
            await using var s1 = new MemoryStream(doc01Bytes);
            var r1 = await pipeline.UploadAsync(new DocumentUploadRequest(
                s1, "doc01-a.pdf", "mxh", scope, "ctx-1", scope,
                ProfileIdOverride: DocumentProcessingOptions.LosslessProfileId));
            Assert.Equal(DocumentUploadOutcome.PublishedNew, r1.Outcome);

            // 2. Duplicate upload same scope + same profile -> ReusedReady, InspectCount == 2, ProcessCount == 1, PUT == 1
            await using var s2 = new MemoryStream(doc01Bytes);
            var r2 = await pipeline.UploadAsync(new DocumentUploadRequest(
                s2, "doc01-b.pdf", "mxh", scope, "ctx-2", scope,
                ProfileIdOverride: DocumentProcessingOptions.LosslessProfileId));
            Assert.Equal(DocumentUploadOutcome.ReusedReady, r2.Outcome);
            Assert.Equal(r1.ResourceId, r2.ResourceId);
            Assert.NotEqual(r1.AttachmentId, r2.AttachmentId);
            Assert.Equal(2, spyProcessor.InspectCount);
            Assert.Equal(1, spyProcessor.ProcessCount);
            Assert.Equal(1, Volatile.Read(ref putCount));

            // 3. Same bytes + same scope + different profile (Preserve) -> PublishedNew (profile isolation)
            await using var s3 = new MemoryStream(doc01Bytes);
            var r3 = await pipeline.UploadAsync(new DocumentUploadRequest(
                s3, "doc01-c.pdf", "mxh", scope, "ctx-3", scope,
                ProfileIdOverride: DocumentProcessingOptions.PreserveProfileId));
            Assert.Equal(DocumentUploadOutcome.PublishedNew, r3.Outcome);
            Assert.NotEqual(r1.ResourceId, r3.ResourceId);
            Assert.Equal(3, spyProcessor.InspectCount);
            Assert.Equal(2, spyProcessor.ProcessCount);
            Assert.Equal(2, Volatile.Read(ref putCount));

            // 4. Concurrent 2-thread upload on fresh scope
            var concScope = scope + "-CONC";
            try
            {
                var barrier = new Barrier(2);
                var concPipeline1 = CreatePipeline(CreateDbContext(), storage, spyProcessor);
                var concPipeline2 = CreatePipeline(CreateDbContext(), storage, spyProcessor);

                var t1 = Task.Run(async () =>
                {
                    barrier.SignalAndWait();
                    await using var ms = new MemoryStream(doc01Bytes);
                    return await concPipeline1.UploadAsync(new DocumentUploadRequest(
                        ms, "conc-1.pdf", "mxh", concScope, "ctx-c1", concScope));
                });

                var t2 = Task.Run(async () =>
                {
                    barrier.SignalAndWait();
                    await using var ms = new MemoryStream(doc01Bytes);
                    return await concPipeline2.UploadAsync(new DocumentUploadRequest(
                        ms, "conc-2.pdf", "mxh", concScope, "ctx-c2", concScope));
                });

                var results = await Task.WhenAll(t1, t2);
                Assert.Single(results, r => r.Outcome == DocumentUploadOutcome.PublishedNew);
                Assert.Single(results, r => r.Outcome is DocumentUploadOutcome.ReusedReady or DocumentUploadOutcome.AlreadyPending);
                Assert.Equal(results[0].ResourceId, results[1].ResourceId);
                Assert.Equal(3, spyProcessor.ProcessCount);
                Assert.Equal(3, Volatile.Read(ref putCount));
            }
            finally
            {
                await CleanupSqlScopeAsync(concScope);
            }

            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_SecurityAndFailureGates_RejectBeforeReserveAndCleanupPartialFailure_3B_I4()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var storage = CreateMockStorage(storedObjects);
        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));

        var scope = "DOC-3B-I4-" + Guid.NewGuid().ToString("N")[..8];
        var dsDir = ResolveSlice03DatasetDir();

        try
        {
            var pipeline = CreatePipeline(db, storage, realProcessor);

            // 1. Spoofed .pdf (PNG header) -> RejectedNotDocument
            var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
            await using (var ms = new MemoryStream(pngBytes))
            {
                var r = await pipeline.UploadAsync(new DocumentUploadRequest(ms, "spoof.pdf", "mxh", scope, "c1", scope));
                Assert.Equal(DocumentUploadOutcome.RejectedNotDocument, r.Outcome);
                Assert.Null(r.ResourceId);
            }

            // 2. Malware verdict -> RejectedIngest
            var infectedScanner = Substitute.For<IMalwareScanner>();
            infectedScanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Infected, "Eicar-Test-Signature", "mock-infected")));
            var infectedPipeline = CreatePipeline(db, storage, realProcessor, infectedScanner);
            var doc01Bytes = await File.ReadAllBytesAsync(Path.Combine(dsDir, "doc01.pdf"));
            await using (var ms = new MemoryStream(doc01Bytes))
            {
                var r = await infectedPipeline.UploadAsync(new DocumentUploadRequest(ms, "eicar.pdf", "mxh", scope, "c2", scope));
                Assert.Equal(DocumentUploadOutcome.RejectedIngest, r.Outcome);
                Assert.Null(r.ResourceId);
            }

            // 3. Corrupt PDF -> RejectedInvalidDocument before ReserveOrReuseAsync
            await using (var ms = new MemoryStream("%PDF-1.7\n%corrupt-truncated\n"u8.ToArray()))
            {
                var r = await pipeline.UploadAsync(new DocumentUploadRequest(ms, "corrupt.pdf", "mxh", scope, "c3", scope));
                Assert.Equal(DocumentUploadOutcome.RejectedInvalidDocument, r.Outcome);
                Assert.Null(r.ResourceId);
            }

            // 4. Encrypted PDF -> RejectedInvalidDocument before ReserveOrReuseAsync
            var encPath = Path.Combine(_workspaceRoot, "encrypted.pdf");
            await CreateEncryptedPdfAsync(Path.Combine(dsDir, "doc01.pdf"), encPath);
            await using (var ms = new MemoryStream(await File.ReadAllBytesAsync(encPath)))
            {
                var r = await pipeline.UploadAsync(new DocumentUploadRequest(ms, "encrypted.pdf", "mxh", scope, "c4", scope));
                Assert.Equal(DocumentUploadOutcome.RejectedInvalidDocument, r.Outcome);
                Assert.Null(r.ResourceId);
            }

            // 5. Structural-warning rejection fixture doc03.pdf -> RejectedInvalidDocument before ReserveOrReuseAsync
            var doc03Bytes = await File.ReadAllBytesAsync(Path.Combine(dsDir, "doc03.pdf"));
            await using (var ms = new MemoryStream(doc03Bytes))
            {
                var r = await pipeline.UploadAsync(new DocumentUploadRequest(ms, "doc03.pdf", "mxh", scope, "c5", scope));
                Assert.Equal(DocumentUploadOutcome.RejectedInvalidDocument, r.Outcome);
                Assert.Null(r.ResourceId);
            }

            await using (var checkDb = CreateDbContext())
            {
                Assert.Equal(0, await checkDb.Resources.CountAsync(r => r.OwnerScope == scope));
                Assert.Equal(0, await checkDb.Attachments.CountAsync(a => a.ContextUnit == scope));
            }

            // 6. Partial S3 failure -> FailedStorageOrPublish, Resource.Status == Failed, 0 Attachments
            var failingStorage = Substitute.For<IObjectStorageAdapter>();
            failingStorage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<Task<ObjectPutResult>>(_ => throw new InvalidOperationException("Simulated S3 PUT failure."));

            var failPipeline = CreatePipeline(db, failingStorage, realProcessor);
            await using (var ms = new MemoryStream(doc01Bytes))
            {
                var r = await failPipeline.UploadAsync(new DocumentUploadRequest(ms, "fail.pdf", "mxh", scope, "c6", scope));
                Assert.Equal(DocumentUploadOutcome.FailedStorageOrPublish, r.Outcome);
                Assert.NotNull(r.ResourceId);
                Assert.Null(r.AttachmentId);

                await using var verifyDb = CreateDbContext();
                var res = await verifyDb.Resources.SingleAsync(x => x.Id == r.ResourceId);
                Assert.Equal(ResourceStatus.Failed, res.Status);
                Assert.Equal(0, await verifyDb.Attachments.CountAsync(a => a.ResourceId == r.ResourceId));
            }

            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task DocumentUploadEndpoint_RealKestrelHttp_Enforces51MiBLimitAndAuth_3B_I5()
    {
        await GetDatabaseAsync("DocumentUpload");
        var scope = "LAB00001";
        var ctxId = "kestrel-3b-i5-" + Guid.NewGuid().ToString("N")[..8];
        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var storage = CreateMockStorage(storedObjects);

        var scanner = Substitute.For<IMalwareScanner>();
        scanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean, Detail: "mock: OK")));

        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:ResourceLabConnection"] = CurrentDatabase.ConnectionString,
                        ["Workspace:RootPath"] = _workspaceRoot,
                        ["DocumentProcessing:QpdfExecutablePath"] = ResolveQpdfPath(),
                        ["DocumentProcessing:GhostscriptExecutablePath"] = ResolveGsPath()
                    });
                });

                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<DbContextOptions<ResourceLabDbContext>>();
                    services.AddDbContext<ResourceLabDbContext>(o => o.UseSqlServer(
                        CurrentDatabase.ConnectionString,
                        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema)));
                    services.RemoveAll<IObjectStorageAdapter>();
                    services.AddSingleton(storage);
                    services.RemoveAll<IMalwareScanner>();
                    services.AddSingleton(scanner);

                    services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = "Test";
                        options.DefaultChallengeScheme = "Test";
                    }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
                });
            });

        factory.UseKestrel(0);
        factory.StartServer();

        var server = factory.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var http = new HttpClient
        {
            BaseAddress = new Uri(address),
            Timeout = TimeSpan.FromMinutes(2)
        };

        var dsDir = ResolveSlice03DatasetDir();
        var doc02Bytes = await File.ReadAllBytesAsync(Path.Combine(dsDir, "doc02.pdf"));
        var doc01Bytes = await File.ReadAllBytesAsync(Path.Combine(dsDir, "doc01.pdf"));
        var createdResourceIds = new List<Guid>();

        try
        {
            // 1. Real Kestrel multipart upload of doc02.pdf (20.57 MB) -> 200 OK
            using (var form = new MultipartFormDataContent())
            {
                var fileContent = new ByteArrayContent(doc02Bytes);
                fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
                form.Add(fileContent, "file", "doc02.pdf");
                form.Add(new StringContent(scope), "ownerScope");
                form.Add(new StringContent(ctxId), "contextId");

                using var req = new HttpRequestMessage(HttpMethod.Post, "/resourcelab/documents/upload")
                {
                    Content = form
                };
                req.Headers.Add("X-Test-User", "member@demo.local");

                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

                using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var outcome = json.RootElement.GetProperty("outcome").GetString();
                Assert.Equal("PublishedNew", outcome);
                if (json.RootElement.TryGetProperty("resourceId", out var ridProp) && ridProp.TryGetGuid(out var rid))
                {
                    createdResourceIds.Add(rid);
                }
                Assert.Equal(20, json.RootElement.GetProperty("canonicalObject").GetProperty("pageCount").GetInt32());
            }

            // 2. Cross-unit upload by outsider@demo.local -> 403 Forbidden
            using (var form = new MultipartFormDataContent())
            {
                var fileContent = new ByteArrayContent(doc01Bytes);
                fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
                form.Add(fileContent, "file", "doc01.pdf");
                form.Add(new StringContent(scope), "ownerScope");
                form.Add(new StringContent(ctxId), "contextId");

                using var req = new HttpRequestMessage(HttpMethod.Post, "/resourcelab/documents/upload")
                {
                    Content = form
                };
                req.Headers.Add("X-Test-User", "outsider@demo.local");

                using var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }

            // 3. Uploading doc02.pdf (20.57 MB) to /resourcelab/images/upload still hits global 11 MiB limit
            using (var form = new MultipartFormDataContent())
            {
                var fileContent = new ByteArrayContent(doc02Bytes);
                fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/pdf");
                form.Add(fileContent, "file", "doc02.pdf");
                form.Add(new StringContent(scope), "ownerScope");
                form.Add(new StringContent(ctxId), "contextId");

                using var req = new HttpRequestMessage(HttpMethod.Post, "/resourcelab/images/upload")
                {
                    Content = form
                };
                req.Headers.ExpectContinue = true;
                req.Headers.Add("X-Test-User", "member@demo.local");

                using var resp = await http.SendAsync(req);
                Assert.True(
                    resp.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest,
                    $"Expected 413 or 400 on /resourcelab/images/upload for 20.57 MB payload, got {(int)resp.StatusCode} {resp.StatusCode}.");
            }
        }
        finally
        {
            await using var cleanupDb = CreateDbContext();
            if (createdResourceIds.Count > 0)
            {
                await cleanupDb.Attachments.Where(a => createdResourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
                await cleanupDb.ResourceObjects.Where(o => createdResourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
                await cleanupDb.Resources.Where(r => createdResourceIds.Contains(r.Id)).ExecuteDeleteAsync();
            }
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS", "RUN_CLAMAV_TESTS", "RUN_S3_E2E_TESTS")]
    public async Task UploadAsync_RealSql_RealClamAv_RealVnptS3_Doc01AndDoc02_VerifiesSha256AndExactCleanup_3B_I6()
    {
        await GetDatabaseAsync("DocumentUpload");
        var config = new ConfigurationBuilder()
            .SetBasePath(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "CrmCommunity.Web")))
            .AddJsonFile("appsettings.json", optional: false)
            .AddUserSecrets("resourcelab-web-poc", reloadOnChange: false)
            .AddUserSecrets("resourcelab-storage-smoke-1a", reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();

        var s3Options = config.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>()
            ?? new ObjectStorageOptions();
        s3Options.BasePrefix = "poc_lab/";
        s3Options.WriteEnabled = true;
        s3Options.DeleteEnabled = true;

        if (string.IsNullOrWhiteSpace(s3Options.AccessKey) || string.IsNullOrWhiteSpace(s3Options.SecretKey))
        {
            throw new InvalidOperationException("VNPT S3 AccessKey/SecretKey must be configured via User Secrets or environment variables to run 3B-I6.");
        }

        var optsWrapper = Microsoft.Extensions.Options.Options.Create(s3Options);
        var guard = new ObjectStorageBoundaryGuard(optsWrapper);
        var adapter = new S3ObjectStorageAdapter(optsWrapper, guard);

        var clamAv = new ClamAvMalwareScanner(Microsoft.Extensions.Options.Options.Create(new MalwareScannerOptions
        {
            Host = "127.0.0.1",
            Port = 3310,
            TimeoutSeconds = 30,
            ChunkSizeBytes = 65536,
            FailClosed = true
        }));

        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));

        var pipeline = CreatePipeline(db, adapter, realProcessor, clamAv, guard);
        var scope = "DOC-3B-" + Guid.NewGuid().ToString("N")[..8];
        var dsDir = ResolveSlice03DatasetDir();
        var uploadedKeys = new List<string>();

        try
        {
            foreach (var (fileName, expectedPages) in new[] { ("doc01.pdf", 13), ("doc02.pdf", 20) })
            {
                var bytes = await File.ReadAllBytesAsync(Path.Combine(dsDir, fileName));
                await using var ms = new MemoryStream(bytes);

                var result = await pipeline.UploadAsync(new DocumentUploadRequest(
                    Content: ms,
                    FileName: fileName,
                    OwnerModule: "mxh",
                    OwnerScope: scope,
                    ContextId: "post-doc-s3-e2e",
                    ContextUnit: scope));

                Assert.Equal(DocumentUploadOutcome.PublishedNew, result.Outcome);
                Assert.NotNull(result.ResourceId);
                Assert.NotNull(result.AttachmentId);
                Assert.NotNull(result.CanonicalObject);

                var canonical = result.CanonicalObject!;
                Assert.StartsWith($"poc_lab/mxh/{scope}/documents/{result.ResourceId:N}/final.pdf", canonical.ObjectKey, StringComparison.Ordinal);
                Assert.Equal(expectedPages, canonical.PageCount);
                uploadedKeys.Add(canonical.ObjectKey);

                var head = await adapter.HeadObjectAsync(canonical.ObjectKey);
                Assert.NotNull(head);
                Assert.Equal(canonical.SizeBytes, head!.ContentLength);

                await using var read = await adapter.OpenReadAsync(canonical.ObjectKey);
                Assert.NotNull(read);
                using var downloaded = new MemoryStream();
                await read!.Content.CopyToAsync(downloaded);
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(downloaded.ToArray()));
                Assert.Equal(canonical.OutputHashSha256, actualSha);

                await using var verifyDb = CreateDbContext();
                var res = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
                Assert.Equal(ResourceStatus.Ready, res.Status);

                var dbObj = await verifyDb.ResourceObjects.SingleAsync(o => o.ResourceId == result.ResourceId);
                Assert.Equal(ResourceObjectStatus.Verified, dbObj.Status);
                Assert.Equal(actualSha, dbObj.OutputHash);
            }

            AssertWorkspaceClean();
        }
        finally
        {
            await using var cleanupDb = CreateDbContext();
            var dbKeys = await cleanupDb.ResourceObjects
                .Where(o => o.Resource.OwnerScope == scope)
                .Select(o => o.ObjectKey)
                .ToListAsync();

            foreach (var key in dbKeys.Union(uploadedKeys, StringComparer.Ordinal))
            {
                await adapter.DeleteObjectAsync(key);
                var afterDelete = await adapter.HeadObjectAsync(key);
                Assert.Null(afterDelete);
            }

            await CleanupSqlScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_MaxPagesEnforcedBeforeDedup_RejectsReadyReuseWhenLimitLowered_REV_3B_01()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var putCount = 0;
        var storage = CreateMockStorage(storedObjects, _ =>
        {
            Interlocked.Increment(ref putCount);
            return Task.CompletedTask;
        });

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));
        var doc01Bytes = await File.ReadAllBytesAsync(Path.Combine(ResolveSlice03DatasetDir(), "doc01.pdf"));
        var scope = "DOC-REV-01-" + Guid.NewGuid().ToString("N")[..8];
        var freshScope = scope + "-FRESH";

        try
        {
            var defaultPipeline = CreatePipeline(db, storage, realProcessor);
            await using (var ms = new MemoryStream(doc01Bytes))
            {
                var r1 = await defaultPipeline.UploadAsync(new DocumentUploadRequest(
                    ms, "doc01.pdf", "mxh", scope, "ctx-1", scope));
                Assert.Equal(DocumentUploadOutcome.PublishedNew, r1.Outcome);
                Assert.NotNull(r1.ResourceId);
                Assert.NotNull(r1.AttachmentId);
            }
            Assert.Equal(1, Volatile.Read(ref putCount));

            // Lower MaxPages below doc01.pdf page count (13) and re-upload identical bytes in same scope/profile
            var tightOptions = CreateDefaultDocOptions();
            tightOptions.MaxPages = 5;
            using var tightProcessor = new PdfDocumentProcessor(Microsoft.Extensions.Options.Options.Create(tightOptions));
            var tightPipeline = CreatePipeline(db, storage, tightProcessor, docOptionsOverride: tightOptions);

            await using (var ms2 = new MemoryStream(doc01Bytes))
            {
                var r2 = await tightPipeline.UploadAsync(new DocumentUploadRequest(
                    ms2, "doc01-reuse.pdf", "mxh", scope, "ctx-2", scope));
                Assert.Equal(DocumentUploadOutcome.RejectedInvalidDocument, r2.Outcome);
                Assert.Null(r2.ResourceId);
                Assert.Null(r2.AttachmentId);
            }

            await using (var ms3 = new MemoryStream(doc01Bytes))
            {
                var r3 = await tightPipeline.UploadAsync(new DocumentUploadRequest(
                    ms3, "doc01-fresh.pdf", "mxh", freshScope, "ctx-3", freshScope));
                Assert.Equal(DocumentUploadOutcome.RejectedInvalidDocument, r3.Outcome);
                Assert.Null(r3.ResourceId);
                Assert.Null(r3.AttachmentId);
            }

            Assert.Equal(1, Volatile.Read(ref putCount));

            await using var verifyDb = CreateDbContext();
            Assert.Equal(1, await verifyDb.Attachments.CountAsync(a => a.ContextUnit == scope));
            Assert.Equal(0, await verifyDb.Resources.CountAsync(r => r.OwnerScope == freshScope));
            Assert.Equal(0, await verifyDb.Attachments.CountAsync(a => a.ContextUnit == freshScope));
            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
            await CleanupSqlScopeAsync(freshScope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_CrossScopeIsolation_SameBytesAndProfile_CreatesSeparateResourceAndKey_REV_3B_02()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var putCount = 0;
        var storage = CreateMockStorage(storedObjects, _ =>
        {
            Interlocked.Increment(ref putCount);
            return Task.CompletedTask;
        });

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));
        var spyProcessor = new CountingDocumentProcessor(realProcessor);

        var scopeA = "DOC-REV-02A-" + Guid.NewGuid().ToString("N")[..6];
        var scopeB = "DOC-REV-02B-" + Guid.NewGuid().ToString("N")[..6];
        var doc01Bytes = await File.ReadAllBytesAsync(Path.Combine(ResolveSlice03DatasetDir(), "doc01.pdf"));

        try
        {
            var pipeline = CreatePipeline(db, storage, spyProcessor);

            await using var msA = new MemoryStream(doc01Bytes);
            var rA = await pipeline.UploadAsync(new DocumentUploadRequest(
                msA, "doc01.pdf", "mxh", scopeA, "ctx-a", scopeA,
                ProfileIdOverride: DocumentProcessingOptions.LosslessProfileId));

            await using var msB = new MemoryStream(doc01Bytes);
            var rB = await pipeline.UploadAsync(new DocumentUploadRequest(
                msB, "doc01.pdf", "mxh", scopeB, "ctx-b", scopeB,
                ProfileIdOverride: DocumentProcessingOptions.LosslessProfileId));

            Assert.Equal(DocumentUploadOutcome.PublishedNew, rA.Outcome);
            Assert.Equal(DocumentUploadOutcome.PublishedNew, rB.Outcome);
            Assert.NotNull(rA.ResourceId);
            Assert.NotNull(rB.ResourceId);
            Assert.NotEqual(rA.ResourceId, rB.ResourceId);
            Assert.StartsWith($"poc_lab/mxh/{scopeA}/documents/{rA.ResourceId:N}/final.pdf", rA.CanonicalObject!.ObjectKey, StringComparison.Ordinal);
            Assert.StartsWith($"poc_lab/mxh/{scopeB}/documents/{rB.ResourceId:N}/final.pdf", rB.CanonicalObject!.ObjectKey, StringComparison.Ordinal);
            Assert.Equal(2, spyProcessor.ProcessCount);
            Assert.Equal(2, Volatile.Read(ref putCount));
            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scopeA);
            await CleanupSqlScopeAsync(scopeB);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_PutSucceedsHeadFails_MarksFailedRetainsInventoryCleansWorkspace_REV_3B_03()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                var stream = callInfo.ArgAt<Stream>(1);
                var contentType = callInfo.ArgAt<string>(2);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                storedObjects[key] = (ms.ToArray(), contentType);
                return new ObjectPutResult(key, "\"etag-mock\"");
            });
        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ObjectHeadResult?>(null));

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));
        var scope = "DOC-REV-03-" + Guid.NewGuid().ToString("N")[..8];
        var doc01Bytes = await File.ReadAllBytesAsync(Path.Combine(ResolveSlice03DatasetDir(), "doc01.pdf"));

        try
        {
            var pipeline = CreatePipeline(db, storage, realProcessor);
            await using var ms = new MemoryStream(doc01Bytes);
            var result = await pipeline.UploadAsync(new DocumentUploadRequest(
                ms, "doc01.pdf", "mxh", scope, "ctx-head-fail", scope));

            Assert.Equal(DocumentUploadOutcome.FailedStorageOrPublish, result.Outcome);
            Assert.NotNull(result.ResourceId);
            Assert.Null(result.AttachmentId);

            await using var verifyDb = CreateDbContext();
            var res = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
            Assert.Equal(ResourceStatus.Failed, res.Status);
            Assert.Equal(0, await verifyDb.Attachments.CountAsync(a => a.ResourceId == result.ResourceId));

            var dbObj = await verifyDb.ResourceObjects.SingleAsync(o => o.ResourceId == result.ResourceId);
            Assert.Equal(ResourceObjectStatus.Stored, dbObj.Status);
            Assert.True(storedObjects.TryGetValue(dbObj.ObjectKey, out var storedItem));
            Assert.Equal(dbObj.SizeBytes, storedItem.Bytes.LongLength);

            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_CancellationAfterReserve_MarksFailedNoAttachmentRetainsInventoryCleansWorkspace_REV_3B_04()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        using var cts = new CancellationTokenSource();
        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                var stream = callInfo.ArgAt<Stream>(1);
                var contentType = callInfo.ArgAt<string>(2);
                var ct = callInfo.ArgAt<CancellationToken>(3);

                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, CancellationToken.None);
                storedObjects[key] = (ms.ToArray(), contentType);

                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return new ObjectPutResult(key, "\"etag-mock\"");
            });

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));
        var scope = "DOC-REV-04-" + Guid.NewGuid().ToString("N")[..8];
        var doc01Bytes = await File.ReadAllBytesAsync(Path.Combine(ResolveSlice03DatasetDir(), "doc01.pdf"));

        try
        {
            var pipeline = CreatePipeline(db, storage, realProcessor);
            await using var ms = new MemoryStream(doc01Bytes);
            var result = await pipeline.UploadAsync(new DocumentUploadRequest(
                ms, "doc01.pdf", "mxh", scope, "ctx-cancel", scope), cts.Token);

            Assert.Equal(DocumentUploadOutcome.FailedStorageOrPublish, result.Outcome);
            Assert.NotNull(result.ResourceId);
            Assert.Null(result.AttachmentId);

            await using var verifyDb = CreateDbContext();
            var res = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
            Assert.Equal(ResourceStatus.Failed, res.Status);
            Assert.Equal(0, await verifyDb.Attachments.CountAsync(a => a.ResourceId == result.ResourceId));

            var dbObj = await verifyDb.ResourceObjects.SingleAsync(o => o.ResourceId == result.ResourceId);
            Assert.Equal(ResourceObjectStatus.Expected, dbObj.Status);
            Assert.True(storedObjects.ContainsKey(dbObj.ObjectKey));

            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS")]
    public async Task UploadAsync_UnsafeActionAndEmbeddedFile_RejectedBeforeReservationZeroPut_REV_3B_05()
    {
        await GetDatabaseAsync("DocumentUpload");
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var putCount = 0;
        var storage = CreateMockStorage(storedObjects, _ =>
        {
            Interlocked.Increment(ref putCount);
            return Task.CompletedTask;
        });

        using var realProcessor = new PdfDocumentProcessor(
            Microsoft.Extensions.Options.Options.Create(CreateDefaultDocOptions()));
        var scope = "DOC-REV-05-" + Guid.NewGuid().ToString("N")[..8];

        var unsafeActionPath = Path.Combine(_workspaceRoot, "unsafe-action.pdf");
        var embeddedFilePath = Path.Combine(_workspaceRoot, "embedded-file.pdf");
        PdfDocumentProcessorTests.WriteMinimalPdf(
            unsafeActionPath,
            extraCatalogEntries: "/OpenAction << /Type /Action /S /GoTo /D [3 0 R /Fit] /Next << /Type /Action /S /Launch /F (calc.exe) >> >>");
        PdfDocumentProcessorTests.WriteMinimalPdfWithEmbeddedStream(embeddedFilePath);

        try
        {
            var pipeline = CreatePipeline(db, storage, realProcessor);

            foreach (var (path, fileName) in new[]
            {
                (unsafeActionPath, "unsafe-action.pdf"),
                (embeddedFilePath, "embedded-file.pdf")
            })
            {
                var bytes = await File.ReadAllBytesAsync(path);
                await using var ms = new MemoryStream(bytes);
                var result = await pipeline.UploadAsync(new DocumentUploadRequest(
                    ms, fileName, "mxh", scope, "ctx-sec", scope));

                Assert.Equal(DocumentUploadOutcome.RejectedInvalidDocument, result.Outcome);
                Assert.Null(result.ResourceId);
                Assert.Null(result.AttachmentId);
            }

            await using var verifyDb = CreateDbContext();
            Assert.Equal(0, await verifyDb.Resources.CountAsync(r => r.OwnerScope == scope));
            Assert.Equal(0, await verifyDb.Attachments.CountAsync(a => a.ContextUnit == scope));
            Assert.Equal(0, Volatile.Read(ref putCount));
            AssertWorkspaceClean();
        }
        finally
        {
            await CleanupSqlScopeAsync(scope);
        }
    }

    private DocumentUploadPipelineService CreatePipeline(
        ResourceLabDbContext db,
        IObjectStorageAdapter storage,
        IDocumentProcessor processor,
        IMalwareScanner? malwareScanner = null,
        ObjectStorageBoundaryGuard? guard = null,
        DocumentProcessingOptions? docOptionsOverride = null)
    {
        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var signatureInspector = new FileSignatureInspector();
        if (malwareScanner is null)
        {
            malwareScanner = Substitute.For<IMalwareScanner>();
            malwareScanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean, Detail: "mock: OK")));
        }

        var workspaceOpts = Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions { RootPath = _workspaceRoot });
        var ingestService = new UploadIngestService(workspace, signatureInspector, malwareScanner, workspaceOpts);
        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var docOpts = Microsoft.Extensions.Options.Options.Create(docOptionsOverride ?? CreateDefaultDocOptions());

        guard ??= new ObjectStorageBoundaryGuard(Microsoft.Extensions.Options.Options.Create(new ObjectStorageOptions
        {
            BasePrefix = "poc_lab/",
            WriteEnabled = true,
            DeleteEnabled = true
        }));
        var keyBuilder = new ObjectKeyBuilder(guard);

        return new DocumentUploadPipelineService(
            ingestService,
            workspace,
            registry,
            registryObjectRegistry,
            processor,
            keyBuilder,
            storage,
            docOpts,
            NullLogger<DocumentUploadPipelineService>.Instance);
    }

    private static IObjectStorageAdapter CreateMockStorage(
        Dictionary<string, (byte[] Bytes, string ContentType)> storedObjects,
        Func<string, Task>? onFirstPutOrEveryPut = null)
    {
        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                var stream = callInfo.ArgAt<Stream>(1);
                var contentType = callInfo.ArgAt<string>(2);

                if (onFirstPutOrEveryPut is not null)
                {
                    await onFirstPutOrEveryPut(key);
                }

                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                lock (storedObjects)
                {
                    storedObjects[key] = (ms.ToArray(), contentType);
                }
                return new ObjectPutResult(key, "\"etag-mock\"");
            });

        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                lock (storedObjects)
                {
                    if (!storedObjects.TryGetValue(key, out var item))
                    {
                        return Task.FromResult<ObjectHeadResult?>(null);
                    }

                    return Task.FromResult<ObjectHeadResult?>(
                        new ObjectHeadResult(key, item.Bytes.LongLength, item.ContentType, "\"etag-mock\""));
                }
            });

        return storage;
    }

    private async Task CleanupSqlScopeAsync(string scope)
    {
        await using var cleanupDb = CreateDbContext();
        var resourceIds = await cleanupDb.Resources
            .Where(r => r.OwnerScope == scope)
            .Select(r => r.Id)
            .ToListAsync();

        if (resourceIds.Count > 0)
        {
            await cleanupDb.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
            await cleanupDb.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
            await cleanupDb.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
        }
    }

    private static async Task CreateEncryptedPdfAsync(string sourcePath, string destPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveQpdfPath(),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--encrypt");
        psi.ArgumentList.Add("userpass");
        psi.ArgumentList.Add("ownerpass");
        psi.ArgumentList.Add("256");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(sourcePath);
        psi.ArgumentList.Add(destPath);

        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"qpdf --encrypt failed with exit code {proc.ExitCode}.");
        }
    }

    private void AssertWorkspaceClean()
    {
        var uploadsDir = Path.Combine(_workspaceRoot, "uploads");
        var processingDir = Path.Combine(_workspaceRoot, "processing");
        if (Directory.Exists(uploadsDir))
        {
            Assert.Empty(Directory.GetDirectories(uploadsDir));
        }
        if (Directory.Exists(processingDir))
        {
            Assert.Empty(Directory.GetDirectories(processingDir));
        }
    }

    private sealed class CountingDocumentProcessor(IDocumentProcessor inner) : IDocumentProcessor
    {
        private int _inspectCount;
        private int _processCount;

        public int InspectCount => Volatile.Read(ref _inspectCount);
        public int ProcessCount => Volatile.Read(ref _processCount);

        public Task<PdfStructuralInspection> InspectAsync(string sourceFilePath, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _inspectCount);
            return inner.InspectAsync(sourceFilePath, ct);
        }

        public Task<DocumentProcessingResult> ProcessAsync(
            string sourceFilePath,
            string outputDirectory,
            DocumentProcessingPolicy policy,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _processCount);
            return inner.ProcessAsync(sourceFilePath, outputDirectory, policy, ct);
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers["X-Test-User"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], "Test");
            var principal = new ClaimsPrincipal(identity);
            var ticket = new AuthenticationTicket(principal, "Test");
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
