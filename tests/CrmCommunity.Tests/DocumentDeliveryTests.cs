using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Processing.Document;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.AspNetCore.Authentication;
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

public sealed class DocumentDeliveryTests
{
    private static string GetSqlConnectionString() =>
        Environment.GetEnvironmentVariable("RESOURCELAB_SQL_CONNECTION")
        ?? "Server=localhost,14333;Database=ResourceLabDb;User Id=sa;Password=DevOnly_StrongPass123!;TrustServerCertificate=True;";

    private static ResourceLabDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ResourceLabDbContext>()
            .UseSqlServer(
                GetSqlConnectionString(),
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema))
            .Options;
        return new ResourceLabDbContext(options);
    }

    [Theory]
    [InlineData(null, null, 4096, ByteRangeResolution.Full, 0, 4095)]
    [InlineData("", null, 4096, ByteRangeResolution.Full, 0, 4095)]
    [InlineData("bytes=0-1023", "\"etag-1\"", 4096, ByteRangeResolution.Full, 0, 4095)]
    [InlineData("bytes=0-1023", null, 4096, ByteRangeResolution.Partial, 0, 1023)]
    [InlineData("bytes=1024-", null, 4096, ByteRangeResolution.Partial, 1024, 4095)]
    [InlineData("bytes=-512", null, 4096, ByteRangeResolution.Partial, 3584, 4095)]
    [InlineData("bytes=-9999", null, 4096, ByteRangeResolution.Partial, 0, 4095)]
    [InlineData("bytes=2000-999999", null, 4096, ByteRangeResolution.Partial, 2000, 4095)]
    [InlineData("bytes=0-10, 20-30", null, 4096, ByteRangeResolution.Full, 0, 4095)]
    [InlineData("items=0-10", null, 4096, ByteRangeResolution.Full, 0, 4095)]
    [InlineData("bytes=invalid", null, 4096, ByteRangeResolution.Full, 0, 4095)]
    [InlineData("bytes=4096-", null, 4096, ByteRangeResolution.Unsatisfiable, 0, 0)]
    [InlineData("bytes=9999-10000", null, 4096, ByteRangeResolution.Unsatisfiable, 0, 0)]
    [InlineData("bytes=-0", null, 4096, ByteRangeResolution.Unsatisfiable, 0, 0)]
    [InlineData("bytes=0-0", null, 0, ByteRangeResolution.Unsatisfiable, 0, 0)]
    public void HttpByteRangeParser_HandlesAllRangeSemantics_3C_U1(
        string? rangeHeader,
        string? ifRangeHeader,
        long totalLength,
        ByteRangeResolution expectedKind,
        long expectedStart,
        long expectedEnd)
    {
        var result = HttpByteRangeParser.Parse(rangeHeader, ifRangeHeader, totalLength);
        Assert.Equal(expectedKind, result.Kind);
        Assert.Equal(expectedStart, result.Start);
        Assert.Equal(expectedEnd, result.End);
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DocumentDelivery_EnforcesAuthorizationAndTypeIsolation_ZeroStorageCallsWhenDenied_3C_I1()
    {
        var conn = GetSqlConnectionString();
        await using var seedDb = CreateDbContext();
        await seedDb.Database.MigrateAsync();

        var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(seedDb, TimeProvider.System);
        var docAttachmentId = await SeedReadyDocumentAsync(registry, registryObjectRegistry, "LAB00001", "doc-secret.pdf", 2048);
        var imgAttachmentId = await SeedReadyImageAsync(registry, registryObjectRegistry, "LAB00001", "img-only.webp");

        var mockStorage = Substitute.For<IObjectStorageAdapter>();

        await using var factory = CreateFactory(conn, mockStorage);
        try
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            // 1. Anonymous -> 401/302
            var anonResp = await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/meta");
            Assert.True(anonResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect);

            // 2. outsider@demo.local cannot access LAB00001 -> 403 on meta, content, presigned, 0 S3 calls
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "outsider@demo.local");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/meta")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content?mode=presigned")).StatusCode);

            // 3. Image attachment ID on document endpoints -> 404
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/resourcelab/documents/{imgAttachmentId}/meta")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/resourcelab/documents/{imgAttachmentId}/content")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/resourcelab/documents/{Guid.NewGuid()}/meta")).StatusCode);

            await mockStorage.DidNotReceiveWithAnyArgs().OpenReadAsync(default!, default, default);
            mockStorage.DidNotReceiveWithAnyArgs().GetPresignedReadUrl(default!, default);
        }
        finally
        {
            await CleanupAttachmentsAsync(docAttachmentId, imgAttachmentId);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DocumentDelivery_MetaHeadDispositionPresignedAndFailureHandling_3C_I2()
    {
        var conn = GetSqlConnectionString();
        await using var seedDb = CreateDbContext();
        await seedDb.Database.MigrateAsync();

        var pdfBytes = BuildDeterministicPdfBytes(4096);
        var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(seedDb, TimeProvider.System);
        var docAttachmentId = await SeedReadyDocumentAsync(registry, registryObjectRegistry, "LAB00001", "report\r\n\"bad\";name.pdf", pdfBytes.Length);

        var spyStreams = new List<SpyDisposableStream>();
        var throwStorageError = false;
        var returnNullObject = false;

        var mockStorage = Substitute.For<IObjectStorageAdapter>();
        mockStorage.OpenReadAsync(Arg.Any<string>(), Arg.Any<ObjectByteRange?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (throwStorageError)
                {
                    throw new InvalidOperationException("Simulated S3 outage.");
                }

                if (returnNullObject)
                {
                    return Task.FromResult<ObjectReadResult?>(null);
                }

                var stream = new SpyDisposableStream(pdfBytes);
                spyStreams.Add(stream);
                return Task.FromResult<ObjectReadResult?>(
                    new ObjectReadResult(stream, pdfBytes.Length, "application/pdf", "\"etag-doc-3c\"", 200));
            });
        mockStorage.GetPresignedReadUrl(Arg.Any<string>(), Arg.Any<TimeSpan?>())
            .Returns("https://vnpt-s3.gdata.com.vn/dofa/poc_lab/mock-doc-presigned.pdf");

        await using var factory = CreateFactory(conn, mockStorage);
        try
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");

            // 1. Metadata
            var metaResp = await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/meta");
            Assert.Equal(HttpStatusCode.OK, metaResp.StatusCode);
            var metaBody = await metaResp.Content.ReadAsStringAsync();
            Assert.Contains("\"contentType\":\"application/pdf\"", metaBody);
            Assert.Contains($"\"canonicalSizeBytes\":{pdfBytes.Length}", metaBody);
            using var metaJson = JsonDocument.Parse(metaBody);
            var expectedETag = metaJson.RootElement.GetProperty("eTag").GetString();
            Assert.False(string.IsNullOrWhiteSpace(expectedETag));

            // 2. HEAD ignores Range and does NOT call OpenReadAsync
            using (var headReq = new HttpRequestMessage(HttpMethod.Head, $"/resourcelab/documents/{docAttachmentId}/content"))
            {
                headReq.Headers.Range = new RangeHeaderValue(0, 100);
                using var headResp = await client.SendAsync(headReq);
                Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
                Assert.Equal("application/pdf", headResp.Content.Headers.ContentType?.MediaType);
                Assert.Equal(pdfBytes.Length, headResp.Content.Headers.ContentLength);
                Assert.Contains("bytes", headResp.Headers.AcceptRanges);
                Assert.Equal("nosniff", headResp.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.Equal(expectedETag, headResp.Headers.ETag?.ToString());
            }
            await mockStorage.DidNotReceiveWithAnyArgs().OpenReadAsync(default!, default, default);

            // 3. GET inline
            using (var getResp = await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content"))
            {
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                Assert.Equal("application/pdf", getResp.Content.Headers.ContentType?.MediaType);
                Assert.Equal("inline", getResp.Content.Headers.ContentDisposition?.DispositionType);
                Assert.Equal("nosniff", getResp.Headers.GetValues("X-Content-Type-Options").Single());
                Assert.True(getResp.Headers.CacheControl?.Private);
                Assert.Equal(TimeSpan.FromSeconds(300), getResp.Headers.CacheControl?.MaxAge);
                Assert.Equal(expectedETag, getResp.Headers.ETag?.ToString());
                Assert.NotEqual("\"etag-doc-3c\"", getResp.Headers.ETag?.ToString());
                Assert.Equal(pdfBytes, await getResp.Content.ReadAsByteArrayAsync());
            }
            Assert.Single(spyStreams);
            Assert.True(spyStreams[0].WasDisposed);

            // 4. GET ?disposition=attachment with sanitized filename
            using (var dlResp = await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content?disposition=attachment"))
            {
                Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
                Assert.Equal("attachment", dlResp.Content.Headers.ContentDisposition?.DispositionType);
                var cdRaw = dlResp.Content.Headers.GetValues("Content-Disposition").Single();
                Assert.DoesNotContain("\r", cdRaw);
                Assert.DoesNotContain("\n", cdRaw);
            }

            // 5. Presigned URL uses Cache-Control: no-store
            using (var preResp = await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content?mode=presigned"))
            {
                Assert.Equal(HttpStatusCode.OK, preResp.StatusCode);
                Assert.True(preResp.Headers.CacheControl?.NoStore);
                var body = await preResp.Content.ReadAsStringAsync();
                Assert.Contains("mock-doc-presigned.pdf", body);
            }

            // 6. Missing S3 object -> 404; storage failure -> 502
            returnNullObject = true;
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content")).StatusCode);
            returnNullObject = false;

            throwStorageError = true;
            Assert.Equal(HttpStatusCode.BadGateway, (await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content")).StatusCode);
        }
        finally
        {
            await CleanupAttachmentsAsync(docAttachmentId);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DocumentDelivery_HttpRangeSemantics_VerifiesBytesContentRangeAnd416_3C_I3()
    {
        var conn = GetSqlConnectionString();
        await using var seedDb = CreateDbContext();
        await seedDb.Database.MigrateAsync();

        var pdfBytes = BuildDeterministicPdfBytes(4096);
        var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(seedDb, TimeProvider.System);
        var docAttachmentId = await SeedReadyDocumentAsync(registry, registryObjectRegistry, "LAB00001", "range-test.pdf", pdfBytes.Length);

        var mockStorage = Substitute.For<IObjectStorageAdapter>();
        mockStorage.OpenReadAsync(Arg.Any<string>(), Arg.Any<ObjectByteRange?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var range = callInfo.ArgAt<ObjectByteRange?>(1);
                if (range is null)
                {
                    return Task.FromResult<ObjectReadResult?>(
                        new ObjectReadResult(new MemoryStream(pdfBytes), pdfBytes.Length, "application/pdf", "\"etag-range\"", 200));
                }

                var sliceLen = (int)(range.To - range.From + 1);
                var slice = pdfBytes.AsSpan((int)range.From, sliceLen).ToArray();
                return Task.FromResult<ObjectReadResult?>(
                    new ObjectReadResult(new MemoryStream(slice), sliceLen, "application/pdf", "\"etag-range\"", 206));
            });

        await using var factory = CreateFactory(conn, mockStorage);
        try
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");

            using var metaJson = JsonDocument.Parse(await (await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/meta")).Content.ReadAsStringAsync());
            var expectedETag = metaJson.RootElement.GetProperty("eTag").GetString();

            // 1. Bounded range bytes=0-1023 -> 206
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{docAttachmentId}/content"))
            {
                req.Headers.Range = new RangeHeaderValue(0, 1023);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(1024, resp.Content.Headers.ContentLength);
                Assert.Equal("bytes 0-1023/4096", resp.Content.Headers.ContentRange?.ToString());
                Assert.Equal(expectedETag, resp.Headers.ETag?.ToString());
                Assert.NotEqual("\"etag-range\"", resp.Headers.ETag?.ToString());
                Assert.Equal(pdfBytes[..1024], await resp.Content.ReadAsByteArrayAsync());
            }

            // 2. Suffix range bytes=-512 -> 206
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{docAttachmentId}/content"))
            {
                req.Headers.Range = new RangeHeaderValue(null, 512);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(512, resp.Content.Headers.ContentLength);
                Assert.Equal("bytes 3584-4095/4096", resp.Content.Headers.ContentRange?.ToString());
                Assert.Equal(pdfBytes[^512..], await resp.Content.ReadAsByteArrayAsync());
            }

            // 3. Range + If-Range -> 200 full bytes fallback
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{docAttachmentId}/content"))
            {
                req.Headers.Range = new RangeHeaderValue(0, 511);
                req.Headers.TryAddWithoutValidation("If-Range", "\"etag-range\"");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal(4096, resp.Content.Headers.ContentLength);
                Assert.Equal(pdfBytes, await resp.Content.ReadAsByteArrayAsync());
            }

            // 4. Multi-range -> 200 full bytes fallback
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{docAttachmentId}/content"))
            {
                req.Headers.TryAddWithoutValidation("Range", "bytes=0-10, 20-30");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal(pdfBytes, await resp.Content.ReadAsByteArrayAsync());
            }

            // 5. Out-of-bounds range -> 416 with 0 S3 calls
            mockStorage.ClearReceivedCalls();
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{docAttachmentId}/content"))
            {
                req.Headers.Range = new RangeHeaderValue(99999999, null);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, resp.StatusCode);
                Assert.Equal("bytes */4096", resp.Content.Headers.ContentRange?.ToString());
            }
            await mockStorage.DidNotReceiveWithAnyArgs().OpenReadAsync(default!, default, default);
        }
        finally
        {
            await CleanupAttachmentsAsync(docAttachmentId);
        }
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task DocumentDelivery_StorageLengthMismatch_DisposesStreamReturns502WithoutSuccessHeaders_REV_3C_02()
    {
        var conn = GetSqlConnectionString();
        await using var seedDb = CreateDbContext();
        await seedDb.Database.MigrateAsync();

        var registry = new ResourceRegistryService(seedDb, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(seedDb, TimeProvider.System);
        var docAttachmentId = await SeedReadyDocumentAsync(registry, registryObjectRegistry, "LAB00001", "mismatch.pdf", 4096);

        var spyStreams = new List<SpyDisposableStream>();
        var mockStorage = Substitute.For<IObjectStorageAdapter>();
        mockStorage.OpenReadAsync(Arg.Any<string>(), Arg.Any<ObjectByteRange?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var range = callInfo.ArgAt<ObjectByteRange?>(1);
                var wrongBytes = range is null ? new byte[1234] : new byte[512];
                var stream = new SpyDisposableStream(wrongBytes);
                spyStreams.Add(stream);
                return Task.FromResult<ObjectReadResult?>(
                    new ObjectReadResult(stream, wrongBytes.Length, "application/pdf", "\"etag-wrong\"", range is null ? 200 : 206));
            });

        await using var factory = CreateFactory(conn, mockStorage);
        try
        {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");

            // 1. Full GET mismatch
            using (var fullResp = await client.GetAsync($"/resourcelab/documents/{docAttachmentId}/content"))
            {
                Assert.Equal(HttpStatusCode.BadGateway, fullResp.StatusCode);
                Assert.Null(fullResp.Headers.ETag);
                Assert.Null(fullResp.Headers.CacheControl);
                Assert.Empty(fullResp.Headers.AcceptRanges);
                Assert.Null(fullResp.Content.Headers.ContentDisposition);
                Assert.Null(fullResp.Content.Headers.ContentRange);
            }

            // 2. Partial GET mismatch
            using (var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{docAttachmentId}/content"))
            {
                rangeReq.Headers.Range = new RangeHeaderValue(0, 1023);
                using var rangeResp = await client.SendAsync(rangeReq);
                Assert.Equal(HttpStatusCode.BadGateway, rangeResp.StatusCode);
                Assert.Null(rangeResp.Headers.ETag);
                Assert.Null(rangeResp.Headers.CacheControl);
                Assert.Empty(rangeResp.Headers.AcceptRanges);
                Assert.Null(rangeResp.Content.Headers.ContentDisposition);
                Assert.Null(rangeResp.Content.Headers.ContentRange);
            }

            Assert.Equal(2, spyStreams.Count);
            Assert.All(spyStreams, s => Assert.True(s.WasDisposed));
        }
        finally
        {
            await CleanupAttachmentsAsync(docAttachmentId);
        }
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_PDF_TOOL_TESTS", "RUN_S3_E2E_TESTS")]
    public async Task DocumentDelivery_RealVnptS3_Doc02_HeadBoundedAndSuffixRange_ExactCleanup_3C_I4()
    {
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
            throw new InvalidOperationException("VNPT S3 AccessKey/SecretKey must be configured to run 3C-I4.");
        }

        var optsWrapper = Microsoft.Extensions.Options.Options.Create(s3Options);
        var guard = new ObjectStorageBoundaryGuard(optsWrapper);
        var adapter = new S3ObjectStorageAdapter(optsWrapper, guard);

        var tempWorkspace = Path.Combine(Path.GetTempPath(), $"resourcelab-3c-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        var scope = "DOC-3C-" + Guid.NewGuid().ToString("N")[..8];
        var uploadedKeys = new List<string>();
        Guid? createdAttachmentId = null;

        try
        {
            await using var seedDb = CreateDbContext();
            await seedDb.Database.MigrateAsync();

            var workspace = new LocalWorkspaceManager(tempWorkspace);
            var cleanScanner = Substitute.For<IMalwareScanner>();
            cleanScanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean, Detail: "mock: OK")));

            var ingestService = new UploadIngestService(
                workspace,
                new FileSignatureInspector(),
                cleanScanner,
                Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions { RootPath = tempWorkspace }));

            var docOpts = new DocumentProcessingOptions
            {
                QpdfExecutablePath = ResolveQpdfPath(),
                GhostscriptExecutablePath = ResolveGsPath()
            };
            using var processor = new PdfDocumentProcessor(Microsoft.Extensions.Options.Options.Create(docOpts));

            var uploadPipeline = new DocumentUploadPipelineService(
                ingestService,
                workspace,
                new ResourceRegistryService(seedDb, TimeProvider.System),
                new ResourceObjectRegistryService(seedDb, TimeProvider.System),
                processor,
                new ObjectKeyBuilder(guard),
                adapter,
                Microsoft.Extensions.Options.Options.Create(docOpts),
                NullLogger<DocumentUploadPipelineService>.Instance);

            var doc02Path = Path.Combine(ResolveSlice03DatasetDir(), "doc02.pdf");
            var doc02Bytes = await File.ReadAllBytesAsync(doc02Path);
            await using var ms = new MemoryStream(doc02Bytes);

            var uploadResult = await uploadPipeline.UploadAsync(new DocumentUploadRequest(
                Content: ms,
                FileName: "doc02.pdf",
                OwnerModule: "mxh",
                OwnerScope: scope,
                ContextId: "doc-3c-i4",
                ContextUnit: "LAB00001"));

            Assert.Equal(DocumentUploadOutcome.PublishedNew, uploadResult.Outcome);
            Assert.NotNull(uploadResult.AttachmentId);
            Assert.NotNull(uploadResult.CanonicalObject);

            createdAttachmentId = uploadResult.AttachmentId;
            var canonicalKey = uploadResult.CanonicalObject!.ObjectKey;
            uploadedKeys.Add(canonicalKey);
            Assert.StartsWith($"poc_lab/mxh/{scope}/documents/{uploadResult.ResourceId:N}/final.pdf", canonicalKey, StringComparison.Ordinal);

            // Download full canonical bytes directly from S3 to verify exact byte slices returned by proxy endpoint.
            byte[] canonicalBytes;
            await using (var fullRead = await adapter.OpenReadAsync(canonicalKey))
            {
                Assert.NotNull(fullRead);
                using var copyMs = new MemoryStream();
                await fullRead!.Content.CopyToAsync(copyMs);
                canonicalBytes = copyMs.ToArray();
            }
            Assert.Equal(uploadResult.CanonicalObject.SizeBytes, canonicalBytes.LongLength);

            await using var factory = CreateFactory(GetSqlConnectionString(), adapter);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "member@demo.local");

            // 1. HEAD
            using (var headResp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/resourcelab/documents/{createdAttachmentId}/content")))
            {
                Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
                Assert.Equal(canonicalBytes.LongLength, headResp.Content.Headers.ContentLength);
                Assert.Contains("bytes", headResp.Headers.AcceptRanges);
            }

            // 2. Bounded range bytes=0-4095
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{createdAttachmentId}/content"))
            {
                req.Headers.Range = new RangeHeaderValue(0, 4095);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(4096, resp.Content.Headers.ContentLength);
                Assert.Equal($"bytes 0-4095/{canonicalBytes.LongLength}", resp.Content.Headers.ContentRange?.ToString());
                Assert.Equal(canonicalBytes[..4096], await resp.Content.ReadAsByteArrayAsync());
            }

            // 3. Suffix range bytes=-1024
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"/resourcelab/documents/{createdAttachmentId}/content"))
            {
                req.Headers.Range = new RangeHeaderValue(null, 1024);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
                Assert.Equal(1024, resp.Content.Headers.ContentLength);
                Assert.Equal($"bytes {canonicalBytes.LongLength - 1024}-{canonicalBytes.LongLength - 1}/{canonicalBytes.LongLength}", resp.Content.Headers.ContentRange?.ToString());
                Assert.Equal(canonicalBytes[^1024..], await resp.Content.ReadAsByteArrayAsync());
            }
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

            if (Directory.Exists(tempWorkspace))
            {
                try { Directory.Delete(tempWorkspace, recursive: true); } catch { }
            }
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(string conn, IObjectStorageAdapter storage) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
                services.AddSingleton(storage);
                services.AddAuthentication(opts =>
                {
                    opts.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    opts.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        });

    private static async Task<Guid> SeedReadyDocumentAsync(
        ResourceRegistryService registry,
        ResourceObjectRegistryService registryObjectRegistry,
        string unit,
        string fileName,
        long sizeBytes)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
        var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", unit, ResourceObjectType.Documents, hash, sizeBytes,
            DocumentProcessingOptions.LosslessProfileId, "1", "post-3c", unit, fileName));

        var key = $"poc_lab/mxh/{unit}/documents/{reserve.ResourceId:N}/final.pdf";
        var outHash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
        await registryObjectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [
            new ExpectedResourceObject(key, "canonical", "application/pdf", true)
        ]);
        await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, key, sizeBytes, outHash);
        await registryObjectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, key);
        return await registry.MarkReadyAsync(reserve.ResourceId, "post-3c", unit, fileName, expectedRequiredCount: 1);
    }

    private static async Task<Guid> SeedReadyImageAsync(
        ResourceRegistryService registry,
        ResourceObjectRegistryService registryObjectRegistry,
        string unit,
        string fileName)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
        var reserve = await registry.ReserveOrReuseAsync(new ReserveResourceRequest(
            "mxh", unit, ResourceObjectType.Images, hash, 1024, "image-webp", "1", "post-3c-img", unit, fileName));

        var feedKey = $"poc_lab/mxh/{unit}/images/{reserve.ResourceId:N}/feed.webp";
        var outHash = Convert.ToHexStringLower(SHA256.HashData("webp"u8.ToArray()));
        await registryObjectRegistry.RecordExpectedObjectsAsync(reserve.ResourceId, [
            new ExpectedResourceObject(feedKey, "feed", "image/webp", true, ImageRoleFlags.Thumbnail | ImageRoleFlags.Feed | ImageRoleFlags.Full, 320, 240)
        ]);
        await registryObjectRegistry.MarkObjectStoredAsync(reserve.ResourceId, feedKey, 10, outHash);
        await registryObjectRegistry.MarkObjectVerifiedAsync(reserve.ResourceId, feedKey);
        return await registry.MarkReadyAsync(reserve.ResourceId, "post-3c-img", unit, fileName, expectedRequiredCount: 1);
    }

    private static async Task CleanupAttachmentsAsync(params Guid[] attachmentIds)
    {
        await using var db = CreateDbContext();
        var resourceIds = await db.Attachments
            .Where(a => attachmentIds.Contains(a.Id))
            .Select(a => a.ResourceId)
            .Distinct()
            .ToListAsync();

        if (resourceIds.Count > 0)
        {
            await db.Attachments.Where(a => resourceIds.Contains(a.ResourceId)).ExecuteDeleteAsync();
            await db.ResourceObjects.Where(o => resourceIds.Contains(o.ResourceId)).ExecuteDeleteAsync();
            await db.Resources.Where(r => resourceIds.Contains(r.Id)).ExecuteDeleteAsync();
        }
    }

    private static byte[] BuildDeterministicPdfBytes(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }
        return bytes;
    }

    private static string ResolveSlice03DatasetDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "test-assets", "slice03");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate test-assets/slice03.");
    }

    private static string ResolveQpdfPath() =>
        Environment.GetEnvironmentVariable("QPDF_PATH")
        ?? (File.Exists(@"C:\Program Files\qpdf\bin\qpdf.exe") ? @"C:\Program Files\qpdf\bin\qpdf.exe" : "qpdf");

    private static string ResolveGsPath() =>
        Environment.GetEnvironmentVariable("GS_PATH")
        ?? (File.Exists(@"C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe") ? @"C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe" : "gswin64c");

    private sealed class SpyDisposableStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public bool WasDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            WasDisposed = true;
            return base.DisposeAsync();
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(header) || !header.StartsWith($"{SchemeName} ", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var user = header[$"{SchemeName} ".Length..].Trim();
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
