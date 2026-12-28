namespace CrmCommunity.Web.Options;

public sealed record ImageVariantSpec(
    string Role,
    string ObjectPath,
    int MaxWidth,
    int Quality,
    bool IsRequired = true);

public enum ImageProcessingStrategy
{
    Fixed = 0,
    Adaptive = 1
}

public sealed class ImageProcessingOptions
{
    public const string SectionName = "ImageProcessing";
    public const string FixedProfileId = "image-webp";
    public const string AdaptiveProfileId = "image-adaptive";
    public const string DefaultProfileVersion = "1";

    // Read-only compatibility for Fixed resources created before profile ID normalization.
    internal const string LegacyFixedProfileId = "image-webp-v1";

    public string ProfileId { get; set; } = AdaptiveProfileId;
    public string ProfileVersion { get; set; } = DefaultProfileVersion;
    public long MaxPixels { get; set; } = 40_000_000L;
    public int MaxDimension { get; set; } = 12_000;

    public int ThumbnailMaxWidth { get; set; } = 320;
    public int ThumbnailQuality { get; set; } = 75;

    public int FeedMaxWidth { get; set; } = 960;
    public int FeedQuality { get; set; } = 80;

    public int FullMaxWidth { get; set; } = 2560;
    public int FullQuality { get; set; } = 90;

    public IReadOnlyList<ImageVariantSpec> GetVariants() =>
    [
        new("thumbnail", "thumbnail.webp", ThumbnailMaxWidth, ThumbnailQuality, IsRequired: true),
        new("feed", "feed.webp", FeedMaxWidth, FeedQuality, IsRequired: true),
        new("full", "full.webp", FullMaxWidth, FullQuality, IsRequired: true)
    ];

    public static ImageProcessingStrategy ResolveStrategy(string? profileId)
    {
        if (string.Equals(profileId, FixedProfileId, StringComparison.Ordinal))
        {
            return ImageProcessingStrategy.Fixed;
        }

        if (string.Equals(profileId, AdaptiveProfileId, StringComparison.Ordinal))
        {
            return ImageProcessingStrategy.Adaptive;
        }

        throw new ArgumentException(
            $"Unsupported image processing profile '{profileId}'. Allowed values: '{FixedProfileId}', '{AdaptiveProfileId}'.",
            nameof(profileId));
    }
}
