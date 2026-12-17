using System.Diagnostics;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace CrmCommunity.Tests;

public sealed class VideoProcessorTests
{
    private readonly ITestOutputHelper _output;

    public VideoProcessorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task ProcessAsync_Vid02_H264_1080p_ProducesAligned720pAnd360pHls()
    {
        var sourcePath = GetDatasetPath("vid02.mp4");
        var outDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var inspector = new FfprobeVideoInspector(Options.Create(options));
            using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);

            var result = await processor.ProcessAsync(sourcePath, outDir);

            Assert.True(result.IsSuccess, result.FailureReason);
            Assert.NotNull(result.Inspection);
            Assert.Equal("h264", result.Inspection!.VideoCodec);
            Assert.Equal(2, result.Renditions.Count);
            Assert.Equal("720p", result.Renditions[0].Name);
            Assert.Equal((1280, 720), (result.Renditions[0].Width, result.Renditions[0].Height));
            Assert.Equal("360p", result.Renditions[1].Name);
            Assert.Equal((640, 360), (result.Renditions[1].Width, result.Renditions[1].Height));
            Assert.Equal(result.Renditions[0].Segments.Count, result.Renditions[1].Segments.Count);

            // Verify generated segments with ffprobe
            var firstSeg720 = Path.Combine(outDir, result.Renditions[0].Segments[0].RelativePath);
            var segProbe720 = await ProbeOutputSegmentAsync(options, firstSeg720);
            Assert.True(segProbe720.IsValid, segProbe720.Detail);
            Assert.Equal("h264", segProbe720.VideoCodec);
            Assert.Equal("aac", segProbe720.AudioCodec);
            Assert.Equal((1280, 720), (segProbe720.EffectiveWidth, segProbe720.EffectiveHeight));

            LogMetrics("vid02.mp4", result);
        }
        finally
        {
            CleanupDir(outDir);
        }
    }

    [Fact]
    public async Task ProcessAsync_Vid01_Av1NoAudio_And_Vid06_Vp9Portrait60fps_HandleCorrectly()
    {
        var options = CreateDefaultOptions();
        var inspector = new FfprobeVideoInspector(Options.Create(options));
        using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);

        // vid01.mp4: AV1 1080p, no audio
        var outDir1 = CreateTempDir();
        try
        {
            var r1 = await processor.ProcessAsync(GetDatasetPath("vid01.mp4"), outDir1);
            Assert.True(r1.IsSuccess, r1.FailureReason);
            Assert.False(r1.Inspection!.HasAudio);
            Assert.Equal(2, r1.Renditions.Count);
            Assert.Equal((1280, 720), (r1.Renditions[0].Width, r1.Renditions[0].Height));
            Assert.Equal((640, 360), (r1.Renditions[1].Width, r1.Renditions[1].Height));
            Assert.Equal(r1.Renditions[0].Segments.Count, r1.Renditions[1].Segments.Count);
            LogMetrics("vid01.mp4", r1);
        }
        finally
        {
            CleanupDir(outDir1);
        }

        // vid06.mp4: VP9 portrait 1080x1920 @ 60fps -> capped to 30fps, upright even dimensions 720x1280 & 360x640
        var outDir6 = CreateTempDir();
        try
        {
            var r6 = await processor.ProcessAsync(GetDatasetPath("vid06.mp4"), outDir6);
            Assert.True(r6.IsSuccess, r6.FailureReason);
            Assert.Equal("vp9", r6.Inspection!.VideoCodec);
            Assert.Equal(30.0, r6.TargetFps);
            Assert.Equal(2, r6.Renditions.Count);
            Assert.Equal((720, 1280), (r6.Renditions[0].Width, r6.Renditions[0].Height));
            Assert.Equal((360, 640), (r6.Renditions[1].Width, r6.Renditions[1].Height));
            Assert.All(r6.Renditions, rung =>
            {
                Assert.Equal(0, rung.Width % 2);
                Assert.Equal(0, rung.Height % 2);
            });

            var segProbe = await ProbeOutputSegmentAsync(options, Path.Combine(outDir6, r6.Renditions[0].Segments[0].RelativePath));
            Assert.True(segProbe.IsValid, segProbe.Detail);
            Assert.Equal((720, 1280), (segProbe.EffectiveWidth, segProbe.EffectiveHeight));
            LogMetrics("vid06.mp4", r6);
        }
        finally
        {
            CleanupDir(outDir6);
        }
    }

    [Fact]
    public async Task ProcessAsync_Vid04_480pLongAv1_And_Synthetic240p_EnforceStrictNoUpscale()
    {
        var options = CreateDefaultOptions();
        var inspector = new FfprobeVideoInspector(Options.Create(options));
        using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);

        // vid04.mp4: 854x480 AV1, 577.25s -> 480p + 360p (NO 720p)
        var outDir4 = CreateTempDir();
        try
        {
            var r4 = await processor.ProcessAsync(GetDatasetPath("vid04.mp4"), outDir4);
            Assert.True(r4.IsSuccess, r4.FailureReason);
            Assert.Equal(2, r4.Renditions.Count);
            Assert.DoesNotContain(r4.Renditions, r => r.Name == "720p" || r.Width > 854 || r.Height > 480);
            Assert.Equal("480p", r4.Renditions[0].Name);
            Assert.Equal((854, 480), (r4.Renditions[0].Width, r4.Renditions[0].Height));
            Assert.Equal("360p", r4.Renditions[1].Name);
            Assert.Equal((640, 360), (r4.Renditions[1].Width, r4.Renditions[1].Height));
            LogMetrics("vid04.mp4", r4);
        }
        finally
        {
            CleanupDir(outDir4);
        }

        // Synthetic 320x240 -> single 240p rung (no upscale, no duplicate)
        var synthDir = CreateTempDir();
        try
        {
            var synthSource = Path.Combine(synthDir, "tiny_240p.mp4");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=320x240:rate=24:duration=5 -c:v libx264 -pix_fmt yuv420p \"{synthSource}\"");

            var outSynth = Path.Combine(synthDir, "out");
            var rs = await processor.ProcessAsync(synthSource, outSynth);
            Assert.True(rs.IsSuccess, rs.FailureReason);
            Assert.Single(rs.Renditions);
            Assert.Equal("240p", rs.Renditions[0].Name);
            Assert.Equal((320, 240), (rs.Renditions[0].Width, rs.Renditions[0].Height));
            LogMetrics("synthetic_320x240.mp4", rs);
        }
        finally
        {
            CleanupDir(synthDir);
        }
    }

    [Fact]
    public async Task ProcessAsync_Vid03_VfrScreenRecording_NormalizesFpsWithoutInflationAndAlignsSegments()
    {
        var outDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var inspector = new FfprobeVideoInspector(Options.Create(options));
            using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);

            var result = await processor.ProcessAsync(GetDatasetPath("vid03.mp4"), outDir);

            Assert.True(result.IsSuccess, result.FailureReason);
            Assert.True(result.Inspection!.IsVariableFrameRate);
            Assert.Equal(12.0, result.TargetFps); // Normalized from ~12.238 avg, NOT inflated to 30 or 60
            Assert.Equal(2, result.Renditions.Count);
            Assert.Equal((1340, 720), (result.Renditions[0].Width, result.Renditions[0].Height));
            Assert.Equal((670, 360), (result.Renditions[1].Width, result.Renditions[1].Height));
            Assert.Equal(result.Renditions[0].Segments.Count, result.Renditions[1].Segments.Count);
            LogMetrics("vid03.mp4", result);
        }
        finally
        {
            CleanupDir(outDir);
        }
    }

    [Fact]
    public async Task ProcessAsync_SyntheticRotation90_DetectsEffectiveDimensionsAndOutputsUprightPortrait()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var rawSource = Path.Combine(workDir, "raw_640x360.mp4");
            var rotatedSource = Path.Combine(workDir, "rotated_90.mp4");

            // Create 640x360 landscape stream and tag it with 90-degree displaymatrix rotation -> effective portrait 360x640
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=640x360:rate=24:duration=5 -c:v libx264 -pix_fmt yuv420p \"{rawSource}\"");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -noautorotate -display_rotation:v:0 90 -i \"{rawSource}\" -c copy \"{rotatedSource}\"");

            var inspector = new FfprobeVideoInspector(Options.Create(options));
            var inspection = await inspector.InspectAsync(rotatedSource);
            Assert.True(inspection.IsValid, inspection.Detail);
            Assert.Equal(640, inspection.RawWidth);
            Assert.Equal(360, inspection.RawHeight);
            Assert.Equal(90, inspection.RotationDegrees);
            Assert.Equal(360, inspection.EffectiveWidth);
            Assert.Equal(640, inspection.EffectiveHeight);

            using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);
            var outDir = Path.Combine(workDir, "out");
            var result = await processor.ProcessAsync(rotatedSource, outDir, inspection);

            Assert.True(result.IsSuccess, result.FailureReason);
            Assert.Single(result.Renditions); // shortSide == 360 -> single upright 360x640 rung
            Assert.Equal((360, 640), (result.Renditions[0].Width, result.Renditions[0].Height));

            var segProbe = await ProbeOutputSegmentAsync(options, Path.Combine(outDir, result.Renditions[0].Segments[0].RelativePath));
            Assert.True(segProbe.IsValid, segProbe.Detail);
            Assert.Equal((360, 640), (segProbe.EffectiveWidth, segProbe.EffectiveHeight));
            LogMetrics("synthetic_rotated_90.mp4", result);
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    [Fact]
    public async Task Guards_RejectOversized_ResolutionBounds_Duration_AudioOnly_Corrupt_WorkspaceCap_And_Cancel()
    {
        var workDir = CreateTempDir();
        try
        {
            var baseOptions = CreateDefaultOptions();
            var inspector = new FfprobeVideoInspector(Options.Create(baseOptions));

            // 1. vid05.mp4 (1.74 GiB) -> immediate FileTooLarge without invoking ffprobe/ffmpeg
            var vid05Result = await inspector.InspectAsync(GetDatasetPath("vid05.mp4"));
            Assert.False(vid05Result.IsValid);
            Assert.Equal(VideoInspectionFailureReason.FileTooLarge, vid05Result.FailureReason);
            _output.WriteLine($"vid05.mp4 rejection: {vid05Result.FailureReason} | {vid05Result.Detail}");

            // 2. Orientation-independent resolution guard (long <= 3840, short <= 2160)
            Assert.True(FfprobeVideoInspector.IsWithinResolutionBounds(3840, 2160, 3840, 2160));
            Assert.True(FfprobeVideoInspector.IsWithinResolutionBounds(2160, 3840, 3840, 2160));
            Assert.False(FfprobeVideoInspector.IsWithinResolutionBounds(4096, 2160, 3840, 2160));
            Assert.False(FfprobeVideoInspector.IsWithinResolutionBounds(2160, 4096, 3840, 2160));

            // 3. Duration limit rejection (10s cap on vid06.mp4 15.72s)
            var shortDurOpts = CreateDefaultOptions();
            shortDurOpts.MaxDurationSeconds = 10;
            var shortDurInspector = new FfprobeVideoInspector(Options.Create(shortDurOpts));
            var durRes = await shortDurInspector.InspectAsync(GetDatasetPath("vid06.mp4"));
            Assert.False(durRes.IsValid);
            Assert.Equal(VideoInspectionFailureReason.DurationTooLong, durRes.FailureReason);

            // 4. Audio-only MP4 rejected (NoVideoStream)
            var audioOnlyPath = Path.Combine(workDir, "audio_only.mp4");
            await RunFfmpegHelperAsync(
                baseOptions.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=2 -c:a aac \"{audioOnlyPath}\"");
            var audioRes = await inspector.InspectAsync(audioOnlyPath);
            Assert.False(audioRes.IsValid);
            Assert.Equal(VideoInspectionFailureReason.NoVideoStream, audioRes.FailureReason);

            // 5. Corrupt / decode failure fixture
            var corruptPath = Path.Combine(workDir, "corrupt.mp4");
            await File.WriteAllBytesAsync(corruptPath, "not-a-real-mp4-payload-corrupt-header"u8.ToArray());
            var corruptRes = await inspector.InspectAsync(corruptPath);
            Assert.False(corruptRes.IsValid);
            Assert.Equal(VideoInspectionFailureReason.InvalidOrCorrupt, corruptRes.FailureReason);

            // 6. Workspace output cap early-kill (100 KiB cap on vid06.mp4)
            var capOpts = CreateDefaultOptions();
            capOpts.MaxTempWorkspaceBytes = 100 * 1024;
            capOpts.WorkspacePollIntervalMs = 25;
            using var capProcessor = new FfmpegHlsVideoProcessor(Options.Create(capOpts), inspector);
            var capOutDir = Path.Combine(workDir, "cap-out");
            var capRes = await capProcessor.ProcessAsync(GetDatasetPath("vid06.mp4"), capOutDir);
            Assert.False(capRes.IsSuccess);
            Assert.Equal("WorkspaceLimitExceeded", capRes.FailureCode);
            _output.WriteLine($"WorkspaceLimitExceeded verified: elapsed={capRes.ElapsedMs}ms");

            // 7. Cancellation kills ffmpeg cleanly
            using var cancelProcessor = new FfmpegHlsVideoProcessor(Options.Create(baseOptions), inspector);
            var cancelOutDir = Path.Combine(workDir, "cancel-out");
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await cancelProcessor.ProcessAsync(GetDatasetPath("vid02.mp4"), cancelOutDir, ct: cts.Token));
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    private void LogMetrics(string label, VideoProcessingResult r)
    {
        var srcBytes = r.Inspection?.FileSizeBytes ?? 0;
        var ratio = srcBytes > 0 ? (double)r.TotalOutputBytes / srcBytes : 0;
        var rungs = string.Join(", ", r.Renditions.Select(x => $"{x.Name}({x.Width}x{x.Height}, segs={x.Segments.Count}, dur={x.TotalDurationSeconds:F2}s)"));
        _output.WriteLine(
            $"METRICS | {label} | src={srcBytes} B ({srcBytes / 1048576.0:F2} MiB) | out={r.TotalOutputBytes} B ({r.TotalOutputBytes / 1048576.0:F2} MiB) | ratio={ratio:F2}x | elapsed={r.ElapsedMs} ms | fps={r.TargetFps} | poster={r.PosterSizeBytes} B | rungs=[{rungs}]");
    }

    private static VideoProcessingOptions CreateDefaultOptions() => new()
    {
        FfmpegExecutablePath = ResolveTool("ffmpeg"),
        FfprobeExecutablePath = ResolveTool("ffprobe")
    };

    private static string ResolveTool(string name)
    {
        var exeName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
        var candidates = new List<string>();

        var userLocal = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links", exeName);
        candidates.Add(userLocal);

        var envPath = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            + ";" + (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User) ?? string.Empty)
            + ";" + (Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) ?? string.Empty);

        foreach (var dir in envPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            candidates.Add(Path.Combine(dir, exeName));
        }

        return candidates.FirstOrDefault(File.Exists) ?? name;
    }

    private static async Task<VideoInspectionResult> ProbeOutputSegmentAsync(VideoProcessingOptions opts, string segmentPath)
    {
        var probeOpts = new VideoProcessingOptions
        {
            FfprobeExecutablePath = opts.FfprobeExecutablePath,
            MaxVideoSizeBytes = opts.MaxVideoSizeBytes,
            MaxDurationSeconds = opts.MaxDurationSeconds,
            MaxLongSide = opts.MaxLongSide,
            MaxShortSide = opts.MaxShortSide
        };
        var inspector = new FfprobeVideoInspector(Options.Create(probeOpts));
        return await inspector.InspectAsync(segmentPath);
    }

    private static async Task RunFfmpegHelperAsync(string ffmpegExe, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpegExe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start ffmpeg helper.");

        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg helper failed ({proc.ExitCode}): {err}");
        }
    }

    private static string GetDatasetPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "test-assets", "slice04", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Dataset file '{fileName}' not found under test-assets/slice04.");
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "resourcelab-vid-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
