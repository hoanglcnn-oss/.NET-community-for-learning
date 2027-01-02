using System.Text.Json;
using System.Text.Json.Serialization;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Audio;

// Typed contract for ResourceObject.AudioMetadataJson.
// Duration lives in ResourceObject.DurationSeconds; size/hash/content-type/profile live on
// Resource/ResourceObject columns and must not be duplicated here.
public sealed record AudioObjectMetadata(
    string Codec,
    int Channels,
    int SampleRate,
    IReadOnlyList<float>? WaveformPeaks = null)
{
    public const int MaxWaveformPeaks = 2048;
    public const int MinSampleRate = 1000;
    public const int MaxSampleRate = 384000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static bool TryValidate(AudioObjectMetadata? metadata, out string? error)
    {
        if (metadata is null)
        {
            error = "Audio metadata is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(metadata.Codec) ||
            metadata.Codec.Length > 32 ||
            metadata.Codec.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
        {
            error = "Audio metadata codec must be a short non-empty identifier.";
            return false;
        }

        if (metadata.Channels < 1 || metadata.Channels > 32)
        {
            error = $"Audio metadata channels '{metadata.Channels}' is outside 1..32.";
            return false;
        }

        if (metadata.SampleRate < MinSampleRate || metadata.SampleRate > MaxSampleRate)
        {
            error = $"Audio metadata sampleRate '{metadata.SampleRate}' is outside {MinSampleRate}..{MaxSampleRate}.";
            return false;
        }

        if (metadata.WaveformPeaks is not null)
        {
            if (metadata.WaveformPeaks.Count < 1 || metadata.WaveformPeaks.Count > MaxWaveformPeaks)
            {
                error = $"Audio metadata waveformPeaks count must be 1..{MaxWaveformPeaks} when present.";
                return false;
            }

            foreach (var peak in metadata.WaveformPeaks)
            {
                if (!float.IsFinite(peak) || peak < 0f || peak > 1f)
                {
                    error = "Audio metadata waveformPeaks values must be finite and within 0..1.";
                    return false;
                }
            }
        }

        error = null;
        return true;
    }

    public static string Serialize(AudioObjectMetadata metadata)
    {
        if (!TryValidate(metadata, out var error))
        {
            throw new ArgumentException(error, nameof(metadata));
        }

        var dto = new AudioMetadataDto
        {
            Codec = metadata.Codec,
            Channels = metadata.Channels,
            SampleRate = metadata.SampleRate,
            WaveformPeaks = metadata.WaveformPeaks?.ToList()
        };

        return JsonSerializer.Serialize(dto, JsonOptions);
    }

    public static bool TryParse(string? json, out AudioObjectMetadata? metadata, out string? error)
    {
        metadata = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Audio metadata JSON is empty.";
            return false;
        }

        AudioMetadataDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<AudioMetadataDto>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"Audio metadata JSON is invalid: {ex.Message}";
            return false;
        }
        catch (NotSupportedException ex)
        {
            error = $"Audio metadata JSON is invalid: {ex.Message}";
            return false;
        }

        if (dto is null || string.IsNullOrWhiteSpace(dto.Codec) || !dto.Channels.HasValue || !dto.SampleRate.HasValue)
        {
            error = "Audio metadata JSON requires codec, channels, and sampleRate.";
            return false;
        }

        var candidate = new AudioObjectMetadata(
            dto.Codec,
            dto.Channels.Value,
            dto.SampleRate.Value,
            dto.WaveformPeaks);

        if (!TryValidate(candidate, out error))
        {
            return false;
        }

        metadata = candidate;
        return true;
    }

    private sealed class AudioMetadataDto
    {
        public string? Codec { get; set; }
        public int? Channels { get; set; }
        public int? SampleRate { get; set; }
        public List<float>? WaveformPeaks { get; set; }
    }
}
