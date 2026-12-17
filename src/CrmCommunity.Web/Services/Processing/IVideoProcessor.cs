namespace CrmCommunity.Web.Services.Processing;

public sealed record VideoRenditionPlan(
    string Name,
    int Width,
    int Height,
    int MaxBitrateKbps,
    int BufSizeKbps,
    int? AudioBitrateKbps,
    double TargetFps);

public sealed record VideoHlsSegment(
    string RelativePath,
    long SizeBytes,
    double DurationSeconds);

public sealed record VideoHlsRenditionOutput(
    string Name,
    int Width,
    int Height,
    int BandwidthBps,
    double TargetFps,
    string PlaylistRelativePath,
    long PlaylistSizeBytes,
    IReadOnlyList<VideoHlsSegment> Segments,
    double TotalDurationSeconds);

public sealed record VideoProcessingResult(
    bool IsSuccess,
    string? FailureCode,
    string? FailureReason,
    string ProfileId,
    string ProfileVersion,
    VideoInspectionResult? Inspection,
    double TargetFps,
    string? PosterRelativePath,
    long PosterSizeBytes,
    string? MasterPlaylistRelativePath,
    long MasterPlaylistSizeBytes,
    IReadOnlyList<VideoHlsRenditionOutput> Renditions,
    long TotalOutputBytes,
    long ElapsedMs)
{
    public static VideoProcessingResult Failure(
        string profileId,
        string profileVersion,
        string failureCode,
        string failureReason,
        VideoInspectionResult? inspection = null,
        long elapsedMs = 0) =>
        new(
            IsSuccess: false,
            FailureCode: failureCode,
            FailureReason: failureReason,
            ProfileId: profileId,
            ProfileVersion: profileVersion,
            Inspection: inspection,
            TargetFps: 0,
            PosterRelativePath: null,
            PosterSizeBytes: 0,
            MasterPlaylistRelativePath: null,
            MasterPlaylistSizeBytes: 0,
            Renditions: [],
            TotalOutputBytes: 0,
            ElapsedMs: elapsedMs);
}

public interface IVideoProcessor
{
    Task<VideoProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        VideoInspectionResult? existingInspection = null,
        CancellationToken ct = default);
}
