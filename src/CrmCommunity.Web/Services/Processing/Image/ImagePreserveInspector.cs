using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using SkiaSharp;

namespace CrmCommunity.Web.Services.Processing.Image;

// Kết quả kiểm tra tính an toàn để quyết định có được giữ nguyên file ảnh gốc (không re-encode) hay không.
public sealed record PreserveInspectionResult(
    bool IsEligible,
    string Reason,
    string? VerifiedMimeType,
    string? VerifiedExtension);

// Bộ kiểm tra container/chunk/CRC nghiêm ngặt cho chính sách giữ nguyên ảnh gốc (canonical preserve).
// Chỉ chấp nhận ảnh PNG và WebP đơn khung (single-frame), sạch metadata, không có chunk lạ
// hoặc byte dư (trailing payload) sau kết thúc file.
//
// PSEUDOCODE:
//   IF FrameCount > 1 -> từ chối (ảnh động / multi-frame)
//   IF PNG  -> InspectPng()  (signature, allowlist chunk, CRC-32, IHDR/IDAT/IEND, EOF)
//   IF WebP -> InspectWebp() (RIFF/WEBP size khớp EOF, allowlist chunk, cờ VP8X sạch, có VP8/VP8L)
//   ELSE    -> từ chối (định dạng khác bắt buộc qua pipeline transform).
public static class ImagePreserveInspector
{
    private static readonly HashSet<string> AllowedPngChunks = new(StringComparer.Ordinal)
    {
        "IHDR", "PLTE", "tRNS", "IDAT", "IEND",
        "sRGB", "gAMA", "cHRM", "pHYs", "bKGD", "sBIT"
    };

    private static readonly HashSet<string> AllowedWebpChunks = new(StringComparer.Ordinal)
    {
        "VP8 ", "VP8L", "ALPH", "VP8X"
    };

    // Điều phối kiểm tra theo số frame và định dạng encoded từ SKCodec.
    public static PreserveInspectionResult Inspect(string sourceFilePath, SKCodec codec)
    {
        if (codec.FrameCount > 1)
        {
            return new PreserveInspectionResult(false, $"Multi-frame/animated image (FrameCount={codec.FrameCount}) is not eligible for preservation.", null, null);
        }

        return codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => InspectPng(sourceFilePath),
            SKEncodedImageFormat.Webp => InspectWebp(sourceFilePath),
            _ => new PreserveInspectionResult(false, $"Format '{codec.EncodedFormat}' uses conservative transform policy.", null, null)
        };
    }

    // Kiểm tra PNG: signature 8 byte -> duyệt từng chunk (nằm trong bounds, thuộc AllowedPngChunks, khớp CRC-32)
    // -> phải bắt đầu bằng IHDR, có ít nhất 1 IDAT, kết thúc bằng IEND rỗng và không còn byte dư sau IEND.
    private static PreserveInspectionResult InspectPng(string path)
    {
        var bytes = File.ReadAllBytes(path);
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(signature))
        {
            return new PreserveInspectionResult(false, "Invalid PNG signature or truncated header.", null, null);
        }

        var pos = 8;
        var chunkIndex = 0;
        var sawIhdr = false;
        var sawIdat = false;
        var sawIend = false;

        while (pos < bytes.Length)
        {
            if (bytes.Length - pos < 12)
            {
                return new PreserveInspectionResult(false, "Truncated PNG chunk header.", null, null);
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
            if (length > int.MaxValue - 12 || (ulong)pos + 12UL + length > (ulong)bytes.Length)
            {
                return new PreserveInspectionResult(false, "PNG chunk length exceeds file bounds.", null, null);
            }

            var intLen = (int)length;
            var typeBytes = bytes.AsSpan(pos + 4, 4);
            var type = Encoding.ASCII.GetString(typeBytes);

            if (!AllowedPngChunks.Contains(type))
            {
                return new PreserveInspectionResult(false, $"PNG contains disallowed or metadata chunk '{type}'.", null, null);
            }

            // Verify CRC-32 over [type + data]
            var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos + 8 + intLen, 4));
            var actualCrc = Crc32.HashToUInt32(bytes.AsSpan(pos + 4, 4 + intLen));
            if (actualCrc != expectedCrc)
            {
                return new PreserveInspectionResult(false, $"PNG chunk '{type}' failed CRC-32 verification.", null, null);
            }

            if (chunkIndex == 0 && type != "IHDR")
            {
                return new PreserveInspectionResult(false, "PNG does not start with IHDR.", null, null);
            }

            if (type == "IHDR")
            {
                if (sawIhdr || intLen != 13)
                {
                    return new PreserveInspectionResult(false, "Invalid PNG IHDR chunk.", null, null);
                }
                sawIhdr = true;
            }
            else if (type == "IDAT")
            {
                sawIdat = true;
            }
            else if (type == "IEND")
            {
                if (intLen != 0)
                {
                    return new PreserveInspectionResult(false, "PNG IEND chunk must have zero length.", null, null);
                }
                sawIend = true;
                pos += 12 + intLen;
                break;
            }

            pos += 12 + intLen;
            chunkIndex++;
        }

        if (!sawIhdr || !sawIdat || !sawIend)
        {
            return new PreserveInspectionResult(false, "PNG missing required IHDR/IDAT/IEND structure.", null, null);
        }

        if (pos != bytes.Length)
        {
            return new PreserveInspectionResult(false, $"PNG contains {bytes.Length - pos} unexpected trailing byte(s) after IEND.", null, null);
        }

        return new PreserveInspectionResult(true, "PNG passed strict chunk allowlist, CRC-32, and EOF boundary checks.", "image/png", ".png");
    }

    // Kiểm tra WebP: header RIFF/WEBP & RIFF size khớp EOF -> duyệt từng chunk (thuộc AllowedWebpChunks,
    // cờ VP8X không bật ICC/EXIF/XMP/Animation) -> phải có bitstream VP8/VP8L và dừng đúng EOF.
    private static PreserveInspectionResult InspectWebp(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 20 ||
            bytes[0] != (byte)'R' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' || bytes[3] != (byte)'F' ||
            bytes[8] != (byte)'W' || bytes[9] != (byte)'E' || bytes[10] != (byte)'B' || bytes[11] != (byte)'P')
        {
            return new PreserveInspectionResult(false, "Invalid WebP RIFF/WEBP header.", null, null);
        }

        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        if (8UL + riffSize != (ulong)bytes.Length)
        {
            return new PreserveInspectionResult(false, "WebP RIFF size mismatch or unexpected trailing payload.", null, null);
        }

        var pos = 12;
        var sawImageBitstream = false;

        while (pos < bytes.Length)
        {
            if (bytes.Length - pos < 8)
            {
                return new PreserveInspectionResult(false, "Truncated WebP chunk header.", null, null);
            }

            var fourcc = Encoding.ASCII.GetString(bytes, pos, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            var paddedSize = (ulong)chunkSize + (chunkSize % 2);
            if (chunkSize > int.MaxValue - 8 || (ulong)pos + 8UL + paddedSize > (ulong)bytes.Length)
            {
                return new PreserveInspectionResult(false, $"WebP chunk '{fourcc}' exceeds container bounds.", null, null);
            }

            if (!AllowedWebpChunks.Contains(fourcc))
            {
                return new PreserveInspectionResult(false, $"WebP contains disallowed or metadata chunk '{fourcc}'.", null, null);
            }

            if (fourcc == "VP8X")
            {
                if (chunkSize != 10)
                {
                    return new PreserveInspectionResult(false, "Invalid WebP VP8X chunk size.", null, null);
                }
                var flags = bytes[pos + 8];
                // Bit 5=ICC(0x20), Bit 3=EXIF(0x08), Bit 2=XMP(0x04), Bit 1=Animation(0x02)
                if ((flags & 0b0010_1110) != 0)
                {
                    return new PreserveInspectionResult(false, $"WebP VP8X declares metadata/animation flags (0x{flags:X2}).", null, null);
                }
            }

            if (fourcc is "VP8 " or "VP8L")
            {
                sawImageBitstream = true;
            }

            pos += 8 + (int)paddedSize;
        }

        if (!sawImageBitstream || pos != bytes.Length)
        {
            return new PreserveInspectionResult(false, "WebP missing image bitstream or invalid container termination.", null, null);
        }

        return new PreserveInspectionResult(true, "WebP passed strict RIFF chunk allowlist and boundary checks.", "image/webp", ".webp");
    }
}
