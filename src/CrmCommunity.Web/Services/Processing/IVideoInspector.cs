namespace CrmCommunity.Web.Services.Processing;

public enum VideoInspectionFailureReason
{
    None = 0,
    FileNotFound = 1,
    EmptyFile = 2,
    FileTooLarge = 3,
    InvalidOrCorrupt = 4,
    NoVideoStream = 5,
    InvalidDimensions = 6,
    ResolutionTooLarge = 7,
    InvalidDuration = 8,
    DurationTooLong = 9,
    ProbeTimeout = 10,
    ProbeFailed = 11
}

public sealed record VideoInspectionResult(
    bool IsValid,
    VideoInspectionFailureReason FailureReason,
    string? Detail,
    long FileSizeBytes,
    string? ContainerFormat,
    string? VideoCodec,
    string? VideoProfile,
    string? PixelFormat,
    int RawWidth,
    int RawHeight,
    int RotationDegrees,
    int EffectiveWidth,
    int EffectiveHeight,
    double DurationSeconds,
    double AverageFrameRate,
    double NominalFrameRate,
    bool IsVariableFrameRate,
    long? VideoBitrateBps,
    long? OverallBitrateBps,
    int VideoStreamIndex,
    bool HasAudio,
    int? AudioStreamIndex,
    string? AudioCodec,
    int? AudioChannels,
    int? AudioSampleRate,
    long? AudioBitrateBps)
{
    public static VideoInspectionResult Failure(
        VideoInspectionFailureReason reason,
        string detail,
        long fileSizeBytes = 0) =>
        new(
            IsValid: false,
            FailureReason: reason,
            Detail: detail,
            FileSizeBytes: fileSizeBytes,
            ContainerFormat: null,
            VideoCodec: null,
            VideoProfile: null,
            PixelFormat: null,
            RawWidth: 0,
            RawHeight: 0,
            RotationDegrees: 0,
            EffectiveWidth: 0,
            EffectiveHeight: 0,
            DurationSeconds: 0,
            AverageFrameRate: 0,
            NominalFrameRate: 0,
            IsVariableFrameRate: false,
            VideoBitrateBps: null,
            OverallBitrateBps: null,
            VideoStreamIndex: -1,
            HasAudio: false,
            AudioStreamIndex: null,
            AudioCodec: null,
            AudioChannels: null,
            AudioSampleRate: null,
            AudioBitrateBps: null);
}

public interface IVideoInspector
{
    Task<VideoInspectionResult> InspectAsync(string sourceFilePath, CancellationToken ct = default);
}
