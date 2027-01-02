namespace CrmCommunity.Web.Services.Processing.AudioVideo.Audio;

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

public sealed record AudioPreparedInspection(
    AudioInspectionResult Inspection,
    string SourceSha256,
    long SourceSizeBytes,
    DateTimeOffset DeadlineUtc,
    AudioInputMode InputMode = AudioInputMode.Audio);

public interface IAudioProcessor
{
    Task<AudioPreparedInspection> InspectAsync(
        string sourceFilePath,
        string sourceSha256,
        long sourceSizeBytes,
        CancellationToken ct = default) =>
        throw new NotSupportedException("Prepared audio inspection is not supported by this processor.");

    Task<AudioPreparedInspection> InspectAsync(
        string sourceFilePath,
        string sourceSha256,
        long sourceSizeBytes,
        AudioInputMode mode,
        CancellationToken ct = default) =>
        mode == AudioInputMode.Audio
            ? InspectAsync(sourceFilePath, sourceSha256, sourceSizeBytes, ct)
            : throw new NotSupportedException("Video extraction inspection is not supported by this processor.");

    Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken ct = default);

    Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        AudioInputMode mode,
        CancellationToken ct = default) =>
        mode == AudioInputMode.Audio
            ? ProcessAsync(sourceFilePath, outputDirectory, ct)
            : throw new NotSupportedException("Video extraction processing is not supported by this processor.");

    // Reuses a prior input inspection only when the processor verifies the source path,
    // byte size, and SHA-256 against the exact ingested payload.
    Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        AudioPreparedInspection preparedInspection,
        CancellationToken ct = default) =>
        ProcessAsync(sourceFilePath, outputDirectory, ct);

    Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        AudioPreparedInspection preparedInspection,
        AudioInputMode mode,
        CancellationToken ct = default) =>
        preparedInspection.InputMode == mode
            ? ProcessAsync(sourceFilePath, outputDirectory, preparedInspection, ct)
            : throw new InvalidOperationException("Prepared inspection mode does not match the requested mode.");
}
