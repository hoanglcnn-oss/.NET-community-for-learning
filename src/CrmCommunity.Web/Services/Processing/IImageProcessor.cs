namespace CrmCommunity.Web.Services.Processing;

public sealed record ImageVariantOutput(
    string Role,
    string ObjectPath,
    string LocalFilePath,
    int Width,
    int Height,
    long SizeBytes,
    string ContentType,
    string OutputHashSha256,
    bool IsRequired);

public sealed record ImageProcessingResult(
    bool IsSuccess,
    string? FailureReason,
    int SourceWidth,
    int SourceHeight,
    bool HasAlpha,
    string? EncodedOrigin,
    IReadOnlyList<ImageVariantOutput> Variants)
{
    public static ImageProcessingResult Failure(string reason) =>
        new(false, reason, 0, 0, false, null, []);
}

public interface IImageProcessor
{
    Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken cancellationToken = default);
}
