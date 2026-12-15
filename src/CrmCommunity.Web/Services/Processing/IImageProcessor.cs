using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;

namespace CrmCommunity.Web.Services.Processing;

public sealed record PlannedImageSlot(
    string CanonicalRole,
    ImageRoleFlags CoveredRoles,
    int TargetWidth,
    int TargetHeight,
    int TargetQuality,
    bool IsCanonicalSize,
    bool IsRequired,
    string Reason);

public sealed record ImageProcessingPlan(
    ImageProcessingStrategy Strategy,
    int OrientedWidth,
    int OrientedHeight,
    bool RequiresOrientationTransform,
    bool CanonicalPreserveEligible,
    string CanonicalPreserveReason,
    IReadOnlyList<string> AllowedOutputFormats,
    IReadOnlyList<PlannedImageSlot> Slots);

public sealed record ImageVariantOutput(
    string Role,
    string ObjectPath,
    string LocalFilePath,
    int Width,
    int Height,
    long SizeBytes,
    string ContentType,
    string OutputHashSha256,
    bool IsRequired,
    ImageRoleFlags CoveredRoles = ImageRoleFlags.None,
    string SelectionKind = "TransformedVariant",
    string? DecisionReason = null);

public sealed record ImageProcessingResult(
    bool IsSuccess,
    string? FailureReason,
    int SourceWidth,
    int SourceHeight,
    bool HasAlpha,
    string? EncodedOrigin,
    IReadOnlyList<ImageVariantOutput> Variants,
    int EncoderInvocations = 0,
    int DiscardedEncodeCandidates = 0,
    int PreservedOutputCount = 0,
    ImageProcessingPlan? Plan = null)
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

    Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        ImageProcessingStrategy strategy,
        CancellationToken cancellationToken = default)
    {
        if (strategy == ImageProcessingStrategy.Fixed)
        {
            return ProcessAsync(sourceFilePath, outputDirectory, cancellationToken);
        }

        throw new NotSupportedException($"Strategy '{strategy}' is not implemented by '{GetType().Name}'.");
    }
}
