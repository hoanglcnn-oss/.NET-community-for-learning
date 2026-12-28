namespace CrmCommunity.Web.Services.Processing;

public enum AudioProcessingStrategy
{
    Preserve = 1,
    Transcode = 2
}

public sealed record AudioWaveform(
    double DurationSeconds,
    IReadOnlyList<float> Peaks);

public sealed record AudioProcessingResult(
    bool IsSuccess,
    string? FailureCode,
    string? FailureReason,
    string ProfileId,
    string ProfileVersion,
    AudioInspectionResult? Inspection,
    AudioProcessingStrategy? Strategy,
    string? OutputPath,
    string? OutputFormat,
    string? OutputCodec,
    int OutputChannels,
    int OutputSampleRate,
    double OutputDurationSeconds,
    long OutputBytes,
    long ElapsedMs,
    AudioWaveform? Waveform)
{
    public static AudioProcessingResult Failure(
        string profileId,
        string profileVersion,
        string failureCode,
        string failureReason,
        AudioInspectionResult? inspection = null,
        AudioProcessingStrategy? strategy = null,
        long elapsedMs = 0) =>
        new(
            IsSuccess: false,
            FailureCode: failureCode,
            FailureReason: failureReason,
            ProfileId: profileId,
            ProfileVersion: profileVersion,
            Inspection: inspection,
            Strategy: strategy,
            OutputPath: null,
            OutputFormat: null,
            OutputCodec: null,
            OutputChannels: 0,
            OutputSampleRate: 0,
            OutputDurationSeconds: 0,
            OutputBytes: 0,
            ElapsedMs: elapsedMs,
            Waveform: null);
}

public interface IAudioProcessor
{
    Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken ct = default);
}
