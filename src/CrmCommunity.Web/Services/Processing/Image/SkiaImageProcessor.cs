using System.Security.Cryptography;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace CrmCommunity.Web.Services.Processing.Image;

// Bộ xử lý ảnh bằng SkiaSharp: biến 1 file ảnh nguồn thành các biến thể WebP (hoặc giữ nguyên
// PNG/WebP gốc sạch khi chạy Adaptive và đủ điều kiện preserve).
//
// PSEUDOCODE TỔNG QUAN:
//   1. Kiểm tra file tồn tại, outputDirectory hợp lệ -> đọc header bằng SKCodec (chưa decode pixel).
//   2. Tính kích thước sau xoay (orientation) -> chặn sớm nếu vượt MaxDimension / MaxPixels.
//   3. Decode toàn bộ pixel sang Rgba8888 (bảo toàn alpha nếu có).
//   4. Chỉ khi Strategy == Adaptive VÀ origin == TopLeft -> gọi ImagePreserveInspector.Inspect.
//   5. BuildPlan(): Fixed (mỗi role 1 output) hoặc Adaptive (gộp role trùng kích thước, giữ quality cao nhất).
//   6. Áp dụng orientation transform nếu cần -> thực thi từng slot (resize/encode/so sánh preserve).
//   7. ValidateActualOutputsMatchPlan(): đủ và không trùng lặp role coverage. Lỗi -> best-effort xóa file dở.
public sealed class SkiaImageProcessor(IOptions<ImageProcessingOptions> options) : IImageProcessor
{
    private const string WebpContentType = "image/webp";
    private static readonly SKSamplingOptions DownscaleSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private readonly ImageProcessingOptions _options = options.Value;

    public Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken cancellationToken = default) =>
        ProcessAsync(sourceFilePath, outputDirectory, ImageProcessingStrategy.Fixed, cancellationToken);

    public Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        ImageProcessingStrategy strategy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return Task.FromResult(ImageProcessingResult.Failure("Source image file does not exist."));
        }

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return Task.FromResult(ImageProcessingResult.Failure("Output directory must not be empty."));
        }

        // File signature chỉ nhận diện định dạng dự kiến.
        // Codec đọc image header để xác định thông tin ảnh trước khi decode toàn bộ pixel.
        using var stream = File.OpenRead(sourceFilePath);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
        {
            return Task.FromResult(ImageProcessingResult.Failure("Unable to decode image header (unsupported or corrupt file)."));
        }

        var rawInfo = codec.Info;
        if (rawInfo.Width <= 0 || rawInfo.Height <= 0)
        {
            return Task.FromResult(ImageProcessingResult.Failure("Image has invalid dimensions."));
        }

        // Xác định kích thước hiển thị thực tế sau khi xét orientation.
        var origin = codec.EncodedOrigin;
        var swapDimensions = IsOrientationSwappingDimensions(origin);
        var orientedWidth = swapDimensions ? rawInfo.Height : rawInfo.Width;
        var orientedHeight = swapDimensions ? rawInfo.Width : rawInfo.Height;

        // Kiểm tra dimension và pixel count trước khi cấp phát bitmap
        // để từ chối ảnh vượt giới hạn xử lý.
        if (orientedWidth > _options.MaxDimension || orientedHeight > _options.MaxDimension)
        {
            return Task.FromResult(ImageProcessingResult.Failure(
                $"Image dimensions {orientedWidth}x{orientedHeight} exceed MaxDimension ({_options.MaxDimension})."));
        }

        var totalPixels = (long)orientedWidth * orientedHeight;
        if (totalPixels > _options.MaxPixels)
        {
            return Task.FromResult(ImageProcessingResult.Failure(
                $"Image pixel count {totalPixels} exceeds MaxPixels ({_options.MaxPixels})."));
        }

        cancellationToken.ThrowIfCancellationRequested();

        var hasAlpha = rawInfo.AlphaType != SKAlphaType.Opaque;
        var decodeAlphaType = hasAlpha ? SKAlphaType.Premul : SKAlphaType.Opaque;
        var decodeInfo = new SKImageInfo(rawInfo.Width, rawInfo.Height, SKColorType.Rgba8888, decodeAlphaType);

        using var rawBitmap = new SKBitmap(decodeInfo);
        var decodeResult = codec.GetPixels(decodeInfo, rawBitmap.GetPixels());
        if (decodeResult != SKCodecResult.Success)
        {
            return Task.FromResult(ImageProcessingResult.Failure($"Corrupt or truncated image payload ({decodeResult})."));
        }

        // Chỉ Adaptive Strategy mới cho phép cân nhắc giữ nguyên source.
        // Source không được yêu cầu orientation transform và phải vượt qua
        // ImagePreserveInspector (kiểm tra allowlist chunk, CRC và EOF).
        var preserveCheck = strategy == ImageProcessingStrategy.Adaptive && origin == SKEncodedOrigin.TopLeft
            ? ImagePreserveInspector.Inspect(sourceFilePath, codec)
            : new PreserveInspectionResult(
                false,
                strategy == ImageProcessingStrategy.Fixed ? "Fixed profile always encodes WebP." : $"Orientation transform required ({origin}).",
                null,
                null);

        var plan = BuildPlan(strategy, orientedWidth, orientedHeight, origin, preserveCheck);

        SKBitmap? ownedOrientedBitmap = null;
        var orientedBitmap = rawBitmap;
        var createdFiles = new List<string>();
        var variants = new List<ImageVariantOutput>();
        var encoderInvocations = 0;
        var discardedCandidates = 0;
        var preservedCount = 0;

        try
        {
            if (origin != SKEncodedOrigin.TopLeft)
            {
                ownedOrientedBitmap = ApplyOrientation(rawBitmap, origin, decodeAlphaType);
                orientedBitmap = ownedOrientedBitmap;
            }

            Directory.CreateDirectory(outputDirectory);

            var sourceFileLength = new FileInfo(sourceFilePath).Length;

            // Thực thi từng physical output slot đã lập kế hoạch:
            // resize, encode và lựa chọn preserve khi đủ điều kiện.
            foreach (var slot in plan.Slots)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (strategy == ImageProcessingStrategy.Fixed)
                {
                    var spec = new ImageVariantSpec(
                        slot.CanonicalRole,
                        $"{slot.CanonicalRole}.webp",
                        slot.TargetWidth,
                        slot.TargetQuality,
                        slot.IsRequired);
                    var variant = EncodeVariant(orientedBitmap, spec, outputDirectory, decodeAlphaType, slot.CoveredRoles);
                    encoderInvocations++;
                    createdFiles.Add(variant.LocalFilePath);
                    variants.Add(variant);
                }
                else
                {
                    var (variant, encodedOnce, discarded, preserved) = ProcessAdaptiveSlot(
                        orientedBitmap,
                        slot,
                        sourceFilePath,
                        sourceFileLength,
                        preserveCheck,
                        outputDirectory,
                        decodeAlphaType);
                    // Candidate bị loại vẫn tính là một lần encode vì đã tốn CPU để tạo.
                    if (encodedOnce) encoderInvocations++;
                    if (discarded) discardedCandidates++;
                    if (preserved) preservedCount++;
                    createdFiles.Add(variant.LocalFilePath);
                    variants.Add(variant);
                }
            }

            ValidateActualOutputsMatchPlan(plan, variants);

            return Task.FromResult(new ImageProcessingResult(
                IsSuccess: true,
                FailureReason: null,
                SourceWidth: orientedBitmap.Width,
                SourceHeight: orientedBitmap.Height,
                HasAlpha: hasAlpha,
                EncodedOrigin: origin.ToString(),
                Variants: variants,
                EncoderInvocations: encoderInvocations,
                DiscardedEncodeCandidates: discardedCandidates,
                PreservedOutputCount: preservedCount,
                Plan: plan));
        }
        catch
        {
            foreach (var file in createdFiles)
            {
                try
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Best-effort cleanup of partial output files.
                }
            }

            throw;
        }
        finally
        {
            ownedOrientedBitmap?.Dispose();
        }
    }

    // Chuyển yêu cầu của các logical role thành kế hoạch tạo physical output.
    // Bước này chưa thực hiện resize hoặc encode.
    private ImageProcessingPlan BuildPlan(
        ImageProcessingStrategy strategy,
        int orientedWidth,
        int orientedHeight,
        SKEncodedOrigin origin,
        PreserveInspectionResult preserveCheck)
    {
        var specs = _options.GetVariants();
        var targets = specs.Select(spec =>
        {
            // Không upscale: chỉ giảm kích thước khi ảnh vượt MaxWidth,
            // đồng thời giữ nguyên tỷ lệ khung hình.
            var w = orientedWidth;
            var h = orientedHeight;
            if (orientedWidth > spec.MaxWidth)
            {
                w = spec.MaxWidth;
                h = Math.Max(1, (int)Math.Round(orientedHeight * ((double)spec.MaxWidth / orientedWidth)));
            }

            _ = ImageRoleFlagsExtensions.TryParseLogicalRole(spec.Role, out var roleFlag);
            return new { spec.Role, RoleFlag = roleFlag, spec.Quality, spec.IsRequired, Width = w, Height = h };
        }).ToList();

        // Fixed: mỗi logical role có một output riêng, kể cả khi trùng kích thước.
        if (strategy == ImageProcessingStrategy.Fixed)
        {
            var fixedSlots = targets.Select(t => new PlannedImageSlot(
                CanonicalRole: t.Role,
                CoveredRoles: t.RoleFlag,
                TargetWidth: t.Width,
                TargetHeight: t.Height,
                TargetQuality: t.Quality,
                IsCanonicalSize: t.Width == orientedWidth && t.Height == orientedHeight,
                IsRequired: t.IsRequired,
                Reason: "Fixed profile slot.")).ToList();

            return new ImageProcessingPlan(
                Strategy: ImageProcessingStrategy.Fixed,
                OrientedWidth: orientedWidth,
                OrientedHeight: orientedHeight,
                RequiresOrientationTransform: origin != SKEncodedOrigin.TopLeft,
                CanonicalPreserveEligible: false,
                CanonicalPreserveReason: preserveCheck.Reason,
                AllowedOutputFormats: [WebpContentType],
                Slots: fixedSlots);
        }

        // Adaptive: gộp các logical role có cùng kích thước thực tế
        // để giảm số object và số lần encode.
        var groups = targets
            .GroupBy(t => (t.Width, t.Height))
            .OrderBy(g => g.Key.Width)
            .ToList();

        var adaptiveSlots = new List<PlannedImageSlot>(groups.Count);
        foreach (var g in groups)
        {
            // Giữ toàn bộ role coverage khi gộp nhiều role vào một output.
            var covered = ImageRoleFlags.None;
            foreach (var item in g)
            {
                covered |= item.RoleFlag;
            }

            // Chọn quality cao nhất trong nhóm để không hạ mức quality đã yêu cầu.
            var highest = g.OrderByDescending(x => x.Quality).First();
            // Canonical size là kích thước bằng ảnh nguồn sau orientation,
            // không đồng nghĩa với việc giữ nguyên source bytes.
            var isCanonical = g.Key.Width == orientedWidth && g.Key.Height == orientedHeight;
            var reason = g.Count() > 1
                ? $"Collapsed {g.Count()} logical roles ({covered}) sharing {g.Key.Width}x{g.Key.Height} at Q{highest.Quality}."
                : $"Dedicated slot for {highest.Role} ({g.Key.Width}x{g.Key.Height}, Q{highest.Quality}).";

            adaptiveSlots.Add(new PlannedImageSlot(
                CanonicalRole: highest.Role,
                CoveredRoles: covered,
                TargetWidth: g.Key.Width,
                TargetHeight: g.Key.Height,
                TargetQuality: highest.Quality,
                IsCanonicalSize: isCanonical,
                IsRequired: g.Any(x => x.IsRequired),
                Reason: reason));

            // Ví dụ với profile mặc định: ảnh 800x600 khiến Feed và Full
            // có cùng kích thước output, nên một slot 800x600 Q90 phục vụ cả hai role.
        }

        var allowedFormats = preserveCheck.IsEligible && preserveCheck.VerifiedMimeType is not null
            ? new[] { WebpContentType, preserveCheck.VerifiedMimeType }.Distinct(StringComparer.Ordinal).ToArray()
            : new[] { WebpContentType };

        return new ImageProcessingPlan(
            Strategy: ImageProcessingStrategy.Adaptive,
            OrientedWidth: orientedWidth,
            OrientedHeight: orientedHeight,
            RequiresOrientationTransform: origin != SKEncodedOrigin.TopLeft,
            CanonicalPreserveEligible: preserveCheck.IsEligible,
            CanonicalPreserveReason: preserveCheck.Reason,
            AllowedOutputFormats: allowedFormats,
            Slots: adaptiveSlots);
    }

    // Thực thi một adaptive output slot và lựa chọn giữa WebP candidate
    // với source nếu đủ điều kiện preserve.
    private static (ImageVariantOutput Output, bool EncodedOnce, bool Discarded, bool Preserved) ProcessAdaptiveSlot(
        SKBitmap orientedBitmap,
        PlannedImageSlot slot,
        string sourceFilePath,
        long sourceFileLength,
        PreserveInspectionResult preserveCheck,
        string outputDirectory,
        SKAlphaType alphaType)
    {
        SKBitmap? resizedBitmap = null;
        var bitmapToEncode = orientedBitmap;

        if (orientedBitmap.Width != slot.TargetWidth || orientedBitmap.Height != slot.TargetHeight)
        {
            var targetInfo = new SKImageInfo(slot.TargetWidth, slot.TargetHeight, SKColorType.Rgba8888, alphaType);
            resizedBitmap = orientedBitmap.Resize(targetInfo, DownscaleSampling)
                ?? throw new InvalidOperationException($"Failed to resize image to {slot.TargetWidth}x{slot.TargetHeight} for role '{slot.CanonicalRole}'.");
            bitmapToEncode = resizedBitmap;
        }

        try
        {
            // Encode candidate trước để có dung lượng thực tế làm cơ sở so sánh.
            using var image = SKImage.FromBitmap(bitmapToEncode);
            using var encoded = image.Encode(SKEncodedImageFormat.Webp, slot.TargetQuality)
                ?? throw new InvalidOperationException($"Failed to encode WebP variant for role '{slot.CanonicalRole}'.");

            var encodedBytes = encoded.ToArray();

            // Chỉ preserve khi output không cần thay đổi kích thước,
            // source đáp ứng chính sách bảo toàn và không lớn hơn WebP candidate.
            if (slot.IsCanonicalSize && preserveCheck.IsEligible && encodedBytes.LongLength >= sourceFileLength)
            {
                var ext = preserveCheck.VerifiedExtension ?? Path.GetExtension(sourceFilePath).ToLowerInvariant();
                var mime = preserveCheck.VerifiedMimeType ?? WebpContentType;
                var objectPath = $"{slot.CanonicalRole}{ext}";
                var outputPath = Path.Combine(outputDirectory, objectPath);
                File.Copy(sourceFilePath, outputPath, overwrite: true);

                var sourceBytes = File.ReadAllBytes(outputPath);
                var sourceHash = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));

                var preservedVariant = new ImageVariantOutput(
                    Role: slot.CanonicalRole,
                    ObjectPath: objectPath,
                    LocalFilePath: outputPath,
                    Width: slot.TargetWidth,
                    Height: slot.TargetHeight,
                    SizeBytes: sourceBytes.LongLength,
                    ContentType: mime,
                    OutputHashSha256: sourceHash,
                    IsRequired: slot.IsRequired,
                    CoveredRoles: slot.CoveredRoles,
                    SelectionKind: "SourcePreserved",
                    DecisionReason: $"Preserved validated source ({sourceBytes.LongLength} B) <= WebP Q{slot.TargetQuality} ({encodedBytes.LongLength} B).");

                return (preservedVariant, true, true, true);
            }
            var webpObjectPath = $"{slot.CanonicalRole}.webp";
            var webpOutputPath = Path.Combine(outputDirectory, webpObjectPath);
            File.WriteAllBytes(webpOutputPath, encodedBytes);
            var webpHash = Convert.ToHexStringLower(SHA256.HashData(encodedBytes));

            var selectionKind = slot.IsCanonicalSize ? "TransformedCanonical" : "ResizedVariant";
            var decisionReason = slot.IsCanonicalSize
                ? $"Encoded WebP Q{slot.TargetQuality} ({encodedBytes.LongLength} B); {(preserveCheck.IsEligible ? $"smaller than source ({sourceFileLength} B)" : preserveCheck.Reason)}."
                : $"Resized WebP Q{slot.TargetQuality} ({slot.TargetWidth}x{slot.TargetHeight}, {encodedBytes.LongLength} B).";

            var webpVariant = new ImageVariantOutput(
                Role: slot.CanonicalRole,
                ObjectPath: webpObjectPath,
                LocalFilePath: webpOutputPath,
                Width: slot.TargetWidth,
                Height: slot.TargetHeight,
                SizeBytes: encodedBytes.LongLength,
                ContentType: WebpContentType,
                OutputHashSha256: webpHash,
                IsRequired: slot.IsRequired,
                CoveredRoles: slot.CoveredRoles,
                SelectionKind: selectionKind,
                DecisionReason: decisionReason);

            return (webpVariant, true, false, false);
        }
        finally
        {
            resizedBitmap?.Dispose();
        }
    }

    // Số output phải khớp số slot; mỗi logical role phải được phục vụ
    // bởi đúng một output, không thiếu hoặc trùng lặp role coverage.
    private static void ValidateActualOutputsMatchPlan(ImageProcessingPlan plan, IReadOnlyList<ImageVariantOutput> variants)
    {
        if (variants.Count != plan.Slots.Count)
        {
            throw new InvalidOperationException($"Actual output count ({variants.Count}) does not match planned slot count ({plan.Slots.Count}).");
        }

        var covered = ImageRoleFlags.None;
        foreach (var v in variants)
        {
            if (!ImageRoleFlagsExtensions.IsValidNonEmpty(v.CoveredRoles) || (covered & v.CoveredRoles) != 0)
            {
                throw new InvalidOperationException($"Invalid or overlapping role coverage '{v.CoveredRoles}' on output '{v.ObjectPath}'.");
            }
            covered |= v.CoveredRoles;
        }

        if (covered != ImageRoleFlagsExtensions.All)
        {
            throw new InvalidOperationException($"Incomplete logical role coverage '{covered}' (expected '{ImageRoleFlagsExtensions.All}').");
        }
    }

    // Resize (không upscale) và encode 1 variant WebP cho profile Fixed.
    private static ImageVariantOutput EncodeVariant(
        SKBitmap source,
        ImageVariantSpec spec,
        string outputDirectory,
        SKAlphaType alphaType,
        ImageRoleFlags coveredRoles)
    {
        var targetWidth = source.Width;
        var targetHeight = source.Height;

        // Never upscale: keep original dimensions when source width <= MaxWidth.
        SKBitmap? resizedBitmap = null;
        var bitmapToEncode = source;

        if (source.Width > spec.MaxWidth)
        {
            targetWidth = spec.MaxWidth;
            targetHeight = Math.Max(1, (int)Math.Round(source.Height * ((double)spec.MaxWidth / source.Width)));
            var targetInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, alphaType);
            resizedBitmap = source.Resize(targetInfo, DownscaleSampling)
                ?? throw new InvalidOperationException($"Failed to resize image to {targetWidth}x{targetHeight} for role '{spec.Role}'.");
            bitmapToEncode = resizedBitmap;
        }

        try
        {
            using var image = SKImage.FromBitmap(bitmapToEncode);
            using var encoded = image.Encode(SKEncodedImageFormat.Webp, spec.Quality)
                ?? throw new InvalidOperationException($"Failed to encode WebP variant for role '{spec.Role}'.");

            var outputPath = Path.Combine(outputDirectory, spec.ObjectPath);
            using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoded.SaveTo(fs);
            }

            var bytes = encoded.ToArray();
            var hashHex = Convert.ToHexStringLower(SHA256.HashData(bytes));

            return new ImageVariantOutput(
                Role: spec.Role,
                ObjectPath: spec.ObjectPath,
                LocalFilePath: outputPath,
                Width: targetWidth,
                Height: targetHeight,
                SizeBytes: bytes.LongLength,
                ContentType: WebpContentType,
                OutputHashSha256: hashHex,
                IsRequired: spec.IsRequired,
                CoveredRoles: coveredRoles,
                SelectionKind: targetWidth == source.Width ? "TransformedCanonical" : "ResizedVariant",
                DecisionReason: "Fixed profile WebP output.");
        }
        finally
        {
            resizedBitmap?.Dispose();
        }
    }

    // Kiểm tra mã EXIF orientation có làm hoán đổi chiều rộng/cao (xoay 90° / 270°) hay không.
    private static bool IsOrientationSwappingDimensions(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop
            or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;

    // Vẽ lại bitmap theo đúng EXIF orientation về trạng thái hiển thị chuẩn (TopLeft).
    private static SKBitmap ApplyOrientation(SKBitmap raw, SKEncodedOrigin origin, SKAlphaType alphaType)
    {
        var w = raw.Width;
        var h = raw.Height;
        var swap = IsOrientationSwappingDimensions(origin);
        var targetInfo = new SKImageInfo(swap ? h : w, swap ? w : h, SKColorType.Rgba8888, alphaType);
        var oriented = new SKBitmap(targetInfo);

        using var canvas = new SKCanvas(oriented);
        canvas.Clear(SKColors.Transparent);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(w, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(w, h);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, h);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(h, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(h, w);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, w);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.TopLeft:
            default:
                break;
        }

        using var rawImage = SKImage.FromBitmap(raw);
        canvas.DrawImage(rawImage, 0, 0, SKSamplingOptions.Default);
        canvas.Flush();
        return oriented;
    }
}
