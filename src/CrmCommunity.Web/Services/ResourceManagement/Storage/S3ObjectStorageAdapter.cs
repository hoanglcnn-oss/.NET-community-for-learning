using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.ResourceManagement.Storage;

public sealed class S3ObjectStorageAdapter : IObjectStorageAdapter, IDisposable
{
    private readonly ObjectStorageOptions _options;
    private readonly ObjectStorageBoundaryGuard _guard;
    private readonly Lazy<IAmazonS3> _client;
    private readonly bool _ownsClient;

    public S3ObjectStorageAdapter(IOptions<ObjectStorageOptions> options, ObjectStorageBoundaryGuard guard)
    {
        _options = options.Value;
        _guard = guard;
        _ownsClient = true;
        _client = new Lazy<IAmazonS3>(() =>
        {
            _options.ValidateConfig();
            _options.ValidateCredentials();

            var s3Config = new AmazonS3Config
            {
                ServiceURL = _options.ServiceUrl,
                ForcePathStyle = _options.ForcePathStyle,
                AuthenticationRegion = _options.Region
            };

            var credentials = new BasicAWSCredentials(_options.AccessKey, _options.SecretKey);
            return new AmazonS3Client(credentials, s3Config);
        });
    }

    internal S3ObjectStorageAdapter(IAmazonS3 client, ObjectStorageOptions options, ObjectStorageBoundaryGuard guard)
    {
        _options = options;
        _guard = guard;
        _ownsClient = false;
        _client = new Lazy<IAmazonS3>(() => client);
    }

    public async Task<ObjectPutResult> PutObjectAsync(
        string key,
        Stream content,
        string contentType,
        CancellationToken ct = default)
    {
        _guard.EnsureWriteAllowed(key);

        if (string.IsNullOrWhiteSpace(contentType))
        {
            throw new ArgumentException("contentType is required.", nameof(contentType));
        }

        var response = await _client.Value.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _options.BucketName,
            Key = key,
            InputStream = content,
            ContentType = contentType,
            AutoCloseStream = false
        }, ct);

        return new ObjectPutResult(key, response.ETag);
    }

    public async Task<ObjectHeadResult?> HeadObjectAsync(string key, CancellationToken ct = default)
    {
        _guard.EnsureKeyInBoundary(key);

        try
        {
            var meta = await _client.Value.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = _options.BucketName,
                Key = key
            }, ct);

            return new ObjectHeadResult(key, meta.ContentLength, meta.Headers.ContentType, meta.ETag);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<ObjectReadResult?> OpenReadAsync(
        string key,
        ObjectByteRange? range = null,
        CancellationToken ct = default)
    {
        _guard.EnsureKeyInBoundary(key);

        if (range is not null && (range.From < 0 || range.To < range.From))
        {
            throw new ArgumentOutOfRangeException(nameof(range), "Invalid byte range.");
        }

        try
        {
            var request = new GetObjectRequest
            {
                BucketName = _options.BucketName,
                Key = key
            };

            if (range is not null)
            {
                request.ByteRange = new ByteRange(range.From, range.To);
            }

            var response = await _client.Value.GetObjectAsync(request, ct);
            return new ObjectReadResult(
                response.ResponseStream,
                response.ContentLength,
                response.Headers.ContentType,
                response.ETag,
                (int)response.HttpStatusCode,
                response,
                response.ContentRange);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public string GetPresignedReadUrl(string key, TimeSpan? expiresIn = null)
    {
        _guard.EnsureKeyInBoundary(key);

        var ttl = expiresIn ?? TimeSpan.FromSeconds(_options.DefaultPresignedExpirySeconds);
        if (ttl.TotalSeconds < 5 || ttl.TotalSeconds > 3600)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresIn), "Presigned URL expiry must be between 5s and 3600s.");
        }

        return _client.Value.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = _options.BucketName,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(ttl)
        });
    }

    public async Task<ObjectDeleteResult> DeleteObjectAsync(string key, CancellationToken ct = default)
    {
        _guard.EnsureDeleteAllowed(key);

        var response = await _client.Value.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = _options.BucketName,
            Key = key
        }, ct);

        return new ObjectDeleteResult(key, (int)response.HttpStatusCode, response.DeleteMarker);
    }

    public async Task<IReadOnlyList<string>> ListKeysAsync(
        string? subPrefix = null,
        int maxKeys = 100,
        CancellationToken ct = default)
    {
        if (maxKeys < 1 || maxKeys > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKeys), "maxKeys must be between 1 and 1000.");
        }

        var effectivePrefix = ResolveEffectiveListPrefix(subPrefix);

        var response = await _client.Value.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = _options.BucketName,
            Prefix = effectivePrefix,
            MaxKeys = maxKeys
        }, ct);

        var keys = response.S3Objects?.Select(o => o.Key).ToList() ?? [];
        foreach (var k in keys)
        {
            EnsureReturnedKeyInPrefixes(k, effectivePrefix);
        }

        return keys;
    }

    public async Task<StorageObjectPage> ListObjectsPageAsync(
        string? subPrefix = null,
        int pageSize = 1000,
        string? continuationToken = null,
        CancellationToken ct = default)
    {
        if (pageSize < 1 || pageSize > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be between 1 and 1000.");
        }

        var effectivePrefix = ResolveEffectiveListPrefix(subPrefix);

        var response = await _client.Value.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = _options.BucketName,
            Prefix = effectivePrefix,
            MaxKeys = pageSize,
            ContinuationToken = string.IsNullOrWhiteSpace(continuationToken) ? null : continuationToken
        }, ct);

        var s3Objects = response.S3Objects ?? [];
        var items = new List<StorageObjectSummary>(s3Objects.Count);

        foreach (var obj in s3Objects)
        {
            EnsureReturnedKeyInPrefixes(obj.Key, effectivePrefix);

            var lastModified = obj.LastModified.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(obj.LastModified.Value, DateTimeKind.Utc))
                : DateTimeOffset.MinValue;

            items.Add(new StorageObjectSummary(
                obj.Key,
                obj.Size ?? 0,
                lastModified,
                obj.ETag));
        }

        return new StorageObjectPage(items, response.NextContinuationToken, response.IsTruncated == true);
    }

    public async Task<StorageObjectListResult> ListAllObjectsAsync(
        string? subPrefix = null,
        int pageSize = 1000,
        int maxObjects = 10_000,
        CancellationToken ct = default)
    {
        if (pageSize < 1 || pageSize > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be between 1 and 1000.");
        }

        if (maxObjects < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxObjects), "maxObjects must be at least 1.");
        }

        var effectivePrefix = ResolveEffectiveListPrefix(subPrefix);
        var accumulated = new List<StorageObjectSummary>();
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        var pagesFetched = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await ListObjectsPageAsync(subPrefix, pageSize, token, ct);
            pagesFetched++;

            foreach (var item in page.Objects)
            {
                if (accumulated.Count >= maxObjects)
                {
                    return new StorageObjectListResult(accumulated, IsTruncated: true, pagesFetched, effectivePrefix);
                }

                accumulated.Add(item);
            }

            if (!page.IsTruncated)
            {
                return new StorageObjectListResult(accumulated, IsTruncated: false, pagesFetched, effectivePrefix);
            }

            if (accumulated.Count >= maxObjects)
            {
                return new StorageObjectListResult(accumulated, IsTruncated: true, pagesFetched, effectivePrefix);
            }

            if (string.IsNullOrWhiteSpace(page.NextContinuationToken) || !seenTokens.Add(page.NextContinuationToken))
            {
                throw new InvalidOperationException(
                    "Storage pagination returned a missing or repeated continuation token.");
            }

            token = page.NextContinuationToken;
        }
    }

    private string ResolveEffectiveListPrefix(string? subPrefix)
    {
        if (string.IsNullOrEmpty(subPrefix))
        {
            return _guard.EnsureListPrefix(_guard.BasePrefix);
        }

        if (subPrefix.StartsWith('/'))
        {
            throw new ArgumentException("subPrefix must not start with '/'.", nameof(subPrefix));
        }

        return _guard.EnsureListPrefix(_guard.BasePrefix + subPrefix);
    }

    private void EnsureReturnedKeyInPrefixes(string key, string effectivePrefix)
    {
        if (string.IsNullOrWhiteSpace(key) ||
            !key.StartsWith(_guard.BasePrefix, StringComparison.Ordinal) ||
            !key.StartsWith(effectivePrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Storage provider returned out-of-bounds key '{key}' outside BasePrefix '{_guard.BasePrefix}' / '{effectivePrefix}'.");
        }
    }

    public void Dispose()
    {
        if (_ownsClient && _client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }
}
