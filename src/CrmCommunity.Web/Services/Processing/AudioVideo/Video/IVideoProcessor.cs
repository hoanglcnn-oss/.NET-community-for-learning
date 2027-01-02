namespace CrmCommunity.Web.Services.Processing.AudioVideo.Video;

// Kế hoạch encode cho 1 mức chất lượng video (độ phân giải, bitrate video/audio, target FPS).
public sealed record VideoRenditionPlan(
    string Name,
    int Width,
    int Height,
    int MaxBitrateKbps,
    int BufSizeKbps,
    int? AudioBitrateKbps,
    double TargetFps);

// Thông tin 1 segment HLS đã xuất ra (đường dẫn tương đối, dung lượng byte, thời lượng giây).
public sealed record VideoHlsSegment(
    string RelativePath,
    long SizeBytes,
    double DurationSeconds);

// Kết quả 1 rendition HLS hoàn chỉnh (playlist con + danh sách segment + tổng thời lượng).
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

// Tổng kết 1 lần transcode video (poster, master playlist, danh sách rendition HLS, tổng byte và thời gian chạy).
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

// Hợp đồng bộ xử lý video: nhận file nguồn + thư mục đích -> xuất poster + master/rendition HLS playlist & segments.
public interface IVideoProcessor
{
    // Transcode video; truyền sẵn existingInspection nếu đã inspect trước đó để tránh probe lặp lại.
    Task<VideoProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        VideoInspectionResult? existingInspection = null,
        CancellationToken ct = default);
}
