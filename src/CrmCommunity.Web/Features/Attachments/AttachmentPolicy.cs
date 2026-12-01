namespace CrmCommunity.Web.Features.Attachments;

public static class AttachmentPolicy
{
    public const string AllowedExtensionsAcceptAttribute = ".png,.jpg,.jpeg,.webp,.pdf,.docx,.xlsx,.txt";

    private static readonly Dictionary<string, string> AllowedExtensionToMime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".txt"] = "text/plain; charset=utf-8"
    };

    private static readonly HashSet<string> InlineImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/webp"
    };

    public static bool TryGetContentType(string? extension, out string contentType)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            contentType = string.Empty;
            return false;
        }

        return AllowedExtensionToMime.TryGetValue(extension.Trim(), out contentType!);
    }

    public static bool IsInlineImageContentType(string? contentType) =>
        !string.IsNullOrWhiteSpace(contentType) && InlineImageMimeTypes.Contains(contentType.Trim());

    public static string SanitizeOriginalFileName(string? rawFileName)
    {
        var baseName = Path.GetFileName(rawFileName ?? string.Empty);
        var cleanedChars = baseName
            .Where(c => !char.IsControl(c) && c is not ('"' or '\'' or '<' or '>' or '/' or '\\'))
            .ToArray();

        var cleaned = new string(cleanedChars).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return "attachment";
        }

        if (cleaned.Length <= 255)
        {
            return cleaned;
        }

        var ext = Path.GetExtension(cleaned);
        if (ext.Length >= 255)
        {
            return cleaned[..255];
        }

        var stemMaxLength = 255 - ext.Length;
        return cleaned[..stemMaxLength] + ext;
    }

    public static string FormatFileSize(long sizeBytes)
    {
        if (sizeBytes < 1024)
        {
            return $"{sizeBytes} B";
        }

        if (sizeBytes < 1024 * 1024)
        {
            return $"{sizeBytes / 1024d:0.#} KB";
        }

        return $"{sizeBytes / (1024d * 1024d):0.##} MB";
    }
}
