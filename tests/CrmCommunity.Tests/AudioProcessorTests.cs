using System.Diagnostics;
using System.Security.Cryptography;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace CrmCommunity.Tests;

public sealed class AudioProcessorTests
{
    private readonly ITestOutputHelper _output;

    public AudioProcessorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // =========================================================================
    // Pure Unit Tests (CI-safe: zero FFmpeg)
    // =========================================================================

    [Fact]
    public void AudioProcessingOptions_Defaults_06C_U1()
    {
        var opts = new AudioProcessingOptions();

        Assert.Equal(AudioProcessingOptions.DefaultProfileId, opts.ProfileId);
        Assert.Equal(AudioProcessingOptions.DefaultProfileVersion, opts.ProfileVersion);
        Assert.Equal(25 * 1024 * 1024, opts.MaxInputSizeBytes);
        Assert.Equal(100 * 1024 * 1024, opts.MaxVideoExtractionInputSizeBytes);
        Assert.Equal(300, opts.MaxDurationSeconds);
        Assert.Equal(60, opts.ProcessingDeadlineSeconds);
        Assert.Equal(2, opts.MaxConcurrentJobs);
        Assert.Equal(64 * 1024 * 1024, opts.MaxTempWorkspaceBytes);
        Assert.Equal(256 * 1024, opts.MaxSubprocessLogBytes);
        Assert.Equal(15, opts.FfprobeTimeoutSeconds);
        Assert.Equal(48, opts.TargetBitrateKbps);
        Assert.Equal(1, opts.CanonicalChannels);
        Assert.Equal(48000, opts.CanonicalSampleRate);
        Assert.Equal(64.0, opts.PreserveMaxAverageBitrateKbps);
        Assert.Equal(320, opts.WaveformPeakCount);
        Assert.Equal(8000, opts.WaveformSampleRate);
    }

    [Fact]
    public void FfprobeAudioInspector_ParseJson_AcceptsFiveFamiliesAndAttachedCoverArt_06C_U2()
    {
        var opts = new AudioProcessingOptions();

        var cases = new (string Format, string Codec, string? DocType, AudioInputFamily Expected)[]
        {
            ("matroska,webm", "opus", "webm", AudioInputFamily.WebmOpus),
            ("ogg", "opus", null, AudioInputFamily.OggOpus),
            ("mp3", "mp3", null, AudioInputFamily.Mp3),
            ("mov,mp4,m4a,3gp,3g2,mj2", "aac", null, AudioInputFamily.M4aAac),
            ("aac", "aac", null, AudioInputFamily.M4aAac),
            ("wav", "pcm_s16le", null, AudioInputFamily.WavPcm)
        };

        foreach (var c in cases)
        {
            var json = JsonProbe(c.Format, c.Codec);
            var parsed = FfprobeAudioInspector.ParseFfprobeJson(json, 16_000, opts, c.DocType);
            Assert.True(parsed.Inspection.IsValid, $"{c.Format}: {parsed.Inspection.Detail}");
            Assert.False(parsed.NeedsDurationMeasurement);
            Assert.Equal(c.Expected, parsed.Inspection.InputFamily);
            Assert.Equal(c.Codec, parsed.Inspection.Codec);
            Assert.Equal(2.0, parsed.Inspection.DurationSeconds);
            Assert.True(parsed.Inspection.HasReliableDurationMetadata);
            Assert.Equal(64.0, parsed.Inspection.AverageBitrateKbps, 3);
        }

        const string attachedPicJson = """
        {
          "format": { "format_name": "mp3", "duration": "2.0" },
          "streams": [
            {
              "index": 0,
              "codec_type": "video",
              "codec_name": "mjpeg",
              "width": 160,
              "height": 160,
              "disposition": { "attached_pic": 1 }
            },
            {
              "index": 1,
              "codec_type": "audio",
              "codec_name": "mp3",
              "channels": 2,
              "sample_rate": "44100",
              "bit_rate": "128000"
            }
          ]
        }
        """;

        var cover = FfprobeAudioInspector.ParseFfprobeJson(attachedPicJson, 32_000, opts, null);
        Assert.True(cover.Inspection.IsValid, cover.Inspection.Detail);
        Assert.Equal(AudioInputFamily.Mp3, cover.Inspection.InputFamily);
        Assert.Equal(1, cover.Inspection.AudioStreamIndex);
        Assert.Equal(1, cover.Inspection.AudioStreamCount);
        Assert.True(cover.Inspection.HasAttachedCoverArt);
    }

    [Fact]
    public void FfprobeAudioInspector_ParseJson_RejectsVideoUnsupportedCorruptLimitsAndFlagsUnknownDuration_06C_U3()
    {
        var opts = new AudioProcessingOptions();

        // Real video stream is rejected even when audio is present.
        const string realVideoJson = """
        {
          "format": { "format_name": "mov,mp4,m4a,3gp,3g2,mj2", "duration": "2.0" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "h264", "disposition": { "attached_pic": 0 } },
            { "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "sample_rate": "44100" }
          ]
        }
        """;
        var realVideo = FfprobeAudioInspector.ParseFfprobeJson(realVideoJson, 10_000, opts, null);
        Assert.False(realVideo.Inspection.IsValid);
        Assert.Equal(AudioInspectionFailureReason.RealVideoStream, realVideo.Inspection.FailureReason);

        // Matroska is not WebM and is rejected.
        var mkv = FfprobeAudioInspector.ParseFfprobeJson(JsonProbe("matroska,webm", "opus"), 10_000, opts, "matroska");
        Assert.False(mkv.Inspection.IsValid);
        Assert.Equal(AudioInspectionFailureReason.UnsupportedFormat, mkv.Inspection.FailureReason);

        // Codec mismatch is rejected.
        var vorbis = FfprobeAudioInspector.ParseFfprobeJson(JsonProbe("ogg", "vorbis"), 10_000, opts, null);
        Assert.False(vorbis.Inspection.IsValid);
        Assert.Equal(AudioInspectionFailureReason.UnsupportedFormat, vorbis.Inspection.FailureReason);

        var wavMp3 = FfprobeAudioInspector.ParseFfprobeJson(JsonProbe("wav", "mp3"), 10_000, opts, null);
        Assert.False(wavMp3.Inspection.IsValid);
        Assert.Equal(AudioInspectionFailureReason.UnsupportedFormat, wavMp3.Inspection.FailureReason);

        // Cover-art-only container has no audio stream.
        const string coverOnlyJson = """
        {
          "format": { "format_name": "mp3", "duration": "2.0" },
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "mjpeg", "disposition": { "attached_pic": 1 } }
          ]
        }
        """;
        var noAudio = FfprobeAudioInspector.ParseFfprobeJson(coverOnlyJson, 10_000, opts, null);
        Assert.False(noAudio.Inspection.IsValid);
        Assert.Equal(AudioInspectionFailureReason.NoAudioStream, noAudio.Inspection.FailureReason);

        // Corrupt JSON.
        var corrupt = FfprobeAudioInspector.ParseFfprobeJson("{not-json", 10_000, opts, null);
        Assert.False(corrupt.Inspection.IsValid);
        Assert.Equal(AudioInspectionFailureReason.InvalidOrCorrupt, corrupt.Inspection.FailureReason);

        // Over-duration metadata is rejected.
        var tooLong = FfprobeAudioInspector.ParseFfprobeJson(JsonProbe("wav", "pcm_s16le", duration: "301.0"), 10_000, opts, null);
        Assert.False(tooLong.Inspection.IsValid);
        Assert.Equal(AudioInspectionFailureReason.DurationTooLong, tooLong.Inspection.FailureReason);

        // Missing duration metadata requires bounded measurement and is never treated as zero.
        var unknown = FfprobeAudioInspector.ParseFfprobeJson(JsonProbe("matroska,webm", "opus", duration: null), 10_000, opts, "webm");
        Assert.True(unknown.Inspection.IsValid, unknown.Inspection.Detail);
        Assert.True(unknown.NeedsDurationMeasurement);
        Assert.False(unknown.Inspection.HasReliableDurationMetadata);
        Assert.True(double.IsNaN(unknown.Inspection.DurationSeconds));
    }

    [Fact]
    public void FfprobeAudioInspector_ExtractionModeSelectsDefaultValidAudioAndKeepsOrdinaryModeStrict_06D_X()
    {
        var options = new AudioProcessingOptions();
        const string video = """
            {"format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"4.0"},"streams":[
              {"index":0,"codec_type":"video","codec_name":"h264","disposition":{"attached_pic":0}},
              {"index":1,"codec_type":"audio","codec_name":"aac","channels":2,"sample_rate":"44100","duration":"3.8","disposition":{"default":0}},
              {"index":2,"codec_type":"audio","codec_name":"aac","channels":2,"sample_rate":"48000","duration":"3.9","disposition":{"default":1}},
              {"index":3,"codec_type":"subtitle","codec_name":"mov_text"}]}
            """;

        var extracted = FfprobeAudioInspector.ParseFfprobeJson(
            video, 100_000, options, null, AudioInputMode.VideoExtraction).Inspection;
        Assert.True(extracted.IsValid, extracted.Detail);
        Assert.Equal(2, extracted.AudioStreamIndex);
        Assert.Equal(2, extracted.AudioStreamCount);
        Assert.Equal(3.9, extracted.DurationSeconds);
        Assert.Equal(4.0, extracted.SourceDurationSeconds);
        Assert.Equal(AudioInputFamily.Unknown, extracted.InputFamily);
        var noDefault = video.Replace("\"default\":1", "\"default\":0", StringComparison.Ordinal);
        Assert.Equal(
            1,
            FfprobeAudioInspector.ParseFfprobeJson(noDefault, 100_000, options, null, AudioInputMode.VideoExtraction).Inspection.AudioStreamIndex);

        var ordinary = FfprobeAudioInspector.ParseFfprobeJson(video, 100_000, options, null).Inspection;
        Assert.Equal(AudioInspectionFailureReason.RealVideoStream, ordinary.FailureReason);
        var noAudio = video.Replace(
            "{\"index\":1,\"codec_type\":\"audio\",\"codec_name\":\"aac\",\"channels\":2,\"sample_rate\":\"44100\",\"duration\":\"3.8\",\"disposition\":{\"default\":0}},",
            string.Empty,
            StringComparison.Ordinal)
            .Replace(
                "{\"index\":2,\"codec_type\":\"audio\",\"codec_name\":\"aac\",\"channels\":2,\"sample_rate\":\"48000\",\"duration\":\"3.9\",\"disposition\":{\"default\":1}},",
                string.Empty,
                StringComparison.Ordinal);
        Assert.Equal(
            AudioInspectionFailureReason.NoAudioStream,
            FfprobeAudioInspector.ParseFfprobeJson(noAudio, 100_000, options, null, AudioInputMode.VideoExtraction).Inspection.FailureReason);
        var tooLong = video.Replace("\"duration\":\"4.0\"", "\"duration\":\"301.0\"", StringComparison.Ordinal);
        Assert.Equal(
            AudioInspectionFailureReason.DurationTooLong,
            FfprobeAudioInspector.ParseFfprobeJson(tooLong, 100_000, options, null, AudioInputMode.VideoExtraction).Inspection.FailureReason);
    }

    [Fact]
    public void FfmpegAudioProcessor_DecisionsArgumentsWaveformAndBoundaryParsing_06C_U4()
    {
        var opts = new AudioProcessingOptions();
        var canonical = CreateInspection();
        Assert.True(FfmpegAudioProcessor.ShouldPreserve(canonical, opts));
        Assert.False(FfmpegAudioProcessor.ShouldPreserve(canonical with { AverageBitrateKbps = 65 }, opts));
        Assert.False(FfmpegAudioProcessor.ShouldPreserve(canonical with { HasReliableDurationMetadata = false }, opts));
        Assert.False(FfmpegAudioProcessor.ShouldPreserve(canonical with { InputFamily = AudioInputFamily.OggOpus }, opts));
        Assert.False(FfmpegAudioProcessor.ShouldPreserve(canonical with { Channels = 2 }, opts));
        Assert.False(FfmpegAudioProcessor.ShouldPreserve(canonical with { HasAttachedCoverArt = true }, opts));
        Assert.False(FfmpegAudioProcessor.ShouldPreserve(canonical with { AudioStreamCount = 2 }, opts));

        var sourceWithSpecialChars = "C:\\tmp\\audio file \"quoted\" & safe.wav";
        var transcode = FfmpegAudioProcessor.BuildTranscodeArguments(
            sourceWithSpecialChars,
            canonical with { AudioStreamIndex = 2 },
            "C:\\tmp\\out\\audio.webm",
            opts);
        Assert.Contains(sourceWithSpecialChars, transcode);
        Assert.Contains("-xerror", transcode);
        Assert.Equal("explode", transcode[Array.IndexOf(transcode.ToArray(), "-err_detect") + 1]);
        Assert.Equal("0:2", transcode[Array.IndexOf(transcode.ToArray(), "-map") + 1]);
        Assert.Equal("libopus", transcode[Array.IndexOf(transcode.ToArray(), "-c:a") + 1]);
        Assert.Equal("1", transcode[Array.IndexOf(transcode.ToArray(), "-ac") + 1]);
        Assert.Equal("48000", transcode[Array.IndexOf(transcode.ToArray(), "-ar") + 1]);
        Assert.Equal("48k", transcode[Array.IndexOf(transcode.ToArray(), "-b:a") + 1]);
        Assert.Equal("on", transcode[Array.IndexOf(transcode.ToArray(), "-vbr") + 1]);
        Assert.Equal("webm", transcode[Array.IndexOf(transcode.ToArray(), "-f") + 1]);
        Assert.Equal("C:\\tmp\\out\\audio.webm", transcode[^1]);

        var decode = FfmpegAudioProcessor.BuildDecodeVerifyArguments("C:\\tmp\\out\\audio.webm", 0);
        Assert.Contains("-xerror", decode);
        Assert.Equal("explode", decode[Array.IndexOf(decode.ToArray(), "-err_detect") + 1]);
        Assert.Equal("null", decode[Array.IndexOf(decode.ToArray(), "-f") + 1]);

        var waveArgs = FfmpegAudioProcessor.BuildWaveformArguments("C:\\tmp\\out\\audio.webm", 8000, 300);
        Assert.Equal("s16le", waveArgs[Array.IndexOf(waveArgs.ToArray(), "-f") + 1]);
        Assert.Equal("8000", waveArgs[Array.IndexOf(waveArgs.ToArray(), "-ar") + 1]);
        Assert.Equal("pipe:1", waveArgs[^1]);

        var probeArgs = FfprobeAudioInspector.BuildProbeArguments(sourceWithSpecialChars);
        Assert.Equal(sourceWithSpecialChars, probeArgs[^1]);
        Assert.Contains("-show_streams", probeArgs);
        var measureArgs = FfprobeAudioInspector.BuildDurationMeasureArguments(sourceWithSpecialChars, 1, 300);
        Assert.Equal(sourceWithSpecialChars, measureArgs[Array.IndexOf(measureArgs.ToArray(), "-i") + 1]);
        Assert.Equal("0:1", measureArgs[Array.IndexOf(measureArgs.ToArray(), "-map") + 1]);
        Assert.Equal("301", measureArgs[Array.IndexOf(measureArgs.ToArray(), "-t") + 1]);

        var peaks = FfmpegAudioProcessor.ComputeWaveformPeaks([0, 1000, -32768, 32767, 16384, -8192], 3);
        Assert.Equal(3, peaks.Length);
        Assert.Equal(1000f / 32768f, peaks[0], 5);
        Assert.Equal(1f, peaks[1], 5);
        Assert.Equal(0.5f, peaks[2], 5);
        var empty = FfmpegAudioProcessor.ComputeWaveformPeaks([], 5);
        Assert.Equal(5, empty.Length);
        Assert.All(empty, p => Assert.Equal(0f, p));

        Assert.Equal(2.0, FfprobeAudioInspector.ParseProgressDuration("out_time_us=2000000\nprogress=end"), 3);
        Assert.Equal(3.5, FfprobeAudioInspector.ParseProgressDuration("out_time_us=N/A\nout_time=00:00:03.500000"), 3);

        var ebmlWebm = new byte[]
        {
            0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81,
            0x01, 0x42, 0xF2, 0x81, 0x04, 0x42, 0xF3, 0x81, 0x08, 0x42, 0x82, 0x84,
            0x77, 0x65, 0x62, 0x6D, 0x42, 0x87, 0x81, 0x04, 0x42, 0x85, 0x81, 0x02
        };
        Assert.Equal("webm", FfprobeAudioInspector.ParseEbmlDocType(ebmlWebm));
        ebmlWebm[24] = (byte)'x';
        Assert.Equal("xebm", FfprobeAudioInspector.ParseEbmlDocType(ebmlWebm));
    }

    [Fact]
    public async Task FfmpegAudioProcessor_ConcurrencyGate_LimitsParallelWork_06C_U5()
    {
        var inspector = new BlockingInspector();
        var opts = new AudioProcessingOptions { MaxConcurrentJobs = 1, ProcessingDeadlineSeconds = 60 };
        using var processor = new FfmpegAudioProcessor(Options.Create(opts), inspector);
        var root = CreateTempDir();
        try
        {
            var source = Path.Combine(root, "source.wav");
            var first = processor.ProcessAsync(source, Path.Combine(root, "out1"));
            await inspector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, inspector.Calls);

            using var secondCts = new CancellationTokenSource();
            var second = processor.ProcessAsync(source, Path.Combine(root, "out2"), secondCts.Token);
            await Task.Delay(100);
            Assert.Equal(1, inspector.Calls);

            secondCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

            inspector.Release.TrySetResult(true);
            var firstResult = await first;
            Assert.False(firstResult.IsSuccess);
            Assert.Equal(1, inspector.Calls);

            var third = await processor.ProcessAsync(source, Path.Combine(root, "out3"));
            Assert.False(third.IsSuccess);
            Assert.Equal(2, inspector.Calls);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task FfmpegAudioProcessor_InputInspectionUsesSameConcurrencyGateAndHonorsCancellation_06D_R1()
    {
        var inspector = new BlockingInspector();
        var opts = new AudioProcessingOptions { MaxConcurrentJobs = 1, ProcessingDeadlineSeconds = 30 };
        using var processor = new FfmpegAudioProcessor(Options.Create(opts), inspector);
        var root = CreateTempDir();
        try
        {
            var source = Path.Combine(root, "source.wav");
            await File.WriteAllBytesAsync(source, [1]);
            var first = processor.InspectAsync(source, new string('a', 64), 1);
            await inspector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, inspector.Calls);

            using var secondCts = new CancellationTokenSource();
            var second = processor.InspectAsync(source, new string('b', 64), 1, secondCts.Token);
            await Task.Delay(50);
            Assert.Equal(1, inspector.Calls);
            secondCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

            inspector.Release.TrySetResult(true);
            await Assert.ThrowsAsync<InvalidDataException>(() => first);
            Assert.Equal(1, inspector.Calls);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task FfmpegAudioProcessor_InspectionConsumesSharedProcessingDeadline_06D_R1()
    {
        var inspector = new BlockingInspector();
        var opts = new AudioProcessingOptions { MaxConcurrentJobs = 1, ProcessingDeadlineSeconds = 1 };
        using var processor = new FfmpegAudioProcessor(Options.Create(opts), inspector);
        var root = CreateTempDir();
        try
        {
            var source = Path.Combine(root, "source.wav");
            await File.WriteAllBytesAsync(source, [1]);
            var inspection = processor.InspectAsync(source, new string('a', 64), 1);
            await inspector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            inspector.Release.TrySetResult(true);
            CleanupDir(root);
        }
    }

    // =========================================================================
    // Env-Gated FFmpeg Tool Tests (Require RUN_AUDIO_TOOL_TESTS=1)
    // =========================================================================

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task ProcessAsync_FiveInputFamilies_TranscodeToCanonicalProfileWithWaveform_06C_I1()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var inspector = new FfprobeAudioInspector(Options.Create(options));
            using var processor = new FfmpegAudioProcessor(Options.Create(options), inspector);

            var fixtures = new (string Name, string Extension, AudioInputFamily ExpectedFamily, string Args)[]
            {
                ("webm", "webm", AudioInputFamily.WebmOpus,
                    "-f lavfi -i sine=frequency=440:duration=2 -c:a libopus -b:a 64k -ac 2 -ar 48000 -f webm"),
                ("ogg", "ogg", AudioInputFamily.OggOpus,
                    "-f lavfi -i sine=frequency=440:duration=2 -c:a libopus -b:a 64k -ac 2 -ar 48000 -f ogg"),
                ("mp3", "mp3", AudioInputFamily.Mp3,
                    "-f lavfi -i sine=frequency=440:duration=2 -c:a libmp3lame -b:a 96k -ac 2 -ar 44100"),
                ("m4a", "m4a", AudioInputFamily.M4aAac,
                    "-f lavfi -i sine=frequency=440:duration=2 -c:a aac -b:a 96k -ac 2 -ar 44100 -f mp4"),
                ("wav", "wav", AudioInputFamily.WavPcm,
                    "-f lavfi -i sine=frequency=440:duration=2 -c:a pcm_s16le -ac 2 -ar 44100")
            };

            foreach (var fixture in fixtures)
            {
                var sourcePath = Path.Combine(workDir, $"source-{fixture.Name}.{fixture.Extension}");
                await RunFfmpegHelperAsync(options.FfmpegExecutablePath, $"-y -hide_banner -loglevel error {fixture.Args} \"{sourcePath}\"");
                var sourceHashBefore = await Sha256FileAsync(sourcePath);
                var outDir = Path.Combine(workDir, $"out-{fixture.Name}");

                var result = await processor.ProcessAsync(sourcePath, outDir);
                Assert.True(result.IsSuccess, $"{fixture.Name}: {result.FailureCode} | {result.FailureReason}");
                Assert.Equal(AudioProcessingStrategy.Transcode, result.Strategy);
                Assert.Equal(options.ProfileId, result.ProfileId);
                Assert.Equal(options.ProfileVersion, result.ProfileVersion);
                Assert.Equal($"source-{fixture.Name}", Path.GetFileNameWithoutExtension(sourcePath));
                Assert.Equal(fixture.ExpectedFamily, result.Inspection!.InputFamily);

                var expectedOutputPath = Path.Combine(outDir, FfmpegAudioProcessor.OutputFileName);
                Assert.Equal(expectedOutputPath, result.OutputPath);
                Assert.True(File.Exists(result.OutputPath));
                Assert.Equal("webm", result.OutputFormat);
                Assert.Equal("opus", result.OutputCodec);
                Assert.Equal(1, result.OutputChannels);
                Assert.Equal(48000, result.OutputSampleRate);
                Assert.InRange(result.OutputDurationSeconds, 1.5, 2.5);
                Assert.Equal(new FileInfo(result.OutputPath!).Length, result.OutputBytes);
                Assert.True(result.ElapsedMs >= 0);
                Assert.Single(Directory.GetFiles(outDir));

                Assert.NotNull(result.Waveform);
                Assert.Equal(options.WaveformPeakCount, result.Waveform!.Peaks.Count);
                Assert.InRange(result.Waveform.DurationSeconds, 1.5, 2.5);
                Assert.Contains(result.Waveform.Peaks, p => p > 0.01f);
                Assert.All(result.Waveform.Peaks, p => Assert.InRange(p, 0f, 1f));

                var outputInspection = await inspector.InspectAsync(result.OutputPath!);
                Assert.True(outputInspection.IsValid, outputInspection.Detail);
                Assert.Equal(AudioInputFamily.WebmOpus, outputInspection.InputFamily);
                Assert.Equal("opus", outputInspection.Codec);
                Assert.Equal(1, outputInspection.Channels);
                Assert.Equal(48000, outputInspection.SampleRate);
                Assert.True(outputInspection.HasReliableDurationMetadata);

                Assert.True(File.Exists(sourcePath));
                Assert.Equal(sourceHashBefore, await Sha256FileAsync(sourcePath));
                _output.WriteLine($"06C-I1 {fixture.Name} -> {result.OutputBytes} B, duration={result.OutputDurationSeconds:F3}s, peaks={result.Waveform.Peaks.Count}, elapsed={result.ElapsedMs}ms");
            }
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task VideoExtraction_MapsSelectedAudioOnlyAndRejectsOrdinaryVideoAndInvalidInputs_06D_X()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var inspector = new FfprobeAudioInspector(Options.Create(options));
            using var processor = new FfmpegAudioProcessor(Options.Create(options), inspector);
            var source = Path.Combine(workDir, "two-audio.mp4");
            await RunFfmpegHelperAsync(options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i color=c=blue:s=320x240:r=24:d=4 -f lavfi -i sine=frequency=440:duration=4 -f lavfi -i sine=frequency=880:duration=4 -map 0:v -map 1:a -map 2:a -c:v mpeg4 -c:a aac -disposition:a:0 0 -disposition:a:1 default -shortest \"{source}\"");
            var sourceSize = new FileInfo(source).Length;
            var ordinary = await inspector.InspectAsync(source);
            Assert.Equal(AudioInspectionFailureReason.RealVideoStream, ordinary.FailureReason);

            var prepared = await processor.InspectAsync(source, await Sha256FileAsync(source), sourceSize, AudioInputMode.VideoExtraction);
            Assert.True(prepared.Inspection.IsValid, prepared.Inspection.Detail);
            Assert.Equal(2, prepared.Inspection.AudioStreamIndex);
            Assert.Equal(AudioInputMode.VideoExtraction, prepared.InputMode);
            var outputDir = Path.Combine(workDir, "extract-output");
            var result = await processor.ProcessAsync(source, outputDir, prepared, AudioInputMode.VideoExtraction);
            Assert.True(result.IsSuccess, $"{result.FailureCode} | {result.FailureReason}");
            Assert.Equal(AudioProcessingStrategy.Transcode, result.Strategy);
            Assert.Equal("webm", result.OutputFormat);
            Assert.Equal("opus", result.OutputCodec);
            Assert.Equal(1, result.OutputChannels);
            Assert.Equal(48000, result.OutputSampleRate);
            Assert.InRange(result.OutputDurationSeconds, 3.5, 4.5);
            Assert.NotNull(result.Waveform);
            Assert.Contains(result.Waveform!.Peaks, peak => peak > 0.01f);
            Assert.Single(Directory.GetFiles(outputDir));
            var canonicalInspection = await inspector.InspectAsync(result.OutputPath!);
            Assert.True(canonicalInspection.IsValid, canonicalInspection.Detail);
            Assert.False(canonicalInspection.HasAttachedCoverArt);
            Assert.Equal(1, canonicalInspection.AudioStreamCount);
            Assert.True(File.Exists(source));
            _output.WriteLine($"06D-X extraction fixture: source={sourceSize} B, canonical={result.OutputBytes} B, ratio={(double)result.OutputBytes / sourceSize:P2}");

            foreach (var fixture in new[]
                     {
                         (Name: "video-webm", Extension: "webm", Args: "-c:v libvpx -deadline realtime -cpu-used 8 -c:a libopus -f webm"),
                         (Name: "video-mov", Extension: "mov", Args: "-c:v mpeg4 -c:a aac -f mov")
                     })
            {
                var fixturePath = Path.Combine(workDir, $"{fixture.Name}.{fixture.Extension}");
                await RunFfmpegHelperAsync(options.FfmpegExecutablePath,
                    $"-y -hide_banner -loglevel error -f lavfi -i color=c=red:s=160x120:r=12:d=2 -f lavfi -i sine=frequency=700:duration=2 -map 0:v -map 1:a {fixture.Args} -shortest \"{fixturePath}\"");
                var fixturePrepared = await processor.InspectAsync(
                    fixturePath, await Sha256FileAsync(fixturePath), new FileInfo(fixturePath).Length, AudioInputMode.VideoExtraction);
                Assert.True(fixturePrepared.Inspection.IsValid, $"{fixture.Name}: {fixturePrepared.Inspection.Detail}");
                var fixtureResult = await processor.ProcessAsync(
                    fixturePath, Path.Combine(workDir, $"out-{fixture.Name}"), fixturePrepared, AudioInputMode.VideoExtraction);
                Assert.True(fixtureResult.IsSuccess, $"{fixture.Name}: {fixtureResult.FailureCode} | {fixtureResult.FailureReason}");
                Assert.Equal("opus", fixtureResult.OutputCodec);
                Assert.Equal(1, fixtureResult.Inspection!.AudioStreamCount);
            }

            var noAudio = Path.Combine(workDir, "no-audio.mp4");
            await RunFfmpegHelperAsync(options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i color=c=black:s=160x120:r=12:d=2 -c:v mpeg4 \"{noAudio}\"");
            var noAudioInspection = await processor.InspectAsync(noAudio, await Sha256FileAsync(noAudio), new FileInfo(noAudio).Length, AudioInputMode.VideoExtraction);
            Assert.Equal(AudioInspectionFailureReason.NoAudioStream, noAudioInspection.Inspection.FailureReason);

            var corrupt = Path.Combine(workDir, "corrupt.mov");
            await File.WriteAllBytesAsync(corrupt, [0, 1, 2, 3, 4, 5, 6, 7]);
            var corruptInspection = await processor.InspectAsync(corrupt, await Sha256FileAsync(corrupt), new FileInfo(corrupt).Length, AudioInputMode.VideoExtraction);
            Assert.False(corruptInspection.Inspection.IsValid);

            var oversized = Path.Combine(workDir, "oversized.mp4");
            await using (var file = new FileStream(oversized, FileMode.CreateNew))
                file.SetLength(options.MaxVideoExtractionInputSizeBytes + 1);
            var oversizedInspection = await processor.InspectAsync(oversized, new string('a', 64), new FileInfo(oversized).Length, AudioInputMode.VideoExtraction);
            Assert.Equal(AudioInspectionFailureReason.FileTooLarge, oversizedInspection.Inspection.FailureReason);
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task ProcessAsync_CanonicalPreservedByteIdentical_NonCanonicalTranscodedAndSourceProtected_06C_I2()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var inspector = new FfprobeAudioInspector(Options.Create(options));
            using var processor = new FfmpegAudioProcessor(Options.Create(options), inspector);

            var canonicalPath = Path.Combine(workDir, "canonical.webm");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=2 -c:a libopus -b:a 32k -ac 1 -ar 48000 -f webm \"{canonicalPath}\"");
            var canonicalInspection = await inspector.InspectAsync(canonicalPath);
            Assert.True(canonicalInspection.IsValid, canonicalInspection.Detail);
            Assert.True(canonicalInspection.AverageBitrateKbps <= options.PreserveMaxAverageBitrateKbps);
            var canonicalBytes = await File.ReadAllBytesAsync(canonicalPath);
            var canonicalHash = await Sha256FileAsync(canonicalPath);

            var outDir = Path.Combine(workDir, "out-preserve");
            var preserved = await processor.ProcessAsync(canonicalPath, outDir);
            Assert.True(preserved.IsSuccess, preserved.FailureReason);
            Assert.Equal(AudioProcessingStrategy.Preserve, preserved.Strategy);
            Assert.Equal(canonicalBytes.Length, preserved.OutputBytes);
            var preservedBytes = await File.ReadAllBytesAsync(preserved.OutputPath!);
            Assert.True(canonicalBytes.AsSpan().SequenceEqual(preservedBytes));
            Assert.Equal(canonicalHash, await Sha256FileAsync(canonicalPath));
            Assert.NotNull(preserved.Waveform);
            Assert.Equal(options.WaveformPeakCount, preserved.Waveform!.Peaks.Count);

            // A canonical file named audio.webm in the same output directory must never be overwritten.
            var collisionDir = Path.Combine(workDir, "collision");
            Directory.CreateDirectory(collisionDir);
            var collisionSource = Path.Combine(collisionDir, FfmpegAudioProcessor.OutputFileName);
            File.Copy(canonicalPath, collisionSource);
            var collisionHash = await Sha256FileAsync(collisionSource);
            var collision = await processor.ProcessAsync(collisionSource, collisionDir);
            Assert.False(collision.IsSuccess);
            Assert.Equal("OutputConflictsWithSource", collision.FailureCode);
            Assert.Equal(collisionHash, await Sha256FileAsync(collisionSource));

            // High-bitrate canonical WebM/Opus mono exceeds the trial preserve ceiling -> transcode.
            var highBitratePath = Path.Combine(workDir, "high-bitrate.webm");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=2 -c:a libopus -b:a 128k -ac 1 -ar 48000 -f webm \"{highBitratePath}\"");
            var highInspection = await inspector.InspectAsync(highBitratePath);
            Assert.True(highInspection.IsValid, highInspection.Detail);
            Assert.True(highInspection.AverageBitrateKbps > options.PreserveMaxAverageBitrateKbps);
            var highHash = await Sha256FileAsync(highBitratePath);

            var transcoded = await processor.ProcessAsync(highBitratePath, Path.Combine(workDir, "out-transcode"));
            Assert.True(transcoded.IsSuccess, transcoded.FailureReason);
            Assert.Equal(AudioProcessingStrategy.Transcode, transcoded.Strategy);
            Assert.NotEqual(highInspection.FileSizeBytes, transcoded.OutputBytes);
            Assert.Equal(1, transcoded.OutputChannels);
            Assert.Equal(48000, transcoded.OutputSampleRate);
            Assert.Equal("opus", transcoded.OutputCodec);
            Assert.NotNull(transcoded.Waveform);
            Assert.Equal(highHash, await Sha256FileAsync(highBitratePath));
            _output.WriteLine($"06C-I2 canonical avg={canonicalInspection.AverageBitrateKbps:F1}kbps preserved; high avg={highInspection.AverageBitrateKbps:F1}kbps transcoded to {transcoded.OutputBytes} B");
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task InspectAndProcess_UnknownWebmDuration_MeasuredNotZeroAndBoundedByLimit_06C_I3()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var inspector = new FfprobeAudioInspector(Options.Create(options));
            using var processor = new FfmpegAudioProcessor(Options.Create(options), inspector);

            var noDurationPath = Path.Combine(workDir, "firefox-style.webm");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=2 -c:a libopus -b:a 48k -ac 1 -ar 48000 -f webm -live 1 \"{noDurationPath}\"");

            var inspection = await inspector.InspectAsync(noDurationPath);
            Assert.True(inspection.IsValid, inspection.Detail);
            Assert.Equal(AudioInputFamily.WebmOpus, inspection.InputFamily);
            Assert.False(inspection.HasReliableDurationMetadata);
            Assert.True(inspection.DurationSeconds > 1.5 && inspection.DurationSeconds < 2.5, $"Measured duration {inspection.DurationSeconds}");
            Assert.True(inspection.DurationSeconds > 0);

            var outDir = Path.Combine(workDir, "out-unknown-duration");
            var result = await processor.ProcessAsync(noDurationPath, outDir);
            Assert.True(result.IsSuccess, result.FailureReason);
            Assert.Equal(AudioProcessingStrategy.Transcode, result.Strategy);
            Assert.True(result.OutputDurationSeconds > 1.5);
            Assert.NotNull(result.Waveform);
            var outputInspection = await inspector.InspectAsync(result.OutputPath!);
            Assert.True(outputInspection.IsValid, outputInspection.Detail);
            Assert.True(outputInspection.HasReliableDurationMetadata);

            var shortLimitOptions = CreateDefaultOptions();
            shortLimitOptions.MaxDurationSeconds = 1;
            var shortInspector = new FfprobeAudioInspector(Options.Create(shortLimitOptions));
            var tooLong = await shortInspector.InspectAsync(noDurationPath);
            Assert.False(tooLong.IsValid);
            Assert.Equal(AudioInspectionFailureReason.DurationTooLong, tooLong.FailureReason);

            using var shortProcessor = new FfmpegAudioProcessor(Options.Create(shortLimitOptions), shortInspector);
            var limited = await shortProcessor.ProcessAsync(noDurationPath, Path.Combine(workDir, "out-limited"));
            Assert.False(limited.IsSuccess);
            Assert.Equal("DurationTooLong", limited.FailureCode);
            _output.WriteLine($"06C-I3 measured unknown duration={inspection.DurationSeconds:F3}s -> transcode duration={result.OutputDurationSeconds:F3}s");
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task InspectAndProcess_RejectsMissingEmptyCorruptAndRealVideo_AllowsCoverArtAndContentSniffing_06C_I4()
    {
        var workDir = CreateTempDir();
        try
        {
            var options = CreateDefaultOptions();
            var inspector = new FfprobeAudioInspector(Options.Create(options));
            using var processor = new FfmpegAudioProcessor(Options.Create(options), inspector);

            // Missing and empty files.
            var missing = await inspector.InspectAsync(Path.Combine(workDir, "missing.wav"));
            Assert.Equal(AudioInspectionFailureReason.FileNotFound, missing.FailureReason);
            var emptyPath = Path.Combine(workDir, "empty.mp3");
            await File.WriteAllBytesAsync(emptyPath, []);
            var empty = await inspector.InspectAsync(emptyPath);
            Assert.Equal(AudioInspectionFailureReason.EmptyFile, empty.FailureReason);

            // Non-audio garbage.
            var garbagePath = Path.Combine(workDir, "garbage.wav");
            await File.WriteAllTextAsync(garbagePath, "this is not an audio container at all");
            var garbage = await inspector.InspectAsync(garbagePath);
            Assert.False(garbage.IsValid);
            Assert.Equal(AudioInspectionFailureReason.InvalidOrCorrupt, garbage.FailureReason);

            // Valid MP3 header but corrupted payload: probe may pass, strict decode must reject.
            var goodMp3 = Path.Combine(workDir, "good.mp3");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=2 -c:a libmp3lame -b:a 128k \"{goodMp3}\"");
            var corruptBytes = await File.ReadAllBytesAsync(goodMp3);
            for (var i = (int)(corruptBytes.Length * 0.2); i < (int)(corruptBytes.Length * 0.8); i++)
            {
                corruptBytes[i] = 0xAA;
            }

            var corruptPath = Path.Combine(workDir, "corrupt.mp3");
            await File.WriteAllBytesAsync(corruptPath, corruptBytes);
            var corruptOut = Path.Combine(workDir, "out-corrupt");
            var corruptResult = await processor.ProcessAsync(corruptPath, corruptOut);
            Assert.False(corruptResult.IsSuccess);
            Assert.False(File.Exists(Path.Combine(corruptOut, FfmpegAudioProcessor.OutputFileName)));
            Assert.True(File.Exists(corruptPath));

            // Real video stream disguised with an audio extension.
            var videoPath = Path.Combine(workDir, "real-video.m4a");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i testsrc=size=160x120:rate=10:duration=1 -f lavfi -i sine=frequency=440:duration=1 -c:v libx264 -pix_fmt yuv420p -c:a aac -f mp4 \"{videoPath}\"");
            var videoInspection = await inspector.InspectAsync(videoPath);
            Assert.False(videoInspection.IsValid);
            Assert.Equal(AudioInspectionFailureReason.RealVideoStream, videoInspection.FailureReason);
            var videoResult = await processor.ProcessAsync(videoPath, Path.Combine(workDir, "out-video"));
            Assert.False(videoResult.IsSuccess);
            Assert.Equal("RealVideoStream", videoResult.FailureCode);

            // MP3 with attached cover art is allowed and only audio is emitted.
            var coverPath = Path.Combine(workDir, "cover.mp3");
            var coverJpg = Path.Combine(workDir, "cover.jpg");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i color=c=red:s=160x160:d=1 -frames:v 1 \"{coverJpg}\"");
            await RunFfmpegHelperAsync(
                options.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -i \"{goodMp3}\" -i \"{coverJpg}\" -map 0:a -map 1:v -c:a copy -c:v mjpeg -disposition:v:0 attached_pic -id3v2_version 3 \"{coverPath}\"");
            var coverInspection = await inspector.InspectAsync(coverPath);
            Assert.True(coverInspection.IsValid, coverInspection.Detail);
            Assert.True(coverInspection.HasAttachedCoverArt);
            Assert.Equal(AudioInputFamily.Mp3, coverInspection.InputFamily);
            var coverResult = await processor.ProcessAsync(coverPath, Path.Combine(workDir, "out-cover"));
            Assert.True(coverResult.IsSuccess, coverResult.FailureReason);
            Assert.True(coverResult.Inspection!.HasAttachedCoverArt);
            Assert.Equal(AudioProcessingStrategy.Transcode, coverResult.Strategy);
            var coverOutInspection = await inspector.InspectAsync(coverResult.OutputPath!);
            Assert.True(coverOutInspection.IsValid, coverOutInspection.Detail);
            Assert.False(coverOutInspection.HasAttachedCoverArt);
            Assert.Equal(AudioInputFamily.WebmOpus, coverOutInspection.InputFamily);

            // Content sniffing wins over extension.
            var misnamedPath = Path.Combine(workDir, "actually-mp3.wav");
            File.Copy(goodMp3, misnamedPath);
            var misnamedInspection = await inspector.InspectAsync(misnamedPath);
            Assert.True(misnamedInspection.IsValid, misnamedInspection.Detail);
            Assert.Equal(AudioInputFamily.Mp3, misnamedInspection.InputFamily);
            var misnamedResult = await processor.ProcessAsync(misnamedPath, Path.Combine(workDir, "out-misnamed"));
            Assert.True(misnamedResult.IsSuccess, misnamedResult.FailureReason);
            Assert.Equal(AudioInputFamily.Mp3, misnamedResult.Inspection!.InputFamily);
            Assert.Equal(AudioInputFamily.WebmOpus, (await inspector.InspectAsync(misnamedResult.OutputPath!)).InputFamily);
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task Guards_LimitsDeadlineCancellationWorkspaceAndWaveformFallback_06C_I5()
    {
        var workDir = CreateTempDir();
        try
        {
            var baseOptions = CreateDefaultOptions();
            var baseInspector = new FfprobeAudioInspector(Options.Create(baseOptions));

            var sourceWav = Path.Combine(workDir, "tone.wav");
            await RunFfmpegHelperAsync(
                baseOptions.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=2 -c:a pcm_s16le -ac 2 -ar 44100 \"{sourceWav}\"");
            var sourceHash = await Sha256FileAsync(sourceWav);

            // Size limit.
            var sizeOptions = CreateDefaultOptions();
            sizeOptions.MaxInputSizeBytes = 100;
            using (var sizeProcessor = new FfmpegAudioProcessor(Options.Create(sizeOptions), new FfprobeAudioInspector(Options.Create(sizeOptions))))
            {
                var sizeOut = Path.Combine(workDir, "out-size");
                Directory.CreateDirectory(sizeOut);
                var sentinel = Path.Combine(sizeOut, "keep-me.txt");
                await File.WriteAllTextAsync(sentinel, "keep");
                var result = await sizeProcessor.ProcessAsync(sourceWav, sizeOut);
                Assert.False(result.IsSuccess);
                Assert.Equal("FileTooLarge", result.FailureCode);
                Assert.True(File.Exists(sentinel));
                Assert.False(File.Exists(Path.Combine(sizeOut, FfmpegAudioProcessor.OutputFileName)));
            }

            // Duration limit.
            var durationOptions = CreateDefaultOptions();
            durationOptions.MaxDurationSeconds = 1;
            using (var durationProcessor = new FfmpegAudioProcessor(Options.Create(durationOptions), new FfprobeAudioInspector(Options.Create(durationOptions))))
            {
                var result = await durationProcessor.ProcessAsync(sourceWav, Path.Combine(workDir, "out-duration"));
                Assert.False(result.IsSuccess);
                Assert.Equal("DurationTooLong", result.FailureCode);
            }

            // Shared processing deadline: immediate deadline fails and preserves unrelated files.
            var deadlineOptions = CreateDefaultOptions();
            deadlineOptions.ProcessingDeadlineSeconds = 0;
            using (var deadlineProcessor = new FfmpegAudioProcessor(Options.Create(deadlineOptions), new FfprobeAudioInspector(Options.Create(deadlineOptions))))
            {
                var deadlineOut = Path.Combine(workDir, "out-deadline");
                Directory.CreateDirectory(deadlineOut);
                var sentinel = Path.Combine(deadlineOut, "keep-me.txt");
                await File.WriteAllTextAsync(sentinel, "keep");
                var result = await deadlineProcessor.ProcessAsync(sourceWav, deadlineOut);
                Assert.False(result.IsSuccess);
                Assert.Equal("ProcessingTimeout", result.FailureCode);
                Assert.True(File.Exists(sentinel));
                Assert.Equal(sentinel, Assert.Single(Directory.GetFiles(deadlineOut)));
            }

            // Workspace cap: partial output is removed, sentinel and source remain.
            var workspaceOptions = CreateDefaultOptions();
            workspaceOptions.MaxTempWorkspaceBytes = 512;
            workspaceOptions.WorkspacePollIntervalMs = 25;
            using (var workspaceProcessor = new FfmpegAudioProcessor(Options.Create(workspaceOptions), new FfprobeAudioInspector(Options.Create(workspaceOptions))))
            {
                var workspaceOut = Path.Combine(workDir, "out-workspace");
                Directory.CreateDirectory(workspaceOut);
                var sentinel = Path.Combine(workspaceOut, "keep-me.txt");
                await File.WriteAllTextAsync(sentinel, "keep");
                var result = await workspaceProcessor.ProcessAsync(sourceWav, workspaceOut);
                Assert.False(result.IsSuccess);
                Assert.Equal("WorkspaceLimitExceeded", result.FailureCode);
                Assert.True(File.Exists(sentinel));
                Assert.Equal(sentinel, Assert.Single(Directory.GetFiles(workspaceOut)));
            }

            // Caller cancellation during a longer transcode kills work and cleans partial output.
            var longSource = Path.Combine(workDir, "long.wav");
            await RunFfmpegHelperAsync(
                baseOptions.FfmpegExecutablePath,
                $"-y -hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=120 -c:a pcm_s16le -ac 2 -ar 44100 \"{longSource}\"");
            using (var cancelProcessor = new FfmpegAudioProcessor(Options.Create(baseOptions), baseInspector))
            {
                var cancelOut = Path.Combine(workDir, "out-cancel");
                Directory.CreateDirectory(cancelOut);
                var sentinel = Path.Combine(cancelOut, "keep-me.txt");
                await File.WriteAllTextAsync(sentinel, "keep");
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    cancelProcessor.ProcessAsync(longSource, cancelOut, cts.Token));
                Assert.True(File.Exists(sentinel));
                Assert.Equal(sentinel, Assert.Single(Directory.GetFiles(cancelOut)));
            }

            // Waveform failure falls back without invalidating valid output; cancellation still propagates.
            var waveformOptions = CreateDefaultOptions();
            waveformOptions.MaxWaveformPcmBytes = 64;
            using (var waveformProcessor = new FfmpegAudioProcessor(Options.Create(waveformOptions), new FfprobeAudioInspector(Options.Create(waveformOptions))))
            {
                var waveformOut = Path.Combine(workDir, "out-waveform");
                Directory.CreateDirectory(waveformOut);
                var sentinel = Path.Combine(waveformOut, "keep-me.txt");
                await File.WriteAllTextAsync(sentinel, "keep");
                var result = await waveformProcessor.ProcessAsync(sourceWav, waveformOut);
                Assert.True(result.IsSuccess, result.FailureReason);
                Assert.Null(result.Waveform);
                Assert.True(File.Exists(result.OutputPath));
                Assert.True(File.Exists(sentinel));
                Assert.Equal(2, Directory.GetFiles(waveformOut).Length);
                Assert.True((await baseInspector.InspectAsync(result.OutputPath!)).IsValid);

                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    waveformProcessor.GenerateWaveformAsync(result.OutputPath!, canceled.Token, canceled.Token));
            }

            Assert.Equal(sourceHash, await Sha256FileAsync(sourceWav));
            _output.WriteLine("06C-I5 limits/deadline/cancellation/workspace/waveform-fallback verified");
        }
        finally
        {
            CleanupDir(workDir);
        }
    }

    private static AudioProcessingOptions CreateDefaultOptions() => new()
    {
        FfmpegExecutablePath = ResolveTool("ffmpeg"),
        FfprobeExecutablePath = ResolveTool("ffprobe")
    };

    private static AudioInspectionResult CreateInspection() => new(
        IsValid: true,
        FailureReason: AudioInspectionFailureReason.None,
        Detail: null,
        FileSizeBytes: 62_500,
        ContainerFormat: "matroska,webm",
        InputFamily: AudioInputFamily.WebmOpus,
        Codec: "opus",
        AudioStreamIndex: 0,
        AudioStreamCount: 1,
        Channels: 1,
        SampleRate: 48000,
        DurationSeconds: 10.0,
        HasReliableDurationMetadata: true,
        AverageBitrateKbps: 50.0,
        StreamBitrateBps: 48_000,
        HasAttachedCoverArt: false);

    private static string JsonProbe(
        string formatName,
        string codec,
        int channels = 2,
        int sampleRate = 48000,
        string? duration = "2.0")
    {
        var durationProp = duration is null ? string.Empty : $",\"duration\":\"{duration}\"";
        var audio = $"{{\"index\":0,\"codec_type\":\"audio\",\"codec_name\":\"{codec}\",\"channels\":{channels},\"sample_rate\":\"{sampleRate}\",\"bit_rate\":\"96000\"}}";
        return $"{{\"format\":{{\"format_name\":\"{formatName}\"{durationProp}}},\"streams\":[{audio}]}}";
    }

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

    private static async Task<string> Sha256FileAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream);
        return Convert.ToHexString(hash);
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "resourcelab-aud-test-" + Guid.NewGuid().ToString("N"));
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
            // Best-effort cleanup.
        }
    }

    private sealed class BlockingInspector : IAudioInspector
    {
        private int _calls;

        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);

        public async Task<AudioInspectionResult> InspectAsync(string sourceFilePath, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(ct);
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.FileNotFound,
                "Synthetic inspector stop after concurrency observation.");
        }
    }
}
