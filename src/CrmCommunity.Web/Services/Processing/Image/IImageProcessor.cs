using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;

namespace CrmCommunity.Web.Services.Processing.Image;

// Mô tả 1 slot output dự kiến trong kế hoạch xử lý ảnh (role chính, các role gộp chung, kích thước/quality đích).
public sealed record PlannedImageSlot(
    string CanonicalRole,
    ImageRoleFlags CoveredRoles,
    int TargetWidth,
    int TargetHeight,
    int TargetQuality,
    bool IsCanonicalSize,
    bool IsRequired,
    string Reason);

// Kế hoạch xử lý ảnh trước khi encode: kích thước sau xoay, quyền giữ nguyên bản gốc và danh sách slot output.
public sealed record ImageProcessingPlan(
    ImageProcessingStrategy Strategy,
    int OrientedWidth,
    int OrientedHeight,
    bool RequiresOrientationTransform,
    bool CanonicalPreserveEligible,
    string CanonicalPreserveReason,
    IReadOnlyList<string> AllowedOutputFormats,
    IReadOnlyList<PlannedImageSlot> Slots);

// Kết quả 1 file biến thể ảnh đã xuất ra đĩa (đường dẫn, kích thước, hash SHA-256, role được phủ).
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

// Tổng kết 1 lần xử lý ảnh (thành công/thất bại, thông tin ảnh gốc, danh sách variant và thống kê số lần encode).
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

// Hợp đồng bộ xử lý ảnh: nhận file nguồn + thư mục đích -> xuất các biến thể ảnh theo chiến lược.
public interface IImageProcessor
{
    // Xử lý ảnh theo chiến lược mặc định (Fixed).
    Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken cancellationToken = default);

    // Xử lý ảnh theo strategy chỉ định (mặc định chỉ hỗ trợ Fixed; strategy khác phải override hoặc sẽ throw NotSupportedException).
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
