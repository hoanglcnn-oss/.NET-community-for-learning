using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace CrmCommunity.Web.Features.Posts;

/// <summary>
/// Encodes and decodes composite keyset cursor tokens for (CreatedAtUtc, Id) pagination.
/// </summary>
public static class FeedCursor
{
    public static string Encode(DateTimeOffset createdAtUtc, Guid id)
    {
        var payload = $"{createdAtUtc.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)}|{id:N}";
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
    }

    public static bool TryDecode(string? raw, out DateTimeOffset createdAtUtc, out Guid id)
    {
        createdAtUtc = default;
        id = default;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            var bytes = WebEncoders.Base64UrlDecode(raw.Trim());
            var payload = Encoding.UTF8.GetString(bytes);
            var separatorIndex = payload.IndexOf('|');
            if (separatorIndex <= 0 || separatorIndex == payload.Length - 1)
            {
                return false;
            }

            var ticksPart = payload[..separatorIndex];
            var idPart = payload[(separatorIndex + 1)..];

            if (!long.TryParse(ticksPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks) ||
                ticks < DateTimeOffset.MinValue.Ticks ||
                ticks > DateTimeOffset.MaxValue.Ticks)
            {
                return false;
            }

            if (!Guid.TryParseExact(idPart, "N", out id))
            {
                return false;
            }

            createdAtUtc = new DateTimeOffset(ticks, TimeSpan.Zero);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
