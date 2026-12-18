namespace CrmCommunity.Web.Options;

public sealed class VideoProcessingOptions
{
    public const string SectionName = "VideoProcessing";
    public const string DefaultProfileId = "video-hls-h264-v1";
    public const string DefaultProfileVersion = "1";

    public string ProfileId { get; set; } = DefaultProfileId;
    public string ProfileVersion { get; set; } = DefaultProfileVersion;

    public string FfmpegExecutablePath { get; set; } = "ffmpeg";
    public string FfprobeExecutablePath { get; set; } = "ffprobe";

    // Enforced PoC limits
    public long MaxVideoSizeBytes { get; set; } = 104_857_600; // 100 MiB (matches ClamAV StreamMaxLength)
    public int MaxDurationSeconds { get; set; } = 600;
    public int MaxLongSide { get; set; } = 3840;
    public int MaxShortSide { get; set; } = 2160;
    public int MaxConcurrentJobs { get; set; } = 1;
    public int FfprobeTimeoutSeconds { get; set; } = 15;
    public int FfmpegTimeoutSeconds { get; set; } = 300; // Candidate
    public long MaxTempWorkspaceBytes { get; set; } = 524_288_000; // 500 MiB candidate
    public int MaxSubprocessLogBytes { get; set; } = 256 * 1024;
    public int WorkspacePollIntervalMs { get; set; } = 100;

    // Encoding & HLS baseline candidates
    public int SegmentDurationSeconds { get; set; } = 4;
    public double MaxOutputFps { get; set; } = 30.0;
    public int MinRungGapPixels { get; set; } = 60;
    public string Preset { get; set; } = "veryfast";
    public int Crf { get; set; } = 23;

    public int Rung720MaxBitrateKbps { get; set; } = 2500;
    public int Rung720BufSizeKbps { get; set; } = 5000;
    public int Rung720AudioBitrateKbps { get; set; } = 128;

    public int Rung360MaxBitrateKbps { get; set; } = 800;
    public int Rung360BufSizeKbps { get; set; } = 1600;
    public int Rung360AudioBitrateKbps { get; set; } = 96;

    public int PosterMaxWidth { get; set; } = 1280;
    public int PosterQuality { get; set; } = 80;

    // Background worker & S3 publication (opt-in by default)
    public bool WorkerEnabled { get; set; } = false;
    public int WorkerPollIntervalSeconds { get; set; } = 2;
    public int MaxJobAttempts { get; set; } = 3;
    public int StaleLeaseSeconds { get; set; } = 180;
    public int HeartbeatIntervalSeconds { get; set; } = 30;
    public int StaleSweepIntervalSeconds { get; set; } = 60;
    public int MaxS3UploadConcurrency { get; set; } = 4;
}
