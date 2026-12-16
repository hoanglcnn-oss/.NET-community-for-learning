namespace CrmCommunity.Web.Options;

public sealed class ObjectStorageOptions
{
    public const string SectionName = "ObjectStorage";

    public string ServiceUrl { get; set; } = string.Empty;
    public string BucketName { get; set; } = string.Empty;
    public string Region { get; set; } = "auto";
    public bool ForcePathStyle { get; set; } = true;
    public string BasePrefix { get; set; } = "poc_lab/";
    public bool WriteEnabled { get; set; }
    public bool DeleteEnabled { get; set; }
    public int DefaultPresignedExpirySeconds { get; set; } = 120;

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

        if (DefaultPresignedExpirySeconds < 5 || DefaultPresignedExpirySeconds > 3600)
        {
            throw new InvalidOperationException("ObjectStorage:DefaultPresignedExpirySeconds must be between 5 and 3600.");
        }
    }

    public void ValidateCredentials()
    {
        if (string.IsNullOrWhiteSpace(AccessKey) || string.IsNullOrWhiteSpace(SecretKey))
        {
            throw new InvalidOperationException(
                "ObjectStorage:AccessKey and ObjectStorage:SecretKey are required. Configure them in appsettings.Development.json or environment variables.");
        }
    }
}
