using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Storage;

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
                response);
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

        string effectivePrefix;
        if (string.IsNullOrEmpty(subPrefix))
        {
            effectivePrefix = _guard.EnsureListPrefix(_guard.BasePrefix);
        }
        else
        {
            if (subPrefix.StartsWith('/'))
            {
                throw new ArgumentException("subPrefix must not start with '/'.", nameof(subPrefix));
            }

            effectivePrefix = _guard.EnsureListPrefix(_guard.BasePrefix + subPrefix);
        }

        var response = await _client.Value.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = _options.BucketName,
            Prefix = effectivePrefix,
            MaxKeys = maxKeys
        }, ct);

        var keys = response.S3Objects?.Select(o => o.Key).ToList() ?? [];
        foreach (var k in keys)
        {
            if (!k.StartsWith(_guard.BasePrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Storage provider returned out-of-bounds key '{k}' outside '{_guard.BasePrefix}'.");
            }
        }

        return keys;
    }

    public void Dispose()
    {
        if (_ownsClient && _client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }
}
