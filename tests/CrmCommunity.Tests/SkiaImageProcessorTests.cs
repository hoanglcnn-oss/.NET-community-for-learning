using System.Security.Cryptography;
using System.Text;
using CrmCommunity.Web.Data.ResourceLab.Entities;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing;
using SkiaSharp;

namespace CrmCommunity.Tests;

public sealed class SkiaImageProcessorTests : IDisposable
{
    private readonly string _tempRoot;

    public SkiaImageProcessorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"resourcelab-2a-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessAsync_LargeJpeg_ProducesThreeScaledWebpVariants_2A_U1()
    {
        var sourcePath = Path.Combine(_tempRoot, "large.jpg");
        var outputDir = Path.Combine(_tempRoot, "out-2a-u1");
        CreateSampleImage(sourcePath, 3000, 2000, SKEncodedImageFormat.Jpeg, withAlpha: false);

        var processor = CreateProcessor();
        var result = await processor.ProcessAsync(sourcePath, outputDir);

        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.Equal(3000, result.SourceWidth);
        Assert.Equal(2000, result.SourceHeight);
        Assert.False(result.HasAlpha);
        Assert.Equal(3, result.Variants.Count);

        var thumb = Assert.Single(result.Variants, v => v.Role == "thumbnail");
        Assert.Equal((320, 213), (thumb.Width, thumb.Height));
        Assert.Equal("thumbnail.webp", thumb.ObjectPath);

        var feed = Assert.Single(result.Variants, v => v.Role == "feed");
        Assert.Equal((960, 640), (feed.Width, feed.Height));
        Assert.Equal("feed.webp", feed.ObjectPath);

        var full = Assert.Single(result.Variants, v => v.Role == "full");
        Assert.Equal((2560, 1707), (full.Width, full.Height));
        Assert.Equal("full.webp", full.ObjectPath);

        foreach (var variant in result.Variants)
        {
            Assert.Equal("image/webp", variant.ContentType);
            Assert.True(variant.IsRequired);
            Assert.True(File.Exists(variant.LocalFilePath));

            var diskBytes = await File.ReadAllBytesAsync(variant.LocalFilePath);
            Assert.Equal(diskBytes.LongLength, variant.SizeBytes);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(diskBytes)), variant.OutputHashSha256);

            using var codec = SKCodec.Create(variant.LocalFilePath);
            Assert.NotNull(codec);
            Assert.Equal(SKEncodedImageFormat.Webp, codec!.EncodedFormat);
            Assert.Equal(variant.Width, codec.Info.Width);
            Assert.Equal(variant.Height, codec.Info.Height);
        }
    }

    [Fact]
    public async Task ProcessAsync_SmallImage_DoesNotUpscaleAnyVariant_2A_U2()
    {
        var sourcePath = Path.Combine(_tempRoot, "small.png");
        var outputDir = Path.Combine(_tempRoot, "out-2a-u2");
        CreateSampleImage(sourcePath, 200, 150, SKEncodedImageFormat.Png, withAlpha: false);

        var processor = CreateProcessor();
        var result = await processor.ProcessAsync(sourcePath, outputDir);

        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.Equal(3, result.Variants.Count);

        foreach (var variant in result.Variants)
        {
            Assert.Equal(200, variant.Width);
            Assert.Equal(150, variant.Height);

            using var codec = SKCodec.Create(variant.LocalFilePath);
            Assert.NotNull(codec);
            Assert.Equal(200, codec!.Info.Width);
            Assert.Equal(150, codec.Info.Height);
        }
    }

    [Fact]
    public async Task ProcessAsync_AlphaPng_PreservesTransparency_2A_U3()
    {
        var sourcePath = Path.Combine(_tempRoot, "alpha.png");
        var outputDir = Path.Combine(_tempRoot, "out-2a-u3-alpha");
        CreateSampleImage(sourcePath, 400, 300, SKEncodedImageFormat.Png, withAlpha: true);

        var processor = CreateProcessor();
        var result = await processor.ProcessAsync(sourcePath, outputDir);

        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.True(result.HasAlpha);

        var full = Assert.Single(result.Variants, v => v.Role == "full");
        using var decoded = SKBitmap.Decode(full.LocalFilePath);
        Assert.NotNull(decoded);

        // Top-left quadrant is transparent; bottom-right quadrant is opaque red.
        var transparentPixel = decoded!.GetPixel(20, 20);
        var opaquePixel = decoded.GetPixel(350, 250);
        Assert.Equal(0, transparentPixel.Alpha);
        Assert.Equal(255, opaquePixel.Alpha);
    }

    [Fact]
    public async Task ProcessAsync_ExifRotatedJpeg_AutoOrientsAndStripsExif_2A_U3()
    {
        var sourcePath = Path.Combine(_tempRoot, "exif-rotated.jpg");
        var outputDir = Path.Combine(_tempRoot, "out-2a-u3-exif");
        CreateJpegWithExifRightTop(sourcePath, 400, 200);

        using (var inputCodec = SKCodec.Create(sourcePath))
        {
            Assert.NotNull(inputCodec);
            Assert.Equal(SKEncodedOrigin.RightTop, inputCodec!.EncodedOrigin);
        }

        var processor = CreateProcessor();
        var result = await processor.ProcessAsync(sourcePath, outputDir);

        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.Equal(200, result.SourceWidth);
        Assert.Equal(400, result.SourceHeight);

        var full = Assert.Single(result.Variants, v => v.Role == "full");
        Assert.Equal(200, full.Width);
        Assert.Equal(400, full.Height);

        using var outCodec = SKCodec.Create(full.LocalFilePath);
        Assert.NotNull(outCodec);
        Assert.Equal(SKEncodedOrigin.TopLeft, outCodec!.EncodedOrigin);

        using var outBitmap = SKBitmap.Decode(full.LocalFilePath);
        Assert.NotNull(outBitmap);
        // Raw image had a bright blue square at top-left (x=0..40, y=0..40).
        // With RightTop (90 deg CW), top-left rotates to top-right (x~180, y~20).
        var rotatedMarker = outBitmap!.GetPixel(180, 20);
        var oppositeCorner = outBitmap.GetPixel(20, 380);
        Assert.True(rotatedMarker.Blue > 180 && rotatedMarker.Red < 80, $"Expected blue marker at top-right, got {rotatedMarker}");
        Assert.True(oppositeCorner.Red > 180 && oppositeCorner.Blue < 80, $"Expected red background at bottom-left, got {oppositeCorner}");
    }

    [Fact]
    public async Task ProcessAsync_CorruptOrTruncatedImage_FailsCleanlyWithoutOutputs_2A_U4()
    {
        var corruptPath = Path.Combine(_tempRoot, "corrupt.jpg");
        var corruptOut = Path.Combine(_tempRoot, "out-corrupt");
        await File.WriteAllBytesAsync(corruptPath, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01]);

        var processor = CreateProcessor();
        var corruptResult = await processor.ProcessAsync(corruptPath, corruptOut);
        Assert.False(corruptResult.IsSuccess);
        Assert.False(Directory.Exists(corruptOut));

        var validPath = Path.Combine(_tempRoot, "valid-for-truncate.jpg");
        CreateSampleImage(validPath, 800, 600, SKEncodedImageFormat.Jpeg, withAlpha: false);
        var validBytes = await File.ReadAllBytesAsync(validPath);

        var truncatedPath = Path.Combine(_tempRoot, "truncated.jpg");
        var truncatedOut = Path.Combine(_tempRoot, "out-truncated");
        await File.WriteAllBytesAsync(truncatedPath, validBytes[..(validBytes.Length / 2)]);

        var truncatedResult = await processor.ProcessAsync(truncatedPath, truncatedOut);
        Assert.False(truncatedResult.IsSuccess);
        Assert.False(Directory.Exists(truncatedOut));
    }

    [Fact]
    public async Task ProcessAsync_ExceedingDimensionOrPixelGuard_RejectsBeforeDecode_2A_U4()
    {
        var defaults = new ImageProcessingOptions();
        Assert.Equal(40_000_000L, defaults.MaxPixels);
        Assert.Equal(12_000, defaults.MaxDimension);

        var sourcePath = Path.Combine(_tempRoot, "guard-test.png");
        CreateSampleImage(sourcePath, 600, 400, SKEncodedImageFormat.Png, withAlpha: false);

        var dimGuardProcessor = CreateProcessor(new ImageProcessingOptions { MaxDimension = 500, MaxPixels = 40_000_000L });
        var dimOut = Path.Combine(_tempRoot, "out-dim-guard");
        var dimResult = await dimGuardProcessor.ProcessAsync(sourcePath, dimOut);
        Assert.False(dimResult.IsSuccess);
        Assert.Contains("MaxDimension", dimResult.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(dimOut));

        var pixelGuardProcessor = CreateProcessor(new ImageProcessingOptions { MaxDimension = 12_000, MaxPixels = 200_000L });
        var pixelOut = Path.Combine(_tempRoot, "out-pixel-guard");
        var pixelResult = await pixelGuardProcessor.ProcessAsync(sourcePath, pixelOut);
        Assert.False(pixelResult.IsSuccess);
        Assert.Contains("MaxPixels", pixelResult.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(pixelOut));
    }

    [Fact]
    public async Task ProcessAsync_TopLeftFastPath_ProducesDeterministicOutputsAndPreservesAlpha_2F_A()
    {
        var jpegPath = Path.Combine(_tempRoot, "topleft.jpg");
        var pngPath = Path.Combine(_tempRoot, "topleft-alpha.png");
        CreateSampleImage(jpegPath, 1200, 800, SKEncodedImageFormat.Jpeg, withAlpha: false);
        CreateSampleImage(pngPath, 400, 300, SKEncodedImageFormat.Png, withAlpha: true);

        var processor = CreateProcessor();
        var run1 = await processor.ProcessAsync(jpegPath, Path.Combine(_tempRoot, "out-tl-1"));
        var run2 = await processor.ProcessAsync(jpegPath, Path.Combine(_tempRoot, "out-tl-2"));

        Assert.True(run1.IsSuccess, run1.FailureReason);
        Assert.True(run2.IsSuccess, run2.FailureReason);
        Assert.Equal("TopLeft", run1.EncodedOrigin);
        Assert.Equal(1200, run1.SourceWidth);
        Assert.Equal(800, run1.SourceHeight);
        Assert.Equal(
            run1.Variants.Select(v => (v.Role, v.Width, v.Height, v.OutputHashSha256)),
            run2.Variants.Select(v => (v.Role, v.Width, v.Height, v.OutputHashSha256)));

        var alphaRes = await processor.ProcessAsync(pngPath, Path.Combine(_tempRoot, "out-tl-alpha"));
        Assert.True(alphaRes.IsSuccess, alphaRes.FailureReason);
        Assert.True(alphaRes.HasAlpha);
        var fullAlpha = Assert.Single(alphaRes.Variants, v => v.Role == "full");
        using var decoded = SKBitmap.Decode(fullAlpha.LocalFilePath);
        Assert.NotNull(decoded);
        Assert.Equal(0, decoded!.GetPixel(20, 20).Alpha);
        Assert.Equal(255, decoded.GetPixel(350, 250).Alpha);
    }

    [Fact]
    public async Task ProcessAsync_ExifMirroringTopRight_AppliesOrientationCorrectly_2F_A()
    {
        var sourcePath = Path.Combine(_tempRoot, "exif-topright.jpg");
        var outputDir = Path.Combine(_tempRoot, "out-2f-a-topright");
        CreateJpegWithExifOrientation(sourcePath, 400, 200, orientationCode: 2);

        using (var inputCodec = SKCodec.Create(sourcePath))
        {
            Assert.NotNull(inputCodec);
            Assert.Equal(SKEncodedOrigin.TopRight, inputCodec!.EncodedOrigin);
        }

        var processor = CreateProcessor();
        var result = await processor.ProcessAsync(sourcePath, outputDir);

        Assert.True(result.IsSuccess, result.FailureReason);
        Assert.Equal(400, result.SourceWidth);
        Assert.Equal(200, result.SourceHeight);

        var full = Assert.Single(result.Variants, v => v.Role == "full");
        using var outBitmap = SKBitmap.Decode(full.LocalFilePath);
        Assert.NotNull(outBitmap);
        // Blue square at raw top-left (0..60, 0..60) flips horizontally to top-right (~370, 20).
        var mirroredMarker = outBitmap!.GetPixel(370, 20);
        var originalCorner = outBitmap.GetPixel(20, 20);
        Assert.True(mirroredMarker.Blue > 180 && mirroredMarker.Red < 80, $"Expected blue marker at top-right, got {mirroredMarker}");
        Assert.True(originalCorner.Red > 180 && originalCorner.Blue < 80, $"Expected red background at top-left, got {originalCorner}");
    }

    [Fact]
    public async Task ProcessAsync_Adaptive_ProducesExactRoleCoverageFor1And2And3Slots_2G_B()
    {
        var processor = CreateProcessor();

        // 3 physical outputs (> 2560px)
        var largeJpg = Path.Combine(_tempRoot, "adapt-large.jpg");
        CreateSampleImage(largeJpg, 3000, 2000, SKEncodedImageFormat.Jpeg, withAlpha: false);
        var res3 = await processor.ProcessAsync(largeJpg, Path.Combine(_tempRoot, "out-adapt-3"), ImageProcessingStrategy.Adaptive);
        Assert.True(res3.IsSuccess, res3.FailureReason);
        Assert.Equal(3, res3.Variants.Count);
        Assert.Equal(ImageRoleFlags.Thumbnail, res3.Variants[0].CoveredRoles);
        Assert.Equal(ImageRoleFlags.Feed, res3.Variants[1].CoveredRoles);
        Assert.Equal(ImageRoleFlags.Full, res3.Variants[2].CoveredRoles);

        // 2 physical outputs (320 < W <= 960 -> thumbnail + feed|full)
        var midPng = Path.Combine(_tempRoot, "adapt-mid.png");
        CreateSampleImage(midPng, 800, 600, SKEncodedImageFormat.Png, withAlpha: true);
        var res2 = await processor.ProcessAsync(midPng, Path.Combine(_tempRoot, "out-adapt-2"), ImageProcessingStrategy.Adaptive);
        Assert.True(res2.IsSuccess, res2.FailureReason);
        Assert.Equal(2, res2.Variants.Count);
        Assert.Contains(res2.Variants, v => v.CoveredRoles == ImageRoleFlags.Thumbnail && v.Width == 320);
        Assert.Contains(res2.Variants, v => v.CoveredRoles == (ImageRoleFlags.Feed | ImageRoleFlags.Full) && v.Width == 800);

        // 1 physical output (W <= 320 -> thumbnail|feed|full)
        var tinyPng = Path.Combine(_tempRoot, "adapt-tiny.png");
        CreateSampleImage(tinyPng, 72, 72, SKEncodedImageFormat.Png, withAlpha: true);
        var res1 = await processor.ProcessAsync(tinyPng, Path.Combine(_tempRoot, "out-adapt-1"), ImageProcessingStrategy.Adaptive);
        Assert.True(res1.IsSuccess, res1.FailureReason);
        var single = Assert.Single(res1.Variants);
        Assert.Equal(ImageRoleFlagsExtensions.All, single.CoveredRoles);
    }

    [Fact]
    public async Task ProcessAsync_Adaptive_PreservesCleanSmallPngAndWebp_RejectsMetadataBadCrcAndTrailing_2G_B()
    {
        var processor = CreateProcessor();

        // Tiny clean PNG: Skia-encoded PNG is larger than minimal 1x1/72x72 or WebP Q90? Force a clean PNG that WebP Q90 inflates (noise/tiny alpha)
        var cleanTinyPng = Path.Combine(_tempRoot, "clean-tiny.png");
        CreateSampleImage(cleanTinyPng, 32, 32, SKEncodedImageFormat.Png, withAlpha: true);
        var cleanRes = await processor.ProcessAsync(cleanTinyPng, Path.Combine(_tempRoot, "out-clean-tiny"), ImageProcessingStrategy.Adaptive);
        Assert.True(cleanRes.IsSuccess, cleanRes.FailureReason);
        Assert.True(cleanRes.Plan!.CanonicalPreserveEligible);

        // Inject tEXt chunk into PNG -> ConservativePreserveInspector must reject preservation and fall back to WebP transform
        var pngWithText = Path.Combine(_tempRoot, "meta-text.png");
        InjectPngTextChunkBeforeIend(cleanTinyPng, pngWithText, "Comment", "secret-meta");
        var metaRes = await processor.ProcessAsync(pngWithText, Path.Combine(_tempRoot, "out-meta-png"), ImageProcessingStrategy.Adaptive);
        Assert.True(metaRes.IsSuccess, metaRes.FailureReason);
        Assert.False(metaRes.Plan!.CanonicalPreserveEligible);
        Assert.Equal("image/webp", Assert.Single(metaRes.Variants).ContentType);

        // Append trailing bytes after IEND -> preserve rejected
        var pngTrailing = Path.Combine(_tempRoot, "trailing.png");
        var origBytes = await File.ReadAllBytesAsync(cleanTinyPng);
        await File.WriteAllBytesAsync(pngTrailing, [.. origBytes, 0x01, 0x02, 0x03]);
        var trailRes = await processor.ProcessAsync(pngTrailing, Path.Combine(_tempRoot, "out-trail-png"), ImageProcessingStrategy.Adaptive);
        Assert.True(trailRes.IsSuccess, trailRes.FailureReason);
        Assert.False(trailRes.Plan!.CanonicalPreserveEligible);
        Assert.Equal("image/webp", Assert.Single(trailRes.Variants).ContentType);

        // Corrupt PNG chunk CRC -> ConservativePreserveInspector rejects preservation and SKCodec rejects corrupt CRC
        var pngBadCrc = Path.Combine(_tempRoot, "badcrc.png");
        var badCrcBytes = (byte[])origBytes.Clone();
        badCrcBytes[^2] ^= 0xFF; // flip byte inside 4-byte IEND CRC-32
        await File.WriteAllBytesAsync(pngBadCrc, badCrcBytes);
        using (var badCrcCodec = SKCodec.Create(pngBadCrc))
        {
            Assert.NotNull(badCrcCodec);
            var badCrcCheck = ConservativePreserveInspector.Inspect(pngBadCrc, badCrcCodec!);
            Assert.False(badCrcCheck.IsEligible);
            Assert.Contains("CRC-32", badCrcCheck.Reason, StringComparison.Ordinal);
        }

        // Clean WebP vs WebP with trailing payload
        var cleanWebp = Path.Combine(_tempRoot, "clean.webp");
        CreateSampleImage(cleanWebp, 200, 150, SKEncodedImageFormat.Webp, withAlpha: false);
        var webpRes = await processor.ProcessAsync(cleanWebp, Path.Combine(_tempRoot, "out-clean-webp"), ImageProcessingStrategy.Adaptive);
        Assert.True(webpRes.IsSuccess, webpRes.FailureReason);
        Assert.True(webpRes.Plan!.CanonicalPreserveEligible);

        var trailingWebp = Path.Combine(_tempRoot, "trailing.webp");
        var webpBytes = await File.ReadAllBytesAsync(cleanWebp);
        await File.WriteAllBytesAsync(trailingWebp, [.. webpBytes, 0xAA, 0xBB]);
        var webpTrailRes = await processor.ProcessAsync(trailingWebp, Path.Combine(_tempRoot, "out-trail-webp"), ImageProcessingStrategy.Adaptive);
        Assert.True(webpTrailRes.IsSuccess, webpTrailRes.FailureReason);
        Assert.False(webpTrailRes.Plan!.CanonicalPreserveEligible);
    }

    [Fact]
    public async Task ProcessAsync_CancelledToken_ThrowsOperationCanceledWithoutOutputs_2G_B()
    {
        var sourcePath = Path.Combine(_tempRoot, "cancel.jpg");
        var outDir = Path.Combine(_tempRoot, "out-cancel");
        CreateSampleImage(sourcePath, 400, 300, SKEncodedImageFormat.Jpeg, withAlpha: false);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var processor = CreateProcessor();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            processor.ProcessAsync(sourcePath, outDir, ImageProcessingStrategy.Adaptive, cts.Token));
        Assert.False(Directory.Exists(outDir));
    }

    private static void InjectPngTextChunkBeforeIend(string sourcePng, string destPng, string keyword, string text)
    {
        var bytes = File.ReadAllBytes(sourcePng);
        // Find last 12 bytes (IEND chunk)
        var iendOffset = bytes.Length - 12;
        var payload = Encoding.ASCII.GetBytes($"{keyword}\0{text}");
        var typeBytes = "tEXt"u8.ToArray();

        using var ms = new MemoryStream();
        ms.Write(bytes, 0, iendOffset);

        Span<byte> lenBuf = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)payload.Length);
        ms.Write(lenBuf);
        ms.Write(typeBytes);
        ms.Write(payload);

        var crcInput = new byte[4 + payload.Length];
        typeBytes.CopyTo(crcInput, 0);
        payload.CopyTo(crcInput, 4);
        var crc = System.IO.Hashing.Crc32.HashToUInt32(crcInput);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        ms.Write(lenBuf);

        ms.Write(bytes, iendOffset, 12);
        File.WriteAllBytes(destPng, ms.ToArray());
    }

    private static SkiaImageProcessor CreateProcessor(ImageProcessingOptions? options = null) =>
        new(Microsoft.Extensions.Options.Options.Create(options ?? new ImageProcessingOptions()));

    private static void CreateSampleImage(string path, int width, int height, SKEncodedImageFormat format, bool withAlpha)
    {
        var alphaType = withAlpha ? SKAlphaType.Premul : SKAlphaType.Opaque;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, alphaType));
        using var canvas = new SKCanvas(bitmap);

        if (withAlpha)
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.Crimson, Style = SKPaintStyle.Fill };
            canvas.DrawRect(width / 2f, height / 2f, width / 2f, height / 2f, paint);
        }
        else
        {
            canvas.Clear(SKColors.SteelBlue);
            using var paint = new SKPaint { Color = SKColors.Gold, Style = SKPaintStyle.Fill };
            canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 4f, paint);
        }

        canvas.Flush();
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 92);
        using var fs = File.OpenWrite(path);
        data.SaveTo(fs);
    }

    private static void CreateJpegWithExifRightTop(string path, int width, int height) =>
        CreateJpegWithExifOrientation(path, width, height, orientationCode: 6);

    private static void CreateJpegWithExifOrientation(string path, int width, int height, byte orientationCode)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Red);
        using (var bluePaint = new SKPaint { Color = SKColors.Blue, Style = SKPaintStyle.Fill })
        {
            canvas.DrawRect(0, 0, 60, 60, bluePaint);
        }
        canvas.Flush();

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        var jpegBytes = data.ToArray();

        // Inject APP1 EXIF Orientation immediately after JPEG SOI (0xFF 0xD8).
        byte[] app1Exif =
        [
            0xFF, 0xE1, 0x00, 0x22, // APP1, length 34
            0x45, 0x78, 0x69, 0x66, 0x00, 0x00, // "Exif\0\0"
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, // Little-endian TIFF header
            0x01, 0x00, // IFD0: 1 entry
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, orientationCode, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00 // Next IFD = 0
        ];

        var result = new byte[jpegBytes.Length + app1Exif.Length];
        Buffer.BlockCopy(jpegBytes, 0, result, 0, 2);
        Buffer.BlockCopy(app1Exif, 0, result, 2, app1Exif.Length);
        Buffer.BlockCopy(jpegBytes, 2, result, 2 + app1Exif.Length, jpegBytes.Length - 2);

        File.WriteAllBytes(path, result);
    }
}
