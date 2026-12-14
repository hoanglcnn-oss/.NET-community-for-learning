namespace ResourceLab.StorageSmoke;

public sealed class ObjectStorageOptions
{
    public const string SectionName = "ObjectStorage";

    public string ServiceUrl { get; set; } = string.Empty;
    public string BucketName { get; set; } = string.Empty;
    public string Region { get; set; } = "auto";
    public bool ForcePathStyle { get; set; } = true;
    public string BasePrefix { get; set; } = string.Empty;
    public bool WriteEnabled { get; set; }
    public bool DeleteEnabled { get; set; }
    public int PresignedExpirySeconds { get; set; } = 15;
    public int ListMaxKeys { get; set; } = 10;

    public string AccessKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;

    public void ValidateConfig()
    {
        if (!Uri.TryCreate(ServiceUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("ObjectStorage:ServiceUrl must be a valid HTTP or HTTPS URI.");
        }

        if (string.IsNullOrWhiteSpace(BucketName))
        {
            throw new InvalidOperationException("ObjectStorage:BucketName is required.");
        }

        if (string.IsNullOrWhiteSpace(Region))
        {
            throw new InvalidOperationException("ObjectStorage:Region is required.");
        }

        if (ListMaxKeys < 1 || ListMaxKeys > 100)
        {
            throw new InvalidOperationException("ObjectStorage:ListMaxKeys must be between 1 and 100.");
        }

        if (PresignedExpirySeconds < 5 || PresignedExpirySeconds > 300)
        {
            throw new InvalidOperationException("ObjectStorage:PresignedExpirySeconds must be between 5 and 300.");
        }
    }

    public void ValidateCredentials()
    {
        if (string.IsNullOrWhiteSpace(AccessKey) || string.IsNullOrWhiteSpace(SecretKey))
        {
            throw new InvalidOperationException(
                "ObjectStorage:AccessKey and ObjectStorage:SecretKey are required. Configure them via .NET User Secrets or environment variables.");
        }
    }
}
