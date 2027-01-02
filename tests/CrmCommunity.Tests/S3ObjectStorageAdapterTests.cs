using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CrmCommunity.Tests;

public class S3ObjectStorageAdapterTests
{
    private static ObjectStorageOptions CreateOptions(bool writeEnabled = false, bool deleteEnabled = false) => new()
    {
        ServiceUrl = "https://vnpt-s3.gdata.com.vn",
        BucketName = "dofa",
        Region = "auto",
        ForcePathStyle = true,
        BasePrefix = "poc_lab/",
        WriteEnabled = writeEnabled,
        DeleteEnabled = deleteEnabled,
        DefaultPresignedExpirySeconds = 120,
        AccessKey = "test-ak",
        SecretKey = "test-sk"
    };

    [Fact]
    public async Task PutObjectAsync_BlockedWhenWriteDisabled_DoesNotCallS3()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var opts = CreateOptions(writeEnabled: false);
        var adapter = new S3ObjectStorageAdapter(s3, opts, new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: false));

        await using var ms = new MemoryStream("hello"u8.ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.PutObjectAsync("poc_lab/mxh/LAB00001/images/1/a.webp", ms, "image/webp"));

        await s3.DidNotReceiveWithAnyArgs().PutObjectAsync(default!, default);
    }

    [Fact]
    public async Task PutObjectAsync_SucceedsWhenWriteEnabled_PassesExpectedMetadata()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(new PutObjectResponse { ETag = "\"etag-123\"" });

        var opts = CreateOptions(writeEnabled: true);
        var adapter = new S3ObjectStorageAdapter(s3, opts, new ObjectStorageBoundaryGuard("poc_lab/", writeEnabled: true));

        await using var ms = new MemoryStream("hello"u8.ToArray());
        var result = await adapter.PutObjectAsync("poc_lab/mxh/LAB00001/images/1/a.webp", ms, "image/webp");

        Assert.Equal("poc_lab/mxh/LAB00001/images/1/a.webp", result.Key);
        Assert.Equal("\"etag-123\"", result.ETag);
        await s3.Received(1).PutObjectAsync(
            Arg.Is<PutObjectRequest>(r =>
                r.BucketName == "dofa" &&
                r.Key == "poc_lab/mxh/LAB00001/images/1/a.webp" &&
                r.ContentType == "image/webp"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HeadObjectAsync_ReturnsNullOn404_RethrowsOn403()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var opts = CreateOptions();
        var adapter = new S3ObjectStorageAdapter(s3, opts, new ObjectStorageBoundaryGuard("poc_lab/"));

        s3.GetObjectMetadataAsync(Arg.Is<GetObjectMetadataRequest>(r => r.Key == "poc_lab/missing.txt"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("Not Found") { StatusCode = HttpStatusCode.NotFound });

        s3.GetObjectMetadataAsync(Arg.Is<GetObjectMetadataRequest>(r => r.Key == "poc_lab/forbidden.txt"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("Forbidden") { StatusCode = HttpStatusCode.Forbidden });

        Assert.Null(await adapter.HeadObjectAsync("poc_lab/missing.txt"));
        await Assert.ThrowsAsync<AmazonS3Exception>(() => adapter.HeadObjectAsync("poc_lab/forbidden.txt"));
    }

    [Fact]
    public async Task OpenReadAsync_PassesByteRange_AndReturnsNullOn404()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var opts = CreateOptions();
        var adapter = new S3ObjectStorageAdapter(s3, opts, new ObjectStorageBoundaryGuard("poc_lab/"));

        var resp = new GetObjectResponse
        {
            HttpStatusCode = HttpStatusCode.PartialContent,
            ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes("abc"))
        };
        s3.GetObjectAsync(Arg.Is<GetObjectRequest>(r => r.Key == "poc_lab/doc.pdf"), Arg.Any<CancellationToken>())
            .Returns(resp);

        s3.GetObjectAsync(Arg.Is<GetObjectRequest>(r => r.Key == "poc_lab/none.pdf"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonS3Exception("Not Found") { StatusCode = HttpStatusCode.NotFound });

        await using var read = await adapter.OpenReadAsync("poc_lab/doc.pdf", new ObjectByteRange(0, 2));
        Assert.NotNull(read);
        Assert.Equal(206, read.StatusCode);

        await s3.Received(1).GetObjectAsync(
            Arg.Is<GetObjectRequest>(r => r.ByteRange != null && r.ByteRange.Start == 0 && r.ByteRange.End == 2),
            Arg.Any<CancellationToken>());

        Assert.Null(await adapter.OpenReadAsync("poc_lab/none.pdf"));
    }

    [Fact]
    public async Task DeleteObjectAsync_BlockedWhenDeleteDisabled_ReturnsMarkerWhenEnabled()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var disabledAdapter = new S3ObjectStorageAdapter(
            s3,
            CreateOptions(deleteEnabled: false),
            new ObjectStorageBoundaryGuard("poc_lab/", deleteEnabled: false));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            disabledAdapter.DeleteObjectAsync("poc_lab/a.txt"));
        await s3.DidNotReceiveWithAnyArgs().DeleteObjectAsync(default!, default);

        s3.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent, DeleteMarker = "true" });

        var enabledAdapter = new S3ObjectStorageAdapter(
            s3,
            CreateOptions(deleteEnabled: true),
            new ObjectStorageBoundaryGuard("poc_lab/", deleteEnabled: true));

        var del = await enabledAdapter.DeleteObjectAsync("poc_lab/a.txt");
        Assert.Equal(204, del.StatusCode);
        Assert.Equal("true", del.DeleteMarker);
    }

    [Fact]
    public async Task ListKeysAsync_EnforcesBasePrefix_AndRejectsOutOfBoundsResponse()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var adapter = new S3ObjectStorageAdapter(s3, CreateOptions(), new ObjectStorageBoundaryGuard("poc_lab/"));

        s3.ListObjectsV2Async(Arg.Is<ListObjectsV2Request>(r => r.Prefix == "poc_lab/mxh/"), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "poc_lab/mxh/a.txt" }]
            });

        var keys = await adapter.ListKeysAsync("mxh/");
        Assert.Single(keys);
        Assert.Equal("poc_lab/mxh/a.txt", keys[0]);

        await Assert.ThrowsAsync<ArgumentException>(() => adapter.ListKeysAsync("/mxh/"));
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.ListKeysAsync("../mxh/"));

        s3.ListObjectsV2Async(Arg.Is<ListObjectsV2Request>(r => r.Prefix == "poc_lab/"), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "mxh/DV00003/images/x.png" }]
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ListKeysAsync());
    }

    [Fact]
    public void GetPresignedReadUrl_ValidatesBoundaryAndTtl()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.GetPreSignedURL(Arg.Any<GetPreSignedUrlRequest>()).Returns("https://vnpt-s3.gdata.com.vn/dofa/poc_lab/a.txt?sig=1");

        var adapter = new S3ObjectStorageAdapter(s3, CreateOptions(), new ObjectStorageBoundaryGuard("poc_lab/"));

        var url = adapter.GetPresignedReadUrl("poc_lab/a.txt", TimeSpan.FromSeconds(60));
        Assert.StartsWith("https://", url);

        Assert.Throws<InvalidOperationException>(() => adapter.GetPresignedReadUrl("mxh/a.txt"));
        Assert.Throws<ArgumentOutOfRangeException>(() => adapter.GetPresignedReadUrl("poc_lab/a.txt", TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task ListAllObjectsAsync_PaginatesAcrossMultiplePages_AndValidatesMetadata()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var t1 = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 12, 17, 11, 0, 0, DateTimeKind.Utc);

        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "poc_lab/mxh/LAB00001/" && r.ContinuationToken == null),
                Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                IsTruncated = true,
                NextContinuationToken = "tok-2",
                S3Objects =
                [
                    new S3Object { Key = "poc_lab/mxh/LAB00001/a.webp", Size = 111, LastModified = t1, ETag = "\"e1\"" }
                ]
            });

        s3.ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(r => r.Prefix == "poc_lab/mxh/LAB00001/" && r.ContinuationToken == "tok-2"),
                Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                IsTruncated = false,
                NextContinuationToken = null,
                S3Objects =
                [
                    new S3Object { Key = "poc_lab/mxh/LAB00001/b.webp", Size = 222, LastModified = t2, ETag = "\"e2\"" }
                ]
            });

        var adapter = new S3ObjectStorageAdapter(s3, CreateOptions(), new ObjectStorageBoundaryGuard("poc_lab/"));
        var res = await adapter.ListAllObjectsAsync("mxh/LAB00001/", pageSize: 1, maxObjects: 100);

        Assert.False(res.IsTruncated);
        Assert.Equal(2, res.PagesFetched);
        Assert.Equal("poc_lab/mxh/LAB00001/", res.EffectivePrefix);
        Assert.Equal(2, res.Objects.Count);
        Assert.Equal(("poc_lab/mxh/LAB00001/a.webp", 111L, "\"e1\""), (res.Objects[0].Key, res.Objects[0].SizeBytes, res.Objects[0].ETag));
        Assert.Equal(new DateTimeOffset(t1), res.Objects[0].LastModifiedUtc);
        Assert.Equal(("poc_lab/mxh/LAB00001/b.webp", 222L, "\"e2\""), (res.Objects[1].Key, res.Objects[1].SizeBytes, res.Objects[1].ETag));
    }

    [Fact]
    public async Task ListAllObjectsAsync_RepeatedOrMissingContinuationToken_Throws()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                IsTruncated = true,
                NextContinuationToken = "tok-repeat",
                S3Objects = [new S3Object { Key = "poc_lab/a.webp", Size = 10 }]
            });

        var adapter = new S3ObjectStorageAdapter(s3, CreateOptions(), new ObjectStorageBoundaryGuard("poc_lab/"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.ListAllObjectsAsync(pageSize: 1, maxObjects: 100));

        var s3Missing = Substitute.For<IAmazonS3>();
        s3Missing.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                IsTruncated = true,
                NextContinuationToken = null,
                S3Objects = [new S3Object { Key = "poc_lab/a.webp", Size = 10 }]
            });

        var adapterMissing = new S3ObjectStorageAdapter(s3Missing, CreateOptions(), new ObjectStorageBoundaryGuard("poc_lab/"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapterMissing.ListAllObjectsAsync(pageSize: 1, maxObjects: 100));
    }

    [Fact]
    public async Task ListObjectsPageAsync_RejectsKeyOutsideBasePrefix_OrOutsideRequestedSubPrefix()
    {
        var s3 = Substitute.For<IAmazonS3>();
        var adapter = new S3ObjectStorageAdapter(s3, CreateOptions(), new ObjectStorageBoundaryGuard("poc_lab/"));

        s3.ListObjectsV2Async(Arg.Is<ListObjectsV2Request>(r => r.Prefix == "poc_lab/"), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "mxh/outside/secret.webp", Size = 10 }]
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ListObjectsPageAsync());

        // Inside BasePrefix ('poc_lab/') but outside requested subPrefix ('poc_lab/mxh/LAB00001/').
        s3.ListObjectsV2Async(Arg.Is<ListObjectsV2Request>(r => r.Prefix == "poc_lab/mxh/LAB00001/"), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "poc_lab/mxh/LAB00002/other.webp", Size = 10 }]
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ListObjectsPageAsync("mxh/LAB00001/"));
    }

    [Fact]
    public async Task ListAllObjectsAsync_TruncatesAtMaxObjects_ReportsIsTruncatedTrue()
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(new ListObjectsV2Response
            {
                IsTruncated = true,
                NextContinuationToken = "tok-2",
                S3Objects =
                [
                    new S3Object { Key = "poc_lab/1.webp", Size = 10 },
                    new S3Object { Key = "poc_lab/2.webp", Size = 20 },
                    new S3Object { Key = "poc_lab/3.webp", Size = 30 }
                ]
            });

        var adapter = new S3ObjectStorageAdapter(s3, CreateOptions(), new ObjectStorageBoundaryGuard("poc_lab/"));
        var res = await adapter.ListAllObjectsAsync(pageSize: 3, maxObjects: 2);

        Assert.True(res.IsTruncated);
        Assert.Equal(2, res.Objects.Count);
        Assert.Equal(1, res.PagesFetched);
    }
}
