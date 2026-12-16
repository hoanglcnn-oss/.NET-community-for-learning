using System.Net.Http.Headers;

namespace CrmCommunity.Web.Services.Delivery;

public enum ByteRangeResolution
{
    Full = 0,
    Partial = 1,
    Unsatisfiable = 2
}

public readonly record struct ByteRangeParseResult(
    ByteRangeResolution Kind,
    long Start,
    long End,
    long TotalLength)
{
    public long ContentLength => Kind == ByteRangeResolution.Partial ? (End - Start + 1) : TotalLength;
}

public static class HttpByteRangeParser
{
    /// <summary>
    /// Parses a single HTTP Range header against a known total length.
    /// Falls back to Full (200) when If-Range is present (validator evaluation not supported in PoC),
    /// when the Range header is malformed/non-bytes, or when multiple ranges are requested.
    /// </summary>
    public static ByteRangeParseResult Parse(string? rangeHeader, string? ifRangeHeader, long totalLength)
    {
        if (string.IsNullOrWhiteSpace(rangeHeader))
        {
            return new ByteRangeParseResult(ByteRangeResolution.Full, 0, Math.Max(0, totalLength - 1), totalLength);
        }

        // If-Range validator evaluation is not implemented in PoC; fall back to full 200 response per RFC 9110.
        if (!string.IsNullOrWhiteSpace(ifRangeHeader))
        {
            return new ByteRangeParseResult(ByteRangeResolution.Full, 0, Math.Max(0, totalLength - 1), totalLength);
        }

        if (!RangeHeaderValue.TryParse(rangeHeader, out var parsed) ||
            !string.Equals(parsed.Unit, "bytes", StringComparison.OrdinalIgnoreCase))
        {
            return new ByteRangeParseResult(ByteRangeResolution.Full, 0, Math.Max(0, totalLength - 1), totalLength);
        }

        if (parsed.Ranges.Count != 1)
        {
            return new ByteRangeParseResult(ByteRangeResolution.Full, 0, Math.Max(0, totalLength - 1), totalLength);
        }

        if (totalLength <= 0)
        {
            return new ByteRangeParseResult(ByteRangeResolution.Unsatisfiable, 0, 0, totalLength);
        }

        var single = parsed.Ranges.First();

        if (single.From.HasValue && single.To.HasValue)
        {
            var from = single.From.Value;
            var to = single.To.Value;
            if (from < 0 || to < from)
            {
                return new ByteRangeParseResult(ByteRangeResolution.Full, 0, totalLength - 1, totalLength);
            }

            if (from >= totalLength)
            {
                return new ByteRangeParseResult(ByteRangeResolution.Unsatisfiable, 0, 0, totalLength);
            }

            var clampedEnd = Math.Min(to, totalLength - 1);
            return new ByteRangeParseResult(ByteRangeResolution.Partial, from, clampedEnd, totalLength);
        }

        if (single.From.HasValue)
        {
            var from = single.From.Value;
            if (from < 0)
            {
                return new ByteRangeParseResult(ByteRangeResolution.Full, 0, totalLength - 1, totalLength);
            }

            if (from >= totalLength)
            {
                return new ByteRangeParseResult(ByteRangeResolution.Unsatisfiable, 0, 0, totalLength);
            }

            return new ByteRangeParseResult(ByteRangeResolution.Partial, from, totalLength - 1, totalLength);
        }

        if (single.To.HasValue)
        {
            var suffixLength = single.To.Value;
            if (suffixLength <= 0)
            {
                return new ByteRangeParseResult(ByteRangeResolution.Unsatisfiable, 0, 0, totalLength);
            }

            var start = Math.Max(0, totalLength - suffixLength);
            return new ByteRangeParseResult(ByteRangeResolution.Partial, start, totalLength - 1, totalLength);
        }

        return new ByteRangeParseResult(ByteRangeResolution.Full, 0, totalLength - 1, totalLength);
    }
}
