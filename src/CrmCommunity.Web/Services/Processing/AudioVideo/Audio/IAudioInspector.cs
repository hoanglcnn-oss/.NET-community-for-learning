namespace CrmCommunity.Web.Services.Processing.AudioVideo.Audio;

public enum AudioInputMode
{
    Audio = 0,
    VideoExtraction = 1
}

public enum AudioInspectionFailureReason
{
    None = 0,
    FileNotFound = 1,
    EmptyFile = 2,
    FileTooLarge = 3,
    InvalidOrCorrupt = 4,
    NoAudioStream = 5,
    RealVideoStream = 6,
    UnsupportedFormat = 7,
    InvalidDuration = 8,
    DurationTooLong = 9,
    ProbeTimeout = 10,
    ProbeFailed = 11,
    DurationMeasureFailed = 12,
    DurationMeasureTimeout = 13
}

public enum AudioInputFamily
{
    Unknown = 0,
    WebmOpus = 1,
    OggOpus = 2,
    Mp3 = 3,
    M4aAac = 4,
    WavPcm = 5
}

public sealed record AudioInspectionResult(
    bool IsValid,
    AudioInspectionFailureReason FailureReason,
    string? Detail,
    long FileSizeBytes,
    string? ContainerFormat,
    AudioInputFamily InputFamily,
    string? Codec,
    int AudioStreamIndex,
    int AudioStreamCount,
    int Channels,
    int SampleRate,
    double DurationSeconds,
    bool HasReliableDurationMetadata,
    double AverageBitrateKbps,
    long? StreamBitrateBps,
    bool HasAttachedCoverArt,
    double SourceDurationSeconds = 0)
{
    public static AudioInspectionResult Failure(
        AudioInspectionFailureReason reason,
        string detail,
        long fileSizeBytes = 0) =>
        new(
            IsValid: false,
            FailureReason: reason,
            Detail: detail,
            FileSizeBytes: fileSizeBytes,
            ContainerFormat: null,
            InputFamily: AudioInputFamily.Unknown,
            Codec: null,
            AudioStreamIndex: -1,
            AudioStreamCount: 0,
            Channels: 0,
            SampleRate: 0,
            DurationSeconds: 0,
            HasReliableDurationMetadata: false,
            AverageBitrateKbps: 0,
            StreamBitrateBps: null,
            HasAttachedCoverArt: false,
            SourceDurationSeconds: 0);
}

public interface IAudioInspector
{
    Task<AudioInspectionResult> InspectAsync(string sourceFilePath, CancellationToken ct = default);

    Task<AudioInspectionResult> InspectAsync(
        string sourceFilePath,
        AudioInputMode mode,
        CancellationToken ct = default) =>
        mode == AudioInputMode.Audio
            ? InspectAsync(sourceFilePath, ct)
            : Task.FromResult(AudioInspectionResult.Failure(
                AudioInspectionFailureReason.UnsupportedFormat,
                "Video extraction inspection is not supported by this inspector."));
}
