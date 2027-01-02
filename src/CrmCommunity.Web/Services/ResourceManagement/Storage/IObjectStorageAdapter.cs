namespace CrmCommunity.Web.Services.ResourceManagement.Storage;

public sealed record ObjectPutResult(string Key, string? ETag);

public sealed record ObjectHeadResult(string Key, long ContentLength, string? ContentType, string? ETag);

public sealed record ObjectDeleteResult(string Key, int StatusCode, string? DeleteMarker);

public sealed record StorageObjectSummary(string Key, long SizeBytes, DateTimeOffset LastModifiedUtc, string? ETag);

public sealed record StorageObjectPage(IReadOnlyList<StorageObjectSummary> Objects, string? NextContinuationToken, bool IsTruncated);

public sealed record StorageObjectListResult(IReadOnlyList<StorageObjectSummary> Objects, bool IsTruncated, int PagesFetched, string EffectivePrefix);

public sealed record ObjectByteRange(long From, long To);

public sealed class ObjectReadResult : IDisposable, IAsyncDisposable
{
    private readonly IDisposable? _owner;

    public Stream Content { get; }
    public long ContentLength { get; }
    public string? ContentType { get; }
    public string? ETag { get; }
    public int StatusCode { get; }
    public string? ContentRange { get; }

    public ObjectReadResult(
        Stream content,
        long contentLength,
        string? contentType,
        string? etag,
        int statusCode,
        IDisposable? owner = null,
        string? contentRange = null)
    {
        Content = content;
        ContentLength = contentLength;
        ContentType = contentType;
        ETag = etag;
        StatusCode = statusCode;
        _owner = owner;
        ContentRange = contentRange;
    }

    public void Dispose()
    {
        Content.Dispose();
        _owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync();
        _owner?.Dispose();
    }
}

public interface IObjectStorageAdapter
{
    Task<ObjectPutResult> PutObjectAsync(string key, Stream content, string contentType, CancellationToken ct = default);
    Task<ObjectHeadResult?> HeadObjectAsync(string key, CancellationToken ct = default);
    Task<ObjectReadResult?> OpenReadAsync(string key, ObjectByteRange? range = null, CancellationToken ct = default);
    string GetPresignedReadUrl(string key, TimeSpan? expiresIn = null);
    Task<ObjectDeleteResult> DeleteObjectAsync(string key, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ListKeysAsync(string? subPrefix = null, int maxKeys = 100, CancellationToken ct = default);
    Task<StorageObjectPage> ListObjectsPageAsync(string? subPrefix = null, int pageSize = 1000, string? continuationToken = null, CancellationToken ct = default);
    Task<StorageObjectListResult> ListAllObjectsAsync(string? subPrefix = null, int pageSize = 1000, int maxObjects = 10_000, CancellationToken ct = default);
}
