namespace CrmCommunity.Web.Options;

public sealed record ImageVariantSpec(
    string Role,
    string ObjectPath,
    int MaxWidth,
    int Quality,
    bool IsRequired = true);

public sealed class ImageProcessingOptions
{
    public const string SectionName = "ImageProcessing";

    public string ProfileId { get; set; } = "image-webp-v1";
    public string ProfileVersion { get; set; } = "1";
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
}
