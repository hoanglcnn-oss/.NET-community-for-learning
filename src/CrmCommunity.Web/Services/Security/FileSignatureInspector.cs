using CrmCommunity.Web.Services.ResourceManagement.Storage;
using FileSignatures;
using FileSignatures.Formats;

namespace CrmCommunity.Web.Services.Security;

public sealed record DetectedFileType(
    ResourceObjectType ResourceType,
    string MediaType,
    string CanonicalExtension);

/// <summary>
/// Nhận diện loại file dựa trên signature của nội dung thay vì extension hay Content-Type.
/// Cách này chỉ kiểm tra các byte header; không xác thực toàn bộ cấu trúc container và
/// cũng không chứng minh decoder có thể xử lý được file.
/// </summary>
public sealed class FileSignatureInspector
{
    private readonly FileFormatInspector _inspector = new();

    public DetectedFileType? InspectFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Inspect(fs);
    }

    // Candidate-container detection for the audio route only. The authoritative audio
    // classification (container/codec audio-only vs. video) is performed later by FFprobe;
    // this gate only decides whether the payload is plausible enough to scan and process.
    public DetectedFileType? InspectAudioCandidate(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return InspectAudioCandidate(fs);
    }

    public DetectedFileType? InspectAudioCandidate(Stream stream)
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
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        if (bytesRead == 0)
        {
            return null;
        }

        return DetectAudioCandidateContainer(header.AsSpan(0, bytesRead));
    }

    public DetectedFileType? InspectVideoAudioCandidate(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return InspectVideoAudioCandidate(fs);
    }

    public DetectedFileType? InspectVideoAudioCandidate(Stream stream)
    {
        if (!stream.CanRead)
            throw new ArgumentException("Stream must be readable.", nameof(stream));
        if (stream.CanSeek)
            stream.Position = 0;

        var header = new byte[32];
        var bytesRead = ReadUpTo(stream, header);
        if (stream.CanSeek)
            stream.Position = 0;
        if (bytesRead < 4)
            return null;

        var detected = DetectAdditionalContainerFormats(header.AsSpan(0, bytesRead));
        return detected?.ResourceType == ResourceObjectType.Videos ? detected : null;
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

    // Các container mà thư viện FileSignatures không hỗ trợ (WebP, ISO BMFF MP4/MOV,
    // WebM/Matroska) được nhận diện tại đây từ header bytes trước khi Inspect fallback
    // sang FileSignatures.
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

    private static DetectedFileType? DetectAudioCandidateContainer(ReadOnlySpan<byte> header)
    {
        // WebM / Matroska EBML header: 1A 45 DF A3
        if (header.Length >= 4 &&
            header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3)
        {
            return new DetectedFileType(ResourceObjectType.Audios, "audio/webm", ".webm");
        }

        // WAV: "RIFF" <4 bytes> "WAVE"
        if (header.Length >= 12 &&
            header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
            header[8] == (byte)'W' && header[9] == (byte)'A' && header[10] == (byte)'V' && header[11] == (byte)'E')
        {
            return new DetectedFileType(ResourceObjectType.Audios, "audio/wav", ".wav");
        }

        // Ogg: "OggS"
        if (header.Length >= 4 &&
            header[0] == (byte)'O' && header[1] == (byte)'g' && header[2] == (byte)'g' && header[3] == (byte)'S')
        {
            return new DetectedFileType(ResourceObjectType.Audios, "audio/ogg", ".ogg");
        }

        // ISO BMFF (M4A/MP4): offset 4..8 == "ftyp"
        if (header.Length >= 12 &&
            header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p')
        {
            return new DetectedFileType(ResourceObjectType.Audios, "audio/mp4", ".m4a");
        }

        // MP3 with ID3 tag or raw MPEG audio frame header.
        if (header.Length >= 3 && header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3')
        {
            return new DetectedFileType(ResourceObjectType.Audios, "audio/mpeg", ".mp3");
        }

        if (header.Length >= 4 &&
            header[0] == 0xFF &&
            (header[1] & 0xE0) == 0xE0 &&
            ((header[1] >> 3) & 0x03) != 0x01 &&
            ((header[1] >> 1) & 0x03) != 0x00 &&
            ((header[2] >> 4) & 0x0F) != 0x0F &&
            ((header[2] >> 2) & 0x03) != 0x03)
        {
            return new DetectedFileType(ResourceObjectType.Audios, "audio/mpeg", ".mp3");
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
