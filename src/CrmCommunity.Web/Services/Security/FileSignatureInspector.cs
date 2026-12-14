using CrmCommunity.Web.Services.Storage;
using FileSignatures;
using FileSignatures.Formats;

namespace CrmCommunity.Web.Services.Security;

public sealed record DetectedFileType(
    ResourceObjectType ResourceType,
    string MediaType,
    string CanonicalExtension);

public sealed class FileSignatureInspector
{
    private readonly FileFormatInspector _inspector = new();

    public DetectedFileType? InspectFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Inspect(fs);
    }

    public DetectedFileType? Inspect(Stream stream)
    {
        if (!stream.CanRead)
        {
            throw new ArgumentException("Stream must be readable.", nameof(stream));
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        var header = new byte[32];
        var bytesRead = ReadUpTo(stream, header);
        if (bytesRead == 0)
        {
            return null;
        }

        var custom = DetectAdditionalContainerFormats(header.AsSpan(0, bytesRead));
        if (custom is not null)
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }
            return custom;
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        var format = _inspector.DetermineFileFormat(stream);
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        return format switch
        {
            Jpeg => new DetectedFileType(ResourceObjectType.Images, "image/jpeg", ".jpg"),
            Png => new DetectedFileType(ResourceObjectType.Images, "image/png", ".png"),
            Gif => new DetectedFileType(ResourceObjectType.Images, "image/gif", ".gif"),
            Pdf => new DetectedFileType(ResourceObjectType.Documents, "application/pdf", ".pdf"),
            _ => null
        };
    }

    private static DetectedFileType? DetectAdditionalContainerFormats(ReadOnlySpan<byte> header)
    {
        // WebP: "RIFF" <4 bytes> "WEBP"
        if (header.Length >= 12 &&
            header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
            header[8] == (byte)'W' && header[9] == (byte)'E' && header[10] == (byte)'B' && header[11] == (byte)'P')
        {
            return new DetectedFileType(ResourceObjectType.Images, "image/webp", ".webp");
        }

        // ISO BMFF (MP4 / MOV): offset 4..8 == "ftyp"
        if (header.Length >= 12 &&
            header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
        {
            var brand = header.Slice(8, 4);
            if (brand[0] == (byte)'q' && brand[1] == (byte)'t' && brand[2] == (byte)' ' && brand[3] == (byte)' ')
            {
                return new DetectedFileType(ResourceObjectType.Videos, "video/quicktime", ".mov");
            }

            return new DetectedFileType(ResourceObjectType.Videos, "video/mp4", ".mp4");
        }

        // WebM / Matroska EBML header: 1A 45 DF A3
        if (header.Length >= 4 &&
            header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3)
        {
            return new DetectedFileType(ResourceObjectType.Videos, "video/webm", ".webm");
        }

        return null;
    }

    private static int ReadUpTo(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        return total;
    }
}
