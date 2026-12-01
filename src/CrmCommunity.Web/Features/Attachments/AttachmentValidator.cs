using System.Text;
using System.Text.Unicode;
using CrmCommunity.Web.Common.Storage;
using FileSignatures;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Features.Attachments;

public sealed record AttachmentValidationResult(
    bool IsValid,
    string? ErrorMessage,
    string? CanonicalContentType = null,
    string? SafeOriginalFileName = null);

public interface IAttachmentValidator
{
    AttachmentValidationResult Validate(string fileName, long length, Stream content);
}

public sealed class AttachmentValidator(
    IFileFormatInspector inspector,
    IOptions<StorageOptions> storageOptions) : IAttachmentValidator
{
    private const int TextSampleSizeBytes = 8192;
    private static readonly string[] DisallowedTextPrefixes =
    [
        "<svg",
        "<!doctype html",
        "<html",
        "<script",
        "<?xml"
    ];

    public AttachmentValidationResult Validate(string fileName, long length, Stream content)
    {
        if (length <= 0)
        {
            return new AttachmentValidationResult(false, "Tệp đính kèm không được rỗng.");
        }

        var maxBytes = storageOptions.Value.MaxFileSizeBytes;
        if (length > maxBytes)
        {
            return new AttachmentValidationResult(
                false,
                $"Tệp vượt quá dung lượng tối đa ({AttachmentPolicy.FormatFileSize(maxBytes)}).");
        }

        var safeName = AttachmentPolicy.SanitizeOriginalFileName(fileName);
        var ext = Path.GetExtension(safeName).ToLowerInvariant();
        if (!AttachmentPolicy.TryGetContentType(ext, out var canonicalMime))
        {
            return new AttachmentValidationResult(
                false,
                "Định dạng tệp không được hỗ trợ (chỉ cho phép .png, .jpg, .jpeg, .webp, .pdf, .docx, .xlsx, .txt).");
        }

        if (!content.CanSeek)
        {
            return new AttachmentValidationResult(false, "Không thể kiểm tra luồng dữ liệu tệp đính kèm.");
        }

        content.Position = 0;
        var detected = inspector.DetermineFileFormat(content);
        content.Position = 0;

        var signatureMatches = ext switch
        {
            ".png" => string.Equals(detected?.MediaType, "image/png", StringComparison.OrdinalIgnoreCase),
            ".jpg" or ".jpeg" => string.Equals(detected?.MediaType, "image/jpeg", StringComparison.OrdinalIgnoreCase),
            ".pdf" => string.Equals(detected?.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase),
            ".docx" => string.Equals(
                detected?.MediaType,
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                StringComparison.OrdinalIgnoreCase),
            ".xlsx" => string.Equals(
                detected?.MediaType,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                StringComparison.OrdinalIgnoreCase),
            ".webp" => string.Equals(detected?.MediaType, "image/webp", StringComparison.OrdinalIgnoreCase)
                || HasWebpMagicHeader(content),
            ".txt" => detected is null && IsSafePlainText(content, length),
            _ => false
        };

        content.Position = 0;

        if (!signatureMatches)
        {
            return new AttachmentValidationResult(
                false,
                "Nội dung tệp không khớp với định dạng khai báo hoặc không an toàn.");
        }

        return new AttachmentValidationResult(true, null, canonicalMime, safeName);
    }

    private static bool HasWebpMagicHeader(Stream stream)
    {
        Span<byte> header = stackalloc byte[12];
        var totalRead = ReadExactUpTo(stream, header);
        stream.Position = 0;

        if (totalRead < 12)
        {
            return false;
        }

        return header[0] == (byte)'R'
            && header[1] == (byte)'I'
            && header[2] == (byte)'F'
            && header[3] == (byte)'F'
            && header[8] == (byte)'W'
            && header[9] == (byte)'E'
            && header[10] == (byte)'B'
            && header[11] == (byte)'P';
    }

    private static bool IsSafePlainText(Stream stream, long totalLength)
    {
        var buffer = new byte[TextSampleSizeBytes];
        var read = ReadExactUpTo(stream, buffer);
        stream.Position = 0;

        if (read == 0)
        {
            return false;
        }

        var sample = buffer.AsSpan(0, read);
        if (sample.IndexOf((byte)0) >= 0)
        {
            return false;
        }

        // If the file is longer than our sample window, avoid splitting a trailing multi-byte UTF-8 sequence.
        var validatableSample = totalLength > read ? TrimIncompleteTrailingUtf8Sequence(sample) : sample;
        if (!Utf8.IsValid(validatableSample))
        {
            return false;
        }

        var decoded = Encoding.UTF8.GetString(validatableSample).TrimStart('\uFEFF').TrimStart();
        foreach (var prefix in DisallowedTextPrefixes)
        {
            if (decoded.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static int ReadExactUpTo(Stream stream, Span<byte> destination)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var n = stream.Read(destination[totalRead..]);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
        }

        return totalRead;
    }

    private static ReadOnlySpan<byte> TrimIncompleteTrailingUtf8Sequence(ReadOnlySpan<byte> bytes)
    {
        var len = bytes.Length;
        if (len == 0)
        {
            return bytes;
        }

        var continuationCount = 0;
        while (continuationCount < 3 && continuationCount < len && (bytes[len - 1 - continuationCount] & 0b1100_0000) == 0b1000_0000)
        {
            continuationCount++;
        }

        var candidateLeadIndex = len - 1 - continuationCount;
        if (candidateLeadIndex < 0)
        {
            return bytes;
        }

        var lead = bytes[candidateLeadIndex];
        var expectedTotalBytes = lead switch
        {
            < 0b1000_0000 => 1,
            >= 0b1100_0000 and < 0b1110_0000 => 2,
            >= 0b1110_0000 and < 0b1111_0000 => 3,
            >= 0b1111_0000 and < 0b1111_1000 => 4,
            _ => 1
        };

        var actualBytes = continuationCount + 1;
        return actualBytes < expectedTotalBytes ? bytes[..candidateLeadIndex] : bytes;
    }
}
