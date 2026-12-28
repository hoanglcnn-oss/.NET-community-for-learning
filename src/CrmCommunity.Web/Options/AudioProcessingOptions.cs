namespace CrmCommunity.Web.Options;

public sealed class AudioProcessingOptions
{
    public const string SectionName = "AudioProcessing";
    public const string DefaultProfileId = "audio-webm-opus-mono";
    public const string DefaultProfileVersion = "1";

    public string ProfileId { get; set; } = DefaultProfileId;
    public string ProfileVersion { get; set; } = DefaultProfileVersion;

    public string FfmpegExecutablePath { get; set; } = "ffmpeg";
    public string FfprobeExecutablePath { get; set; } = "ffprobe";

    // Production-safe enforceable defaults for standalone audio processing.
    public long MaxInputSizeBytes { get; set; } = 25 * 1024 * 1024; // 25 MiB
    public long MaxVideoExtractionInputSizeBytes { get; set; } = 100 * 1024 * 1024; // 100 MiB
    public int MaxDurationSeconds { get; set; } = 300;
    public int ProcessingDeadlineSeconds { get; set; } = 60;
    public int MaxConcurrentJobs { get; set; } = 2;
    public long MaxTempWorkspaceBytes { get; set; } = 64 * 1024 * 1024; // 64 MiB
    public int MaxSubprocessLogBytes { get; set; } = 256 * 1024;
    public int FfprobeTimeoutSeconds { get; set; } = 15;
    public int DurationMeasureTimeoutSeconds { get; set; } = 30;
    public int WorkspacePollIntervalMs { get; set; } = 100;

    // Canonical transcode profile (WebM/Opus mono, 48 kHz, 48 kbps VBR).
    public int TargetBitrateKbps { get; set; } = 48;
    public int CanonicalChannels { get; set; } = 1;
    public int CanonicalSampleRate { get; set; } = 48000;

    // Trial preserve assumption: configurable ceiling, intentionally not a production guarantee.
    public double PreserveMaxAverageBitrateKbps { get; set; } = 64.0;

    // In-memory waveform (never persisted as a separate artifact).
    public int WaveformPeakCount { get; set; } = 320;
    public int WaveformSampleRate { get; set; } = 8000;
    public long MaxWaveformPcmBytes { get; set; } = 16 * 1024 * 1024;
}
