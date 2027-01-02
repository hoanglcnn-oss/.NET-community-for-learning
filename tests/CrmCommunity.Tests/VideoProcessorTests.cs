using System.Diagnostics;
using System.Text;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.AudioVideo.Video;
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

    // =========================================================================
    // Pure Unit Tests (CI-safe: zero FFmpeg, zero external dataset)
    // =========================================================================

    [Fact]
    public void VideoProcessingOptions_Defaults_4A_U1()
    {
        var opts = new VideoProcessingOptions();
        Assert.Equal(VideoProcessingOptions.DefaultProfileId, opts.ProfileId);
        Assert.Equal(VideoProcessingOptions.DefaultProfileVersion, opts.ProfileVersion);
        Assert.Equal(104_857_600, opts.MaxVideoSizeBytes);
        Assert.Equal(600, opts.MaxDurationSeconds);
        Assert.Equal(3840, opts.MaxLongSide);
        Assert.Equal(2160, opts.MaxShortSide);
        Assert.Equal(1, opts.MaxConcurrentJobs);
        Assert.Equal(15, opts.FfprobeTimeoutSeconds);
        Assert.Equal(300, opts.FfmpegTimeoutSeconds);
        Assert.Equal(524_288_000, opts.MaxTempWorkspaceBytes);
        Assert.Equal(4, opts.SegmentDurationSeconds);
        Assert.Equal(30.0, opts.MaxOutputFps);
    }

    [Fact]
    public void FfprobeVideoInspector_ParseJson_SelectsPrimaryVideoSkipsAttachedPicAndChecksBounds_4A_U2()
    {
        var opts = new VideoProcessingOptions();

        // Stream 0 is attached_pic (160x160), stream 1 is rotated 1080x1920? (1920x1080 + rotate=90 -> eff 1080x1920), stream 2 is audio
        const string jsonWithAttachedPic = """
        {
          "format": { "format_name": "mov,mp4", "duration": "12.5", "bit_rate": "2000000" },
          "streams": [
            {
              "index": 0,
              "codec_type": "video",
              "codec_name": "png",
              "width": 160,
              "height": 160,
              "disposition": { "attached_pic": 1 }
            },
            {
              "index": 1,
              "codec_type": "video",
              "codec_name": "h264",
              "profile": "High",
              "pix_fmt": "yuv420p",
              "width": 1920,
              "height": 1080,
              "avg_frame_rate": "30000/1001",
              "r_frame_rate": "30000/1001",
              "side_data_list": [{ "rotation": -90 }]
            },
            {
              "index": 2,
              "codec_type": "audio",
              "codec_name": "aac",
              "channels": 2,
              "sample_rate": "48000",
              "bit_rate": "128000"
            }
          ]
        }
        """;

        var parsed = FfprobeVideoInspector.ParseFfprobeJson(jsonWithAttachedPic, 1_000_000, opts);
        Assert.True(parsed.IsValid, parsed.Detail);
        Assert.Equal(1, parsed.VideoStreamIndex);
        Assert.Equal(2, parsed.AudioStreamIndex);
        Assert.Equal("h264", parsed.VideoCodec);
        Assert.Equal(270, parsed.RotationDegrees);
        Assert.Equal(1080, parsed.EffectiveWidth);
        Assert.Equal(1920, parsed.EffectiveHeight);
        Assert.False(parsed.IsVariableFrameRate);

        // Orientation-independent 4K bounds
        Assert.True(FfprobeVideoInspector.IsWithinResolutionBounds(3840, 2160, 3840, 2160));
        Assert.True(FfprobeVideoInspector.IsWithinResolutionBounds(2160, 3840, 3840, 2160));
        Assert.False(FfprobeVideoInspector.IsWithinResolutionBounds(4096, 2160, 3840, 2160));
        Assert.False(FfprobeVideoInspector.IsWithinResolutionBounds(2160, 4096, 3840, 2160));

        // Corrupt JSON
        var corrupt = FfprobeVideoInspector.ParseFfprobeJson("{not-json", 100, opts);
        Assert.False(corrupt.IsValid);
        Assert.Equal(VideoInspectionFailureReason.InvalidOrCorrupt, corrupt.FailureReason);

        // Attached-pic only (no primary video stream)
        const string attachedPicOnly = """
        {
          "format": { "format_name": "mp4", "duration": "5.0" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "mjpeg", "width": 300, "height": 300, "disposition": { "attached_pic": 1 } },
            { "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "sample_rate": "44100" }
          ]
        }
        """;
        var noVid = FfprobeVideoInspector.ParseFfprobeJson(attachedPicOnly, 1000, opts);
        Assert.False(noVid.IsValid);
        Assert.Equal(VideoInspectionFailureReason.NoVideoStream, noVid.FailureReason);
    }

    [Fact]
    public void FfmpegHlsVideoProcessor_PlanFpsAndArgs_EnforceNoUpscaleFpsCapStrictDecodeAndStreamIndex_4A_U3()
    {
        var opts = new VideoProcessingOptions();

        // 1. VFR 12.238 / 60fps -> normalized to 12fps (no inflation)
        var vfrInsp = CreateFakeInspection(1920, 1032, avgFps: 12.238, nomFps: 60.0, isVfr: true, videoIdx: 1, audioIdx: 2);
        var targetFps = FfmpegHlsVideoProcessor.ComputeTargetFps(vfrInsp, opts.MaxOutputFps);
        Assert.Equal(12.0, targetFps);

        var plans = FfmpegHlsVideoProcessor.BuildRenditionPlan(vfrInsp, opts, targetFps);
        Assert.Equal(2, plans.Count);
        Assert.Equal((1340, 720), (plans[0].Width, plans[0].Height));
        Assert.Equal((670, 360), (plans[1].Width, plans[1].Height));

        var hlsArgs = FfmpegHlsVideoProcessor.BuildFfmpegHlsArguments("in.mp4", vfrInsp, plans, opts);
        Assert.Contains("-xerror", hlsArgs);
        Assert.Contains("-err_detect explode", hlsArgs);
        Assert.Contains("[0:1]split=2", hlsArgs);
        Assert.Contains("-map 0:2", hlsArgs);

        var posterArgs = FfmpegHlsVideoProcessor.BuildPosterArguments("in.mp4", vfrInsp, opts);
        Assert.Contains("-xerror", posterArgs);
        Assert.Contains("-err_detect explode", posterArgs);
        Assert.Contains("-map 0:1", posterArgs);

        // 2. 400p source (within MinRungGapPixels=60 of 360p) -> single 400p rung, no duplicate
        var small400 = CreateFakeInspection(712, 400, avgFps: 24, nomFps: 24, isVfr: false);
        var p400 = FfmpegHlsVideoProcessor.BuildRenditionPlan(small400, opts, 24);
        Assert.Single(p400);
        Assert.Equal("400p", p400[0].Name);

        // 3. 60fps high-fps -> capped at 30fps
        var highFps = CreateFakeInspection(1080, 1920, avgFps: 60.0, nomFps: 60.0, isVfr: false);
        Assert.Equal(30.0, FfmpegHlsVideoProcessor.ComputeTargetFps(highFps, opts.MaxOutputFps));
    }

    [Fact]
    public void FfmpegHlsVideoProcessor_ValidateHlsOutputs_RejectsIncompleteExtraDuplicateOrUnsafeOutputs_REV_4A_04()
    {
        var opts = new VideoProcessingOptions();
        var insp = CreateFakeInspection(1280, 720, avgFps: 30, nomFps: 30, isVfr: false, duration: 8.0);
        var plans = FfmpegHlsVideoProcessor.BuildRenditionPlan(insp, opts, 30);

        string SetupValidDir(out string masterPath, out string media720Path, out string media360Path)
        {
            var dir = CreateTempDir();
            File.WriteAllBytes(Path.Combine(dir, "poster.webp"), [1, 2, 3, 4]);
            Directory.CreateDirectory(Path.Combine(dir, "720p"));
            Directory.CreateDirectory(Path.Combine(dir, "360p"));
            File.WriteAllBytes(Path.Combine(dir, "720p", "seg0000.ts"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(dir, "720p", "seg0001.ts"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(dir, "360p", "seg0000.ts"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(dir, "360p", "seg0001.ts"), [1, 2, 3]);

            masterPath = Path.Combine(dir, "master.m3u8");
            File.WriteAllText(masterPath, """
                #EXTM3U
                #EXT-X-VERSION:3
                #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720
                720p/index.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360
                360p/index.m3u8
                """);

            const string mediaContent = """
                #EXTM3U
                #EXT-X-VERSION:3
                #EXT-X-TARGETDURATION:4
                #EXTINF:4.000,
                seg0000.ts
                #EXTINF:4.000,
                seg0001.ts
                #EXT-X-ENDLIST
                """;
            media720Path = Path.Combine(dir, "720p", "index.m3u8");
            media360Path = Path.Combine(dir, "360p", "index.m3u8");
            File.WriteAllText(media720Path, mediaContent);
            File.WriteAllText(media360Path, mediaContent);
            return dir;
        }

        // Baseline valid passes
        var validDir = SetupValidDir(out _, out _, out _);
        try
        {
            var ok = FfmpegHlsVideoProcessor.ValidateHlsOutputs(validDir, insp, plans, 30, opts, 10);
            Assert.True(ok.IsSuccess, ok.FailureReason);
        }
        finally { CleanupDir(validDir); }

        // Extra unreferenced rendition in master.m3u8
        var extraMasterDir = SetupValidDir(out var m1, out _, out _);
        try
        {
            File.AppendAllText(m1, "\n#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=426x240\n240p/index.m3u8\n");
            var res = FfmpegHlsVideoProcessor.ValidateHlsOutputs(extraMasterDir, insp, plans, 30, opts, 10);
            Assert.False(res.IsSuccess);
            Assert.Equal("InvalidOutput", res.FailureCode);
        }
        finally { CleanupDir(extraMasterDir); }

        // Duplicate rendition URI in master.m3u8
        var dupMasterDir = SetupValidDir(out var m2, out _, out _);
        try
        {
            File.WriteAllText(m2, """
                #EXTM3U
                #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720
                720p/index.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720
                720p/index.m3u8
                """);
            var res = FfmpegHlsVideoProcessor.ValidateHlsOutputs(dupMasterDir, insp, plans, 30, opts, 10);
            Assert.False(res.IsSuccess);
        }
        finally { CleanupDir(dupMasterDir); }

        // Mismatched RESOLUTION in master.m3u8
        var badResDir = SetupValidDir(out var m3, out _, out _);
        try
        {
            File.WriteAllText(m3, File.ReadAllText(m3).Replace("1280x720", "1920x1080"));
            var res = FfmpegHlsVideoProcessor.ValidateHlsOutputs(badResDir, insp, plans, 30, opts, 10);
            Assert.False(res.IsSuccess);
        }
        finally { CleanupDir(badResDir); }

        // Duplicate segment URI in media playlist
        var dupSegDir = SetupValidDir(out _, out var med1, out _);
        try
        {
            File.WriteAllText(med1, """
                #EXTM3U
                #EXTINF:4.000,
                seg0000.ts
                #EXTINF:4.000,
                seg0000.ts
                #EXT-X-ENDLIST
                """);
            var res = FfmpegHlsVideoProcessor.ValidateHlsOutputs(dupSegDir, insp, plans, 30, opts, 10);
            Assert.False(res.IsSuccess);
        }
        finally { CleanupDir(dupSegDir); }

        // Non-positive EXTINF duration
        var badInfDir = SetupValidDir(out _, out var med2, out _);
        try
        {
            File.WriteAllText(med2, File.ReadAllText(med2).Replace("4.000", "0.000"));
            var res = FfmpegHlsVideoProcessor.ValidateHlsOutputs(badInfDir, insp, plans, 30, opts, 10);
            Assert.False(res.IsSuccess);
        }
        finally { CleanupDir(badInfDir); }

        // Extra orphan file on disk inside rung directory
        var orphanDir = SetupValidDir(out _, out _, out _);
        try
        {
            File.WriteAllBytes(Path.Combine(orphanDir, "720p", "seg9999.ts"), [1, 2, 3]);
            var res = FfmpegHlsVideoProcessor.ValidateHlsOutputs(orphanDir, insp, plans, 30, opts, 10);
            Assert.False(res.IsSuccess);
            Assert.Contains("unexpected unreferenced file", res.FailureReason);
        }
        finally { CleanupDir(orphanDir); }

        // Unsafe path traversal in master.m3u8
        var unsafeDir = SetupValidDir(out var m4, out _, out _);
        try
        {
            File.WriteAllText(m4, File.ReadAllText(m4).Replace("720p/index.m3u8", "../720p/index.m3u8"));
            var res = FfmpegHlsVideoProcessor.ValidateHlsOutputs(unsafeDir, insp, plans, 30, opts, 10);
            Assert.False(res.IsSuccess);
        }
        finally { CleanupDir(unsafeDir); }
    }

    // =========================================================================
    // Env-Gated FFmpeg & Dataset Tests (Require RUN_VIDEO_TOOL_TESTS=1)
    // =========================================================================

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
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
            Assert.Equal((1280, 720), (result.Renditions[0].Width, result.Renditions[0].Height));
            Assert.Equal((640, 360), (result.Renditions[1].Width, result.Renditions[1].Height));
            Assert.Equal(result.Renditions[0].Segments.Count, result.Renditions[1].Segments.Count);

            var firstSeg720 = Path.Combine(outDir, result.Renditions[0].Segments[0].RelativePath);
            var segProbe720 = await ProbeOutputSegmentAsync(options, firstSeg720);
            Assert.True(segProbe720.IsValid, segProbe720.Detail);
            Assert.Equal("h264", segProbe720.VideoCodec);
            Assert.Equal("aac", segProbe720.AudioCodec);
            Assert.Equal((1280, 720), (segProbe720.EffectiveWidth, segProbe720.EffectiveHeight));

            LogMetrics("vid02.mp4", result);
        }
        finally { CleanupDir(outDir); }
    }

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
    public async Task ProcessAsync_Vid01_Av1NoAudio_And_Vid06_Vp9Portrait60fps_HandleCorrectly()
    {
        var options = CreateDefaultOptions();
        var inspector = new FfprobeVideoInspector(Options.Create(options));
        using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);

        var outDir1 = CreateTempDir();
        try
        {
            var r1 = await processor.ProcessAsync(GetDatasetPath("vid01.mp4"), outDir1);
            Assert.True(r1.IsSuccess, r1.FailureReason);
            Assert.False(r1.Inspection!.HasAudio);
            Assert.Equal(2, r1.Renditions.Count);
            Assert.Equal((1280, 720), (r1.Renditions[0].Width, r1.Renditions[0].Height));
            Assert.Equal((640, 360), (r1.Renditions[1].Width, r1.Renditions[1].Height));
            LogMetrics("vid01.mp4", r1);
        }
        finally { CleanupDir(outDir1); }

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

            var segProbe = await ProbeOutputSegmentAsync(options, Path.Combine(outDir6, r6.Renditions[0].Segments[0].RelativePath));
            Assert.True(segProbe.IsValid, segProbe.Detail);
            Assert.Equal((720, 1280), (segProbe.EffectiveWidth, segProbe.EffectiveHeight));
            LogMetrics("vid06.mp4", r6);
        }
        finally { CleanupDir(outDir6); }
    }

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
    public async Task ProcessAsync_Vid04_480pLongAv1_And_Synthetic240p_EnforceStrictNoUpscale()
    {
        var options = CreateDefaultOptions();
        var inspector = new FfprobeVideoInspector(Options.Create(options));
        using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);

        var outDir4 = CreateTempDir();
        try
        {
            var r4 = await processor.ProcessAsync(GetDatasetPath("vid04.mp4"), outDir4);
            Assert.True(r4.IsSuccess, r4.FailureReason);
            Assert.Equal(2, r4.Renditions.Count);
            Assert.Equal("480p", r4.Renditions[0].Name);
            Assert.Equal((854, 480), (r4.Renditions[0].Width, r4.Renditions[0].Height));
            Assert.Equal("360p", r4.Renditions[1].Name);
            Assert.Equal((640, 360), (r4.Renditions[1].Width, r4.Renditions[1].Height));
            LogMetrics("vid04.mp4", r4);
        }
        finally { CleanupDir(outDir4); }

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
        finally { CleanupDir(synthDir); }
    }

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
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
            Assert.Equal(12.0, result.TargetFps);
            Assert.Equal(2, result.Renditions.Count);
            Assert.Equal((1340, 720), (result.Renditions[0].Width, result.Renditions[0].Height));
            Assert.Equal((670, 360), (result.Renditions[1].Width, result.Renditions[1].Height));
            Assert.Equal(result.Renditions[0].Segments.Count, result.Renditions[1].Segments.Count);
            LogMetrics("vid03.mp4", result);
        }
        finally { CleanupDir(outDir); }
    }

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
    public async Task ProcessAsync_SyntheticRotation90_DetectsEffectiveDimensionsAndOutputsUprightPortrait()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var rawSource = Path.Combine(workDir, "raw_640x360.mp4");
            var rotatedSource = Path.Combine(workDir, "rotated_90.mp4");

            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=640x360:rate=24:duration=5 -c:v libx264 -pix_fmt yuv420p \"{rawSource}\"");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -noautorotate -display_rotation:v:0 90 -i \"{rawSource}\" -c copy \"{rotatedSource}\"");

            var inspector = new FfprobeVideoInspector(Options.Create(options));
            var inspection = await inspector.InspectAsync(rotatedSource);
            Assert.True(inspection.IsValid, inspection.Detail);
            Assert.Equal(90, inspection.RotationDegrees);
            Assert.Equal(360, inspection.EffectiveWidth);
            Assert.Equal(640, inspection.EffectiveHeight);

            using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);
            var outDir = Path.Combine(workDir, "out");
            var result = await processor.ProcessAsync(rotatedSource, outDir, inspection);

            Assert.True(result.IsSuccess, result.FailureReason);
            Assert.Single(result.Renditions);
            Assert.Equal((360, 640), (result.Renditions[0].Width, result.Renditions[0].Height));

            var segProbe = await ProbeOutputSegmentAsync(options, Path.Combine(outDir, result.Renditions[0].Segments[0].RelativePath));
            Assert.True(segProbe.IsValid, segProbe.Detail);
            Assert.Equal((360, 640), (segProbe.EffectiveWidth, segProbe.EffectiveHeight));
            LogMetrics("synthetic_rotated_90.mp4", result);
        }
        finally { CleanupDir(workDir); }
    }

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
    public async Task ProcessAsync_CorruptPayloadPassesProbe_FailsStrictlyOnDecode_REV_4A_01()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var corruptPayloadMp4 = Path.Combine(workDir, "corrupt_mdat.mp4");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=640x360:rate=24:duration=4 -c:v libx264 -pix_fmt yuv420p -movflags +faststart \"{corruptPayloadMp4}\"");

            // Corrupt bytes inside mdat payload while keeping moov header intact so ffprobe succeeds
            var bytes = await File.ReadAllBytesAsync(corruptPayloadMp4);
            var mdatMarker = "mdat"u8;
            var mdatIdx = bytes.AsSpan().IndexOf(mdatMarker);
            Assert.True(mdatIdx > 0, "mdat box not found");
            var corruptStart = Math.Min(bytes.Length - 2048, mdatIdx + 4096);
            for (var i = corruptStart; i < corruptStart + 1024 && i < bytes.Length; i++)
            {
                bytes[i] = (byte)(bytes[i] ^ 0xFF);
            }
            await File.WriteAllBytesAsync(corruptPayloadMp4, bytes);

            var inspector = new FfprobeVideoInspector(Options.Create(options));
            var inspection = await inspector.InspectAsync(corruptPayloadMp4);
            Assert.True(inspection.IsValid, $"Expected ffprobe to pass on faststart moov header, got: {inspection.Detail}");

            var outDir = Path.Combine(workDir, "out");
            Directory.CreateDirectory(outDir);
            var sentinel = Path.Combine(outDir, "keep-me.txt");
            await File.WriteAllTextAsync(sentinel, "untouched");

            using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);
            var result = await processor.ProcessAsync(corruptPayloadMp4, outDir, inspection);

            Assert.False(result.IsSuccess);
            Assert.Equal("TranscodeFailed", result.FailureCode);
            Assert.True(File.Exists(corruptPayloadMp4));
            Assert.True(File.Exists(sentinel));
            Assert.False(File.Exists(Path.Combine(outDir, "master.m3u8")));
            Assert.False(Directory.Exists(Path.Combine(outDir, "360p")));
            _output.WriteLine($"REV-4A-01 verified: {result.FailureCode} | {result.FailureReason}");
        }
        finally { CleanupDir(workDir); }
    }

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
    public async Task ProcessAsync_AttachedPicAtStream0_SelectsPrimaryVideoStream1ForHlsAndPoster_REV_4A_02()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var coverJpg = Path.Combine(workDir, "cover_160x160.jpg");
            var mainVideo = Path.Combine(workDir, "main_640x360.mp4");
            var combined = Path.Combine(workDir, "multi_stream_attached_pic.mp4");

            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i color=c=red:s=160x160:d=1 -frames:v 1 \"{coverJpg}\"");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=640x360:rate=24:duration=4 -f lavfi -i sine=frequency=440:duration=4 -c:v libx264 -pix_fmt yuv420p -c:a aac \"{mainVideo}\"");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -i \"{mainVideo}\" -i \"{coverJpg}\" -map 0:a -map 0:v -map 1:v -c:a copy -c:v:0 copy -c:v:1 mjpeg -disposition:v:1 attached_pic \"{combined}\"");

            var inspector = new FfprobeVideoInspector(Options.Create(options));
            var inspection = await inspector.InspectAsync(combined);
            Assert.True(inspection.IsValid, inspection.Detail);
            Assert.Equal(1, inspection.VideoStreamIndex);
            Assert.Equal(0, inspection.AudioStreamIndex);
            Assert.Equal((640, 360), (inspection.EffectiveWidth, inspection.EffectiveHeight));

            var outDir = Path.Combine(workDir, "out");
            using var processor = new FfmpegHlsVideoProcessor(Options.Create(options), inspector);
            var result = await processor.ProcessAsync(combined, outDir, inspection);

            Assert.True(result.IsSuccess, result.FailureReason);
            Assert.Single(result.Renditions);
            Assert.Equal((640, 360), (result.Renditions[0].Width, result.Renditions[0].Height));

            // Verify poster.webp has 640x360 (from stream 1), NOT 160x160 (attached_pic stream 0)
            using var posterCodec = SkiaSharp.SKCodec.Create(Path.Combine(outDir, "poster.webp"));
            Assert.NotNull(posterCodec);
            Assert.Equal(640, posterCodec!.Info.Width);
            Assert.Equal(360, posterCodec.Info.Height);
            _output.WriteLine($"REV-4A-02 verified: videoStream={inspection.VideoStreamIndex}, audioStream={inspection.AudioStreamIndex}, poster={posterCodec.Info.Width}x{posterCodec.Info.Height}");
        }
        finally { CleanupDir(workDir); }
    }

    [EnvFact("RUN_VIDEO_TOOL_TESTS")]
    public async Task Guards_Oversized_Duration_AudioOnly_Corrupt_WorkspaceCap_And_CancelCleanup_REV_4A_03()
    {
        var workDir = CreateTempDir();
        try
        {
            var baseOptions = CreateDefaultOptions();
            var inspector = new FfprobeVideoInspector(Options.Create(baseOptions));

            // 1. vid05.mp4 (1.74 GiB) -> FileTooLarge without invoking ffprobe/ffmpeg
            var vid05Result = await inspector.InspectAsync(GetDatasetPath("vid05.mp4"));
            Assert.False(vid05Result.IsValid);
            Assert.Equal(VideoInspectionFailureReason.FileTooLarge, vid05Result.FailureReason);

            // 2. Duration limit rejection
            var shortDurOpts = CreateDefaultOptions();
            shortDurOpts.MaxDurationSeconds = 10;
            var durRes = await new FfprobeVideoInspector(Options.Create(shortDurOpts)).InspectAsync(GetDatasetPath("vid06.mp4"));
            Assert.False(durRes.IsValid);
            Assert.Equal(VideoInspectionFailureReason.DurationTooLong, durRes.FailureReason);

            // 3. Audio-only MP4 rejected
            var audioOnlyPath = Path.Combine(workDir, "audio_only.mp4");
            await RunFfmpegHelperAsync(
                baseOptions.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=2 -c:a aac \"{audioOnlyPath}\"");
            var audioRes = await inspector.InspectAsync(audioOnlyPath);
            Assert.False(audioRes.IsValid);
            Assert.Equal(VideoInspectionFailureReason.NoVideoStream, audioRes.FailureReason);

            // 4. Corrupt header rejected
            var corruptPath = Path.Combine(workDir, "corrupt.mp4");
            await File.WriteAllBytesAsync(corruptPath, "not-a-real-mp4-payload-corrupt-header"u8.ToArray());
            var corruptRes = await inspector.InspectAsync(corruptPath);
            Assert.False(corruptRes.IsValid);
            Assert.Equal(VideoInspectionFailureReason.InvalidOrCorrupt, corruptRes.FailureReason);

            // 5. Workspace output cap early-kill + partial output cleanup (preserving sentinel & source)
            var capOpts = CreateDefaultOptions();
            capOpts.MaxTempWorkspaceBytes = 100 * 1024;
            capOpts.WorkspacePollIntervalMs = 25;
            using var capProcessor = new FfmpegHlsVideoProcessor(Options.Create(capOpts), inspector);
            var capOutDir = Path.Combine(workDir, "cap-out");
            Directory.CreateDirectory(capOutDir);
            var capSentinel = Path.Combine(capOutDir, "keep-me.txt");
            await File.WriteAllTextAsync(capSentinel, "keep");

            var capRes = await capProcessor.ProcessAsync(GetDatasetPath("vid06.mp4"), capOutDir);
            Assert.False(capRes.IsSuccess);
            Assert.Equal("WorkspaceLimitExceeded", capRes.FailureCode);
            Assert.True(File.Exists(capSentinel));
            Assert.False(Directory.Exists(Path.Combine(capOutDir, "720p")));
            Assert.False(Directory.Exists(Path.Combine(capOutDir, "360p")));
            Assert.False(File.Exists(Path.Combine(capOutDir, "master.m3u8")));

            // 6. Cancellation kills process tree and cleans partial outputs
            using var cancelProcessor = new FfmpegHlsVideoProcessor(Options.Create(baseOptions), inspector);
            var cancelOutDir = Path.Combine(workDir, "cancel-out");
            Directory.CreateDirectory(cancelOutDir);
            var cancelSentinel = Path.Combine(cancelOutDir, "keep-me.txt");
            await File.WriteAllTextAsync(cancelSentinel, "keep");

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await cancelProcessor.ProcessAsync(GetDatasetPath("vid02.mp4"), cancelOutDir, ct: cts.Token));

            Assert.True(File.Exists(cancelSentinel));
            Assert.False(Directory.Exists(Path.Combine(cancelOutDir, "720p")));
            Assert.False(Directory.Exists(Path.Combine(cancelOutDir, "360p")));
            Assert.False(File.Exists(Path.Combine(cancelOutDir, "master.m3u8")));
        }
        finally { CleanupDir(workDir); }
    }

    private static VideoInspectionResult CreateFakeInspection(
        int width,
        int height,
        double avgFps,
        double nomFps,
        bool isVfr,
        double duration = 10.0,
        int videoIdx = 0,
        int? audioIdx = 1) =>
        new(
            IsValid: true,
            FailureReason: VideoInspectionFailureReason.None,
            Detail: null,
            FileSizeBytes: 1_000_000,
            ContainerFormat: "mov,mp4",
            VideoCodec: "h264",
            VideoProfile: "High",
            PixelFormat: "yuv420p",
            RawWidth: width,
            RawHeight: height,
            RotationDegrees: 0,
            EffectiveWidth: width,
            EffectiveHeight: height,
            DurationSeconds: duration,
            AverageFrameRate: avgFps,
            NominalFrameRate: nomFps,
            IsVariableFrameRate: isVfr,
            VideoBitrateBps: 1_000_000,
            OverallBitrateBps: 1_128_000,
            VideoStreamIndex: videoIdx,
            HasAudio: audioIdx.HasValue,
            AudioStreamIndex: audioIdx,
            AudioCodec: audioIdx.HasValue ? "aac" : null,
            AudioChannels: audioIdx.HasValue ? 2 : null,
            AudioSampleRate: audioIdx.HasValue ? 48000 : null,
            AudioBitrateBps: audioIdx.HasValue ? 128_000 : null);

    private void LogMetrics(string label, VideoProcessingResult r)
    {
        var srcBytes = r.Inspection?.FileSizeBytes ?? 0;
        var ratio = srcBytes > 0 ? (double)r.TotalOutputBytes / srcBytes : 0;
        var rungs = string.Join(", ", r.Renditions.Select(x => $"{x.Name}({x.Width}x{x.Height}, segs={x.Segments.Count}, dur={x.TotalDurationSeconds:F2}s)"));
        _output.WriteLine(
            $"METRICS | {label} | src={srcBytes} B | out={r.TotalOutputBytes} B | ratio={ratio:F2}x | elapsed={r.ElapsedMs} ms | fps={r.TargetFps} | rungs=[{rungs}]");
    }

    private static VideoProcessingOptions CreateDefaultOptions() => new()
    {
        FfmpegExecutablePath = ResolveTool("ffmpeg"),
        FfprobeExecutablePath = ResolveTool("ffprobe")
    };

    private static string ResolveTool(string name)
    {
        var exeName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", exeName)
        };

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
