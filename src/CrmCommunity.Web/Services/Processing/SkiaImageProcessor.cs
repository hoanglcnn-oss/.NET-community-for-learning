using System.Security.Cryptography;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace CrmCommunity.Web.Services.Processing;

public sealed class SkiaImageProcessor(IOptions<ImageProcessingOptions> options) : IImageProcessor
{
    private const string WebpContentType = "image/webp";
    private static readonly SKSamplingOptions DownscaleSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private readonly ImageProcessingOptions _options = options.Value;

    public Task<ImageProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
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

        var origin = codec.EncodedOrigin;
        var swapDimensions = IsOrientationSwappingDimensions(origin);
        var orientedWidth = swapDimensions ? rawInfo.Height : rawInfo.Width;
        var orientedHeight = swapDimensions ? rawInfo.Width : rawInfo.Height;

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

        SKBitmap? ownedOrientedBitmap = null;
        var orientedBitmap = rawBitmap;
        if (origin != SKEncodedOrigin.TopLeft)
        {
            ownedOrientedBitmap = ApplyOrientation(rawBitmap, origin, decodeAlphaType);
            orientedBitmap = ownedOrientedBitmap;
        }

        Directory.CreateDirectory(outputDirectory);
        var createdFiles = new List<string>();
        var variants = new List<ImageVariantOutput>();

        try
        {
            foreach (var spec in _options.GetVariants())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var variant = EncodeVariant(orientedBitmap, spec, outputDirectory, decodeAlphaType);
                createdFiles.Add(variant.LocalFilePath);
                variants.Add(variant);
            }

            return Task.FromResult(new ImageProcessingResult(
                IsSuccess: true,
                FailureReason: null,
                SourceWidth: orientedBitmap.Width,
                SourceHeight: orientedBitmap.Height,
                HasAlpha: hasAlpha,
                EncodedOrigin: origin.ToString(),
                Variants: variants));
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

    private static ImageVariantOutput EncodeVariant(
        SKBitmap source,
        ImageVariantSpec spec,
        string outputDirectory,
        SKAlphaType alphaType)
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
                IsRequired: spec.IsRequired);
        }
        finally
        {
            resizedBitmap?.Dispose();
        }
    }

    private static bool IsOrientationSwappingDimensions(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop
            or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;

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
