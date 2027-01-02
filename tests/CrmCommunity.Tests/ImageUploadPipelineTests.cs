using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.Image;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SkiaSharp;

namespace CrmCommunity.Tests;

public sealed class ImageUploadPipelineTests : IDisposable
{
    private readonly string _workspaceRoot;

    public ImageUploadPipelineTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-2b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            Directory.Delete(_workspaceRoot, recursive: true);
        }
    }

    private static bool ShouldRunSql() =>
        string.Equals(Environment.GetEnvironmentVariable("RUN_SQL_TESTS"), "1", StringComparison.Ordinal);

    private static bool ShouldRunS3E2E() =>
        string.Equals(Environment.GetEnvironmentVariable("RUN_S3_E2E_TESTS"), "1", StringComparison.Ordinal);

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

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_HappyPath_RecordsExpectedBeforePut_VerifiesHead_CommitsReady_CleansWorkspace()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storedObjects = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal);
        var expectedObservedBeforeFirstPut = false;

        var storage = Substitute.For<IObjectStorageAdapter>();
        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                var stream = callInfo.ArgAt<Stream>(1);
                var contentType = callInfo.ArgAt<string>(2);

                if (storedObjects.Count == 0)
                {
                    await using var checkDb = CreateDbContext();
                    expectedObservedBeforeFirstPut = await checkDb.ResourceObjects
                        .AnyAsync(o => o.ObjectKey == key && o.Status == ResourceObjectStatus.Expected);
                }

                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                storedObjects[key] = (ms.ToArray(), contentType);
                return new ObjectPutResult(key, "\"etag-mock\"");
            });

        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                if (!storedObjects.TryGetValue(key, out var item))
                {
                    return Task.FromResult<ObjectHeadResult?>(null);
                }

                return Task.FromResult<ObjectHeadResult?>(
                    new ObjectHeadResult(key, item.Bytes.LongLength, item.ContentType, "\"etag-mock\""));
            });

        var pipeline = CreatePipeline(db, storage);
        var imageBytes = CreateSampleJpegBytes(1600, 1000);
        await using var inputStream = new MemoryStream(imageBytes);

        var scope = "LAB-" + Guid.NewGuid().ToString("N")[..8];
        var result = await pipeline.UploadAsync(new ImageUploadRequest(
            Content: inputStream,
            FileName: "happy.jpg",
            OwnerModule: "mxh",
            OwnerScope: scope,
            ContextId: "post-2b-1",
            ContextUnit: scope));

        Assert.Equal(ImageUploadOutcome.PublishedNew, result.Outcome);
        Assert.NotNull(result.ResourceId);
        Assert.NotNull(result.AttachmentId);
        Assert.Equal(3, result.Variants.Count);
        Assert.True(expectedObservedBeforeFirstPut, "Expected inventory must be persisted in SQL before the first S3 PUT.");

        await using var verifyDb = CreateDbContext();
        var resource = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
        Assert.Equal(ResourceStatus.Ready, resource.Status);

        var objects = await verifyDb.ResourceObjects
            .Where(o => o.ResourceId == result.ResourceId)
            .ToListAsync();
        Assert.Equal(3, objects.Count);
        Assert.All(objects, o => Assert.Equal(ResourceObjectStatus.Verified, o.Status));

        var attachment = await verifyDb.Attachments.SingleAsync(a => a.Id == result.AttachmentId);
        Assert.Equal(ResourceAttachmentStatus.Active, attachment.Status);

        AssertWorkspaceClean();
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_PartialS3Failure_MarksFailed_DoesNotCommitReady_PreservesInventory_CleansWorkspace_2B_I2()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var putCount = 0;
        var storedKeys = new Dictionary<string, (long Length, string ContentType)>(StringComparer.Ordinal);
        var storage = Substitute.For<IObjectStorageAdapter>();

        storage.PutObjectAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                putCount++;
                var key = callInfo.ArgAt<string>(0);
                var stream = callInfo.ArgAt<Stream>(1);
                var contentType = callInfo.ArgAt<string>(2);

                if (putCount == 2)
                {
                    throw new HttpRequestException("Simulated S3 transient PUT failure on 2nd variant.");
                }

                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                storedKeys[key] = (ms.Length, contentType);
                return new ObjectPutResult(key, "\"etag-1\"");
            });

        storage.HeadObjectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var key = callInfo.ArgAt<string>(0);
                return storedKeys.TryGetValue(key, out var item)
                    ? Task.FromResult<ObjectHeadResult?>(new ObjectHeadResult(key, item.Length, item.ContentType, "\"etag-1\""))
                    : Task.FromResult<ObjectHeadResult?>(null);
            });

        var pipeline = CreatePipeline(db, storage);
        var imageBytes = CreateSampleJpegBytes(1200, 800);
        await using var inputStream = new MemoryStream(imageBytes);

        var scope = "FAIL-" + Guid.NewGuid().ToString("N")[..8];
        var result = await pipeline.UploadAsync(new ImageUploadRequest(
            Content: inputStream,
            FileName: "partial-fail.jpg",
            OwnerModule: "mxh",
            OwnerScope: scope,
            ContextId: "post-2b-fail",
            ContextUnit: scope));

        Assert.Equal(ImageUploadOutcome.FailedStorageOrPublish, result.Outcome);
        Assert.NotNull(result.ResourceId);
        Assert.Null(result.AttachmentId);

        await using var verifyDb = CreateDbContext();
        var resource = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
        Assert.Equal(ResourceStatus.Failed, resource.Status);

        var attachmentCount = await verifyDb.Attachments.CountAsync(a => a.ResourceId == result.ResourceId);
        Assert.Equal(0, attachmentCount);

        var objects = await verifyDb.ResourceObjects
            .Where(o => o.ResourceId == result.ResourceId)
            .ToListAsync();
        Assert.Equal(3, objects.Count);
        Assert.Equal(1, objects.Count(o => o.Status == ResourceObjectStatus.Verified));
        Assert.Equal(2, objects.Count(o => o.Status == ResourceObjectStatus.Expected));

        AssertWorkspaceClean();
    }

    [EnvFact("RUN_SQL_TESTS")]
    public async Task UploadAsync_CorruptJpegHeader_MarksFailed_ZeroS3Calls_CleansWorkspace()
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var storage = Substitute.For<IObjectStorageAdapter>();
        var pipeline = CreatePipeline(db, storage);

        // Truncated JPEG: passes magic-byte FileSignatureInspector, fails SkiaImageProcessor decode.
        var validJpeg = CreateSampleJpegBytes(800, 600);
        var truncatedJpeg = validJpeg[..(validJpeg.Length / 3)];
        await using var inputStream = new MemoryStream(truncatedJpeg);

        var scope = "CORR-" + Guid.NewGuid().ToString("N")[..8];
        var result = await pipeline.UploadAsync(new ImageUploadRequest(
            Content: inputStream,
            FileName: "corrupt.jpg",
            OwnerModule: "mxh",
            OwnerScope: scope,
            ContextId: "post-2b-corrupt",
            ContextUnit: scope));

        Assert.Equal(ImageUploadOutcome.RejectedInvalidImage, result.Outcome);
        Assert.NotNull(result.ResourceId);

        await storage.DidNotReceiveWithAnyArgs()
            .PutObjectAsync(default!, default!, default!, default);

        await using var verifyDb = CreateDbContext();
        var resource = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
        Assert.Equal(ResourceStatus.Failed, resource.Status);

        AssertWorkspaceClean();
    }

    [EnvFact("RUN_SQL_TESTS", "RUN_S3_E2E_TESTS")]
    public async Task UploadAsync_RealVnptS3_EndToEnd_VerifiesSha256AndCleansUp_2B_I1()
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
            throw new InvalidOperationException("VNPT S3 AccessKey/SecretKey must be configured via User Secrets or environment variables to run 2B-I1.");
        }

        var optsWrapper = Microsoft.Extensions.Options.Options.Create(s3Options);
        var guard = new ObjectStorageBoundaryGuard(optsWrapper);
        var adapter = new S3ObjectStorageAdapter(optsWrapper, guard);

        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var pipeline = CreatePipeline(db, adapter, guard);
        var imageBytes = CreateSampleJpegBytes(1600, 1200);
        await using var inputStream = new MemoryStream(imageBytes);

        var scope = "LAB-" + Guid.NewGuid().ToString("N")[..8];
        var uploadedKeys = new List<string>();

        try
        {
            var result = await pipeline.UploadAsync(new ImageUploadRequest(
                Content: inputStream,
                FileName: "vnpt-e2e.jpg",
                OwnerModule: "mxh",
                OwnerScope: scope,
                ContextId: "post-s3-e2e",
                ContextUnit: scope));

            Assert.Equal(ImageUploadOutcome.PublishedNew, result.Outcome);
            Assert.NotNull(result.ResourceId);
            Assert.NotNull(result.AttachmentId);
            Assert.Equal(3, result.Variants.Count);

            uploadedKeys.AddRange(result.Variants.Select(v => v.ObjectKey));

            await using var verifyDb = CreateDbContext();
            var resource = await verifyDb.Resources.SingleAsync(r => r.Id == result.ResourceId);
            Assert.Equal(ResourceStatus.Ready, resource.Status);

            var dbObjects = await verifyDb.ResourceObjects
                .Where(o => o.ResourceId == result.ResourceId)
                .ToListAsync();
            Assert.Equal(3, dbObjects.Count);

            foreach (var variant in result.Variants)
            {
                Assert.StartsWith($"poc_lab/mxh/{scope}/images/", variant.ObjectKey, StringComparison.Ordinal);

                var head = await adapter.HeadObjectAsync(variant.ObjectKey);
                Assert.NotNull(head);
                Assert.Equal(variant.SizeBytes, head!.ContentLength);

                await using var read = await adapter.OpenReadAsync(variant.ObjectKey);
                Assert.NotNull(read);
                using var ms = new MemoryStream();
                await read!.Content.CopyToAsync(ms);
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(ms.ToArray()));
                Assert.Equal(variant.OutputHashSha256, actualSha);

                var dbObj = Assert.Single(dbObjects, o => o.ObjectKey == variant.ObjectKey);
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
    }

    private ImageUploadPipelineService CreatePipeline(
        ResourceLabDbContext db,
        IObjectStorageAdapter storage,
        ObjectStorageBoundaryGuard? guard = null)
    {
        var workspace = new LocalWorkspaceManager(_workspaceRoot);
        var signatureInspector = new FileSignatureInspector();
        var cleanScanner = Substitute.For<IMalwareScanner>();
        cleanScanner.ScanFileAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MalwareScanResult(MalwareScanVerdict.Clean, Detail: "mock: OK")));

        var workspaceOpts = Microsoft.Extensions.Options.Options.Create(new WorkspaceOptions { RootPath = _workspaceRoot });
        var ingestService = new UploadIngestService(workspace, signatureInspector, cleanScanner, workspaceOpts);

        var registry = new ResourceRegistryService(db, TimeProvider.System);
        var registryObjectRegistry = new ResourceObjectRegistryService(db, TimeProvider.System);
        var imageOpts = Microsoft.Extensions.Options.Options.Create(new ImageProcessingOptions());
        var processor = new SkiaImageProcessor(imageOpts);

        guard ??= new ObjectStorageBoundaryGuard(Microsoft.Extensions.Options.Options.Create(new ObjectStorageOptions
        {
            BasePrefix = "poc_lab/",
            WriteEnabled = true,
            DeleteEnabled = true
        }));
        var keyBuilder = new ObjectKeyBuilder(guard);

        return new ImageUploadPipelineService(
            ingestService,
            workspace,
            registry,
            registryObjectRegistry,
            processor,
            keyBuilder,
            storage,
            imageOpts,
            NullLogger<ImageUploadPipelineService>.Instance);
    }

    private void AssertWorkspaceClean()
    {
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "uploads")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_workspaceRoot, "processing")));
    }

    private static byte[] CreateSampleJpegBytes(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.DarkSlateBlue);
        using var paint = new SKPaint { Color = SKColors.Orange, Style = SKPaintStyle.Fill };
        canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 4f, paint);
        canvas.Flush();

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }
}
