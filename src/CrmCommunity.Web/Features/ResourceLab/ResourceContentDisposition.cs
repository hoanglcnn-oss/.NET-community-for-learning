using System.Text;
using Microsoft.Net.Http.Headers;

namespace CrmCommunity.Web.Features.ResourceLab;

internal static class ResourceContentDisposition
{
    internal static string BuildSafeContentDisposition(string? rawFileName, bool isAttachment, string defaultFileName = "document.pdf")
    {
        var baseName = Path.GetFileName(rawFileName ?? string.Empty);
        var cleaned = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            if (!char.IsControl(ch) && ch is not ('/' or '\\' or '"' or ';'))
            {
                cleaned.Append(ch);
            }
        }

        var safeName = cleaned.ToString().Trim();
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = defaultFileName;
        }

        var asciiBuilder = new StringBuilder(safeName.Length);
        foreach (var ch in safeName)
        {
            asciiBuilder.Append(ch is >= ' ' and <= '~' ? ch : '_');
        }

        var header = new ContentDispositionHeaderValue(isAttachment ? "attachment" : "inline")
        {
            FileName = asciiBuilder.ToString(),
            FileNameStar = safeName
        };
        return header.ToString();
    }
}
