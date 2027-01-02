using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using Microsoft.Extensions.Options;

namespace ResourceLab.AudioBenchmark;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var options = CliOptions.Parse(args);
            if (options.SelfTest)
            {
                RunSelfTests();
                Console.WriteLine("AudioBenchmark self-tests passed.");
                return 0;
            }

            var ffmpeg = ResolveTool("ffmpeg");
            var ffprobe = ResolveTool("ffprobe");
            if (options.PrepareSynthetic)
            {
                await DatasetPreparation.CreateSyntheticAsync(options.DatasetDirectory, ffmpeg);
                Console.WriteLine($"Synthetic non-speech dataset and manifest: {options.DatasetDirectory}");
                return 0;
            }

            if (options.Phase.Equals("B", StringComparison.OrdinalIgnoreCase) &&
                Environment.GetEnvironmentVariable("RUN_AUDIO_BENCHMARK_INTEGRATION") == "1")
            {
                throw new NotSupportedException(
                    "Phase B is fail-closed in this build: the existing application delivery path requires authorized owner-provided integration configuration. No S3/SQL action was attempted. Local Phase A remains available.");
            }

            if (!options.Phase.Equals("A", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Use --phase A for the local benchmark. Phase B is not enabled unless its explicit integration gate is set.");
            }

            var manifestPath = Path.Combine(options.DatasetDirectory, "dataset-manifest.json");
            var manifest = await DatasetPreparation.LoadAsync(manifestPath);
            Directory.CreateDirectory(options.OutputDirectory);
            var result = await LocalBenchmark.RunAsync(manifest, options.DatasetDirectory, options.OutputDirectory, ffmpeg, ffprobe);
            await LocalBenchmark.WriteArtifactsAsync(result, options.OutputDirectory);
            Console.WriteLine($"Local Audio benchmark complete. Runs={result.Runs.Count}; report={options.OutputDirectory}");
            Console.WriteLine($"Synthetic/non-speech inputs: {result.DatasetLimitations}");
            return result.Runs.Any(row => !row.Success && row.Policy != "Original") ? 2 : 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void RunSelfTests()
    {
        if (Summary.ProjectedSavingsBytes(100, 0.25, 1_000) != 25_000 ||
            Summary.ProjectedSavingsBytes(100, 0.25, 10_000) != 250_000)
            throw new InvalidOperationException("Projection calculation regression.");

        var csv = string.Join(",", new string?[] { "simple", "contains,comma", "say \"hi\"", null }.Select(Csv.Encode));
        if (csv != "simple,\"contains,comma\",\"say \"\"hi\"\"\",")
            throw new InvalidOperationException($"CSV escaping regression: {csv}");

        if (Policies.AlwaysTranscodeOptions().PreserveMaxAverageBitrateKbps != 0 ||
            Policies.AdaptiveOptions().PreserveMaxAverageBitrateKbps != 64)
            throw new InvalidOperationException("Policy configuration regression.");
    }

    internal static string ResolveTool(string name)
    {
        var executable = OperatingSystem.IsWindows() ? $"{name}.exe" : name;
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", executable)
        };
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            candidates.Add(Path.Combine(directory, executable));
        return candidates.FirstOrDefault(File.Exists) ?? name;
    }
}

internal sealed record CliOptions(
    string Phase,
    string DatasetDirectory,
    string OutputDirectory,
    bool PrepareSynthetic,
    bool SelfTest)
{
    public static CliOptions Parse(string[] args)
    {
        var cwd = Directory.GetCurrentDirectory();
        var output = Path.Combine(cwd, "benchmark-output", "06e-audio");
        var dataset = Path.Combine(output, "dataset");
        var phase = "A";
        var prepare = false;
        var selfTest = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index].ToLowerInvariant())
            {
                case "--phase" when index + 1 < args.Length: phase = args[++index]; break;
                case "--dataset" when index + 1 < args.Length: dataset = Path.GetFullPath(args[++index]); break;
                case "--output" when index + 1 < args.Length: output = Path.GetFullPath(args[++index]); break;
                case "--prepare-synthetic": prepare = true; break;
                case "--self-test": selfTest = true; break;
                case "--help":
                case "-h":
                    Console.WriteLine("ResourceLab.AudioBenchmark [--phase A] [--dataset DIR] [--output DIR] [--prepare-synthetic] [--self-test]");
                    break;
                default: throw new ArgumentException($"Unknown or incomplete argument: {args[index]}");
            }
        }
        return new CliOptions(phase, Path.GetFullPath(dataset), Path.GetFullPath(output), prepare, selfTest);
    }
}

internal sealed record DatasetManifest(
    List<DatasetSample> Samples,
    List<DatasetSample>? VideoExtractionSamples = null,
    string? DatasetNotice = null);

internal sealed record DatasetSample(
    string SampleId,
    string SourceCategory,
    string FilePath,
    string? ReferenceTranscript = null);

internal sealed record SampleInventory(
    string SampleId,
    string SourceCategory,
    string FilePath,
    string? ReferenceTranscript,
    string Container,
    string Codec,
    double DurationSeconds,
    long FileSizeBytes,
    double BitrateKbps,
    int Channels,
    int SampleRate,
    string Sha256,
    bool IsValid,
    string? RejectionReason);

internal sealed record BenchmarkRun(
    string SampleId,
    string SourceCategory,
    string Policy,
    int Repetition,
    bool Success,
    string? FailureReason,
    string PreserveDecision,
    string DecisionReason,
    long InputBytes,
    long OutputBytes,
    double OutputInputRatio,
    long StorageSavedBytes,
    double StorageSavedPercent,
    double? OutputBitrateKbps,
    double? BytesPerMinute,
    bool? PreservedSha256Equal,
    double InspectionMs,
    double ProcessingMs,
    double? WaveformGenerationMs,
    double TotalWallMs,
    double RealTimeFactor,
    double? SampledFfmpegCpuSeconds,
    double? SampledFfmpegPeakWorkingSetBytes,
    long SampledWorkspacePeakBytes,
    double? OutputDurationSeconds,
    double? DurationDeltaSeconds,
    int? OutputChannels,
    int? OutputSampleRate,
    double? InputClippedSamplePercent,
    double? OutputClippedSamplePercent,
    double? InputNearSilencePercent,
    double? OutputNearSilencePercent,
    bool? OutputProbeAndDecodePassed,
    bool? WaveformValid,
    string? OutputPath,
    string MetricStatus);

internal sealed record ExtractionRun(
    string SampleId,
    string SourceCategory,
    int Repetition,
    bool Success,
    string? FailureReason,
    long InputVideoBytes,
    long OutputAudioBytes,
    double OutputInputRatio,
    double DurationSeconds,
    double InspectionMs,
    double ProcessingMs,
    double TotalWallMs,
    double RealTimeFactor,
    double? SampledFfmpegCpuSeconds,
    double? SampledFfmpegPeakWorkingSetBytes,
    long SampledWorkspacePeakBytes,
    string? OutputPath,
    string MetricStatus);

internal sealed record LocalBenchmarkResult(
    DateTimeOffset GeneratedUtc,
    string ProfileId,
    string ProfileVersion,
    double PreserveCeilingKbps,
    int Repetitions,
    string DatasetLimitations,
    IReadOnlyList<SampleInventory> Samples,
    IReadOnlyList<BenchmarkRun> Runs,
    IReadOnlyList<ExtractionRun> Extractions,
    object Summary,
    object QualityNotes);

internal static class Policies
{
    public static AudioProcessingOptions AdaptiveOptions() => NewOptions(64);
    public static AudioProcessingOptions AlwaysTranscodeOptions() => NewOptions(0);

    private static AudioProcessingOptions NewOptions(double preserveCeiling) => new()
    {
        FfmpegExecutablePath = Program.ResolveTool("ffmpeg"),
        FfprobeExecutablePath = Program.ResolveTool("ffprobe"),
        PreserveMaxAverageBitrateKbps = preserveCeiling,
        MaxConcurrentJobs = 1
    };
}

internal static class DatasetPreparation
{
    private sealed record SyntheticSpec(string Id, string Category, string Extension, string Encoder, int Duration,
        int Rate, int Channels, string Signal, int BitrateKbps);

    private static readonly SyntheticSpec[] Specs =
    [
        new("mic-webm-short", "simulated-browser-microphone", "webm", "libopus", 2, 48000, 1, "tone", 48),
        new("mic-webm-medium", "simulated-browser-microphone", "webm", "libopus", 60, 48000, 1, "noise", 48),
        new("mic-webm-near-limit", "simulated-browser-microphone", "webm", "libopus", 285, 48000, 1, "mixed", 48),
        new("webm-optimized-short", "already-optimized-webm-opus", "webm", "libopus", 2, 48000, 1, "silence-tone", 32),
        new("webm-high-rate", "webm-opus-high-bitrate", "webm", "libopus", 30, 48000, 1, "mixed", 128),
        new("wav-telephone-short", "wav-pcm-telephone", "wav", "pcm_s16le", 2, 16000, 1, "tone", 0),
        new("wav-noisy-medium", "wav-pcm-noise", "wav", "pcm_s16le", 30, 44100, 2, "noise", 0),
        new("wav-high-bitrate", "wav-pcm-high-bitrate", "wav", "pcm_s24le", 60, 48000, 2, "mixed", 0),
        new("wav-near-limit", "wav-pcm-near-limit", "wav", "pcm_s16le", 285, 16000, 1, "silence-tone", 0),
        new("mp3-short", "mp3-synthetic-tone", "mp3", "libmp3lame", 2, 44100, 1, "tone", 96),
        new("mp3-medium-stereo", "mp3-synthetic-noise", "mp3", "libmp3lame", 60, 44100, 2, "noise", 192),
        new("mp3-near-limit", "mp3-synthetic-mixed", "mp3", "libmp3lame", 285, 48000, 1, "mixed", 128),
        new("mp3-high-rate", "mp3-high-bitrate", "mp3", "libmp3lame", 30, 48000, 2, "silence-tone", 320),
        new("m4a-short", "m4a-aac-synthetic", "m4a", "aac", 2, 44100, 1, "tone", 96),
        new("m4a-medium", "m4a-aac-synthetic", "m4a", "aac", 60, 48000, 2, "noise", 192),
        new("m4a-near-limit", "m4a-aac-synthetic", "m4a", "aac", 285, 48000, 1, "mixed", 128),
        new("m4a-high-rate", "m4a-aac-high-bitrate", "m4a", "aac", 30, 48000, 2, "silence-tone", 256),
        new("ogg-short", "ogg-opus-synthetic", "ogg", "libopus", 2, 24000, 1, "tone", 32),
        new("ogg-medium-stereo", "ogg-opus-synthetic", "ogg", "libopus", 60, 48000, 2, "noise", 96),
        new("ogg-near-limit", "ogg-opus-synthetic", "ogg", "libopus", 285, 48000, 1, "mixed", 48)
    ];

    public static async Task CreateSyntheticAsync(string directory, string ffmpeg)
    {
        Directory.CreateDirectory(directory);
        var audioSamples = new List<DatasetSample>();
        foreach (var spec in Specs)
        {
            var fileName = $"{spec.Id}.{spec.Extension}";
            var path = Path.Combine(directory, fileName);
            var source = spec.Signal switch
            {
                "noise" => $"anoisesrc=color=pink:amplitude=0.08:sample_rate={spec.Rate}:duration={spec.Duration}",
                "silence-tone" => $"aevalsrc=if(lt(mod(t\\,6)\\,3)\\,0\\,0.08*sin(2*PI*440*t)):s={spec.Rate}:d={spec.Duration}",
                "mixed" => $"aevalsrc=0.08*sin(2*PI*190*t)+0.008*sin(2*PI*913*t):s={spec.Rate}:d={spec.Duration}",
                _ => $"sine=frequency=440:sample_rate={spec.Rate}:duration={spec.Duration}"
            };
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", source,
                "-ac", spec.Channels.ToString(CultureInfo.InvariantCulture) };
            if (spec.BitrateKbps > 0)
            {
                args.AddRange(["-b:a", $"{spec.BitrateKbps}k"]);
                if (spec.Encoder == "libopus") args.AddRange(["-vbr", "on"]);
            }
            args.AddRange(["-c:a", spec.Encoder, path]);
            await ProcessUtil.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(2));
            audioSamples.Add(new DatasetSample(spec.Id, spec.Category, fileName));
        }

        var videos = new List<DatasetSample>();
        foreach (var duration in new[] { 2, 60, 285 })
        {
            var id = $"extract-video-{duration}s";
            var name = $"{id}.mp4";
            await ProcessUtil.RunAsync(ffmpeg,
            [
                "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", $"color=c=blue:s=160x90:r=12:d={duration}",
                "-f", "lavfi", "-i", $"sine=frequency=523:sample_rate=48000:duration={duration}",
                "-shortest", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "64k", Path.Combine(directory, name)
            ], TimeSpan.FromMinutes(2));
            videos.Add(new DatasetSample(id, "synthetic-video-with-audio-not-speech", name));
        }

        var manifest = new DatasetManifest(audioSamples, videos,
            "All generated media are technical fixtures (tones/noise/silence/solid-color video); there are no human speech samples and they are not speech-quality evidence.");
        await File.WriteAllTextAsync(Path.Combine(directory, "dataset-manifest.json"), JsonSerializer.Serialize(manifest, ProgramJson()));
    }

    public static async Task<DatasetManifest> LoadAsync(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Dataset manifest not found: {path}. Use --prepare-synthetic or provide owner-owned files and dataset-manifest.json.");
        var manifest = JsonSerializer.Deserialize<DatasetManifest>(await File.ReadAllTextAsync(path), ProgramJson())
            ?? throw new InvalidDataException("Dataset manifest is empty or invalid.");
        if (manifest.Samples.Count is < 1 or > 1000)
            throw new InvalidDataException("Audio sample count must be between 1 and 1000.");
        if (manifest.Samples.Select(x => x.SampleId).Distinct(StringComparer.Ordinal).Count() != manifest.Samples.Count)
            throw new InvalidDataException("Audio sample IDs must be unique.");
        return manifest;
    }

    public static string ResolveSamplePath(string datasetDirectory, string value)
    {
        var path = Path.IsPathRooted(value) ? value : Path.Combine(datasetDirectory, value);
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException($"Dataset input missing: {path}");
        return path;
    }

    private static JsonSerializerOptions ProgramJson() => new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
}

internal static class LocalBenchmark
{
    private const int Repetitions = 3;
    private static readonly string[] PolicyNames = ["Original", "AlwaysTranscode", "Adaptive"];
    private static readonly HashSet<string> RepresentativeSampleIds = new(StringComparer.Ordinal)
    {
        "webm-optimized-short", "webm-high-rate", "wav-high-bitrate", "m4a-medium"
    };

    public static async Task<LocalBenchmarkResult> RunAsync(
        DatasetManifest manifest,
        string datasetDirectory,
        string outputDirectory,
        string ffmpeg,
        string ffprobe)
    {
        var adaptiveOptions = Policies.AdaptiveOptions();
        adaptiveOptions.FfmpegExecutablePath = ffmpeg;
        adaptiveOptions.FfprobeExecutablePath = ffprobe;
        var transcodeOptions = Policies.AlwaysTranscodeOptions();
        transcodeOptions.FfmpegExecutablePath = ffmpeg;
        transcodeOptions.FfprobeExecutablePath = ffprobe;
        var inspector = new FfprobeAudioInspector(Options.Create(adaptiveOptions));
        using var adaptive = new FfmpegAudioProcessor(Options.Create(adaptiveOptions), inspector);
        using var alwaysTranscode = new FfmpegAudioProcessor(Options.Create(transcodeOptions), inspector);
        var inventories = new List<SampleInventory>();
        var runs = new List<BenchmarkRun>();
        var extractions = new List<ExtractionRun>();
        var sourcePaths = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var sample in manifest.Samples)
        {
            var sourcePath = DatasetPreparation.ResolveSamplePath(datasetDirectory, sample.FilePath);
            sourcePaths[sample.SampleId] = sourcePath;
            var hash = await HashAsync(sourcePath);
            var inspectWatch = Stopwatch.StartNew();
            var inspection = await inspector.InspectAsync(sourcePath);
            inspectWatch.Stop();
            inventories.Add(new SampleInventory(sample.SampleId, sample.SourceCategory, sourcePath,
                sample.ReferenceTranscript, inspection.ContainerFormat ?? "", inspection.Codec ?? "",
                inspection.DurationSeconds, inspection.FileSizeBytes, inspection.AverageBitrateKbps,
                inspection.Channels, inspection.SampleRate, hash, inspection.IsValid,
                inspection.IsValid ? null : $"{inspection.FailureReason}: {inspection.Detail}"));
            if (!inspection.IsValid)
            {
                foreach (var policy in PolicyNames)
                {
                    for (var repetition = 1; repetition <= Repetitions; repetition++)
                        runs.Add(FailedRun(sample, policy, repetition, inspection.FileSizeBytes,
                            $"{inspection.FailureReason}: {inspection.Detail}", inspectWatch.Elapsed.TotalMilliseconds));
                }
                continue;
            }

            var inputSignal = await SignalProbe.MeasureAsync(sourcePath, ffmpeg);
            foreach (var policy in PolicyNames)
            {
                for (var repetition = 1; repetition <= Repetitions; repetition++)
                {
                    var runDir = Path.Combine(outputDirectory, "_work", sample.SampleId, policy, repetition.ToString(CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(runDir);
                    var iterationInspectionWatch = Stopwatch.StartNew();
                    var perRunInspection = await inspector.InspectAsync(sourcePath);
                    iterationInspectionWatch.Stop();
                    var totalWatch = Stopwatch.StartNew();
                    if (policy == "Original")
                    {
                        totalWatch.Stop();
                        runs.Add(new BenchmarkRun(sample.SampleId, sample.SourceCategory, policy, repetition, true, null,
                            "Original", "No processing; theoretical raw-object storage baseline.",
                            perRunInspection.FileSizeBytes, perRunInspection.FileSizeBytes, 1, 0, 0,
                            perRunInspection.AverageBitrateKbps > 0 ? perRunInspection.AverageBitrateKbps : null,
                            perRunInspection.DurationSeconds > 0 ? perRunInspection.FileSizeBytes / (perRunInspection.DurationSeconds / 60) : null,
                            true, iterationInspectionWatch.Elapsed.TotalMilliseconds, 0, null,
                            iterationInspectionWatch.Elapsed.TotalMilliseconds, 0, null, null, 0,
                            perRunInspection.DurationSeconds, 0, perRunInspection.Channels, perRunInspection.SampleRate,
                            inputSignal.ClippedPercent, inputSignal.ClippedPercent, inputSignal.NearSilencePercent, inputSignal.NearSilencePercent,
                            null, null, sourcePath, "Measured probe/hash; no output decode or waveform run."));
                        continue;
                    }

                    var processor = policy == "Adaptive" ? adaptive : alwaysTranscode;
                    var strategyOptions = policy == "Adaptive" ? adaptiveOptions : transcodeOptions;
                    var monitor = new ProcessAndWorkspaceMonitor(runDir);
                    await monitor.StartAsync();
                    var processingWatch = Stopwatch.StartNew();
                    var processed = await processor.ProcessAsync(sourcePath, runDir);
                    processingWatch.Stop();
                    totalWatch.Stop();
                    await monitor.StopAsync();
                    if (!processed.IsSuccess || processed.OutputPath is null)
                    {
                        runs.Add(FailedRun(sample, policy, repetition, perRunInspection.FileSizeBytes,
                            $"{processed.FailureCode}: {processed.FailureReason}", iterationInspectionWatch.Elapsed.TotalMilliseconds,
                            processingWatch.Elapsed.TotalMilliseconds, monitor));
                        continue;
                    }

                    var outputInfo = new FileInfo(processed.OutputPath);
                    var outputInspection = await inspector.InspectAsync(processed.OutputPath);
                    var outputSignal = outputInspection.IsValid
                        ? await SignalProbe.MeasureAsync(processed.OutputPath, ffmpeg)
                        : new SignalMetrics(null, null, null);
                    var preserved = processed.Strategy == AudioProcessingStrategy.Preserve;
                    var outputHash = await HashAsync(processed.OutputPath);
                    var decision = processed.Strategy switch
                    {
                        AudioProcessingStrategy.Preserve =>
                            "Production processor reported Preserve; it owns the eligibility decision. The result API does not expose the individual matched predicates.",
                        AudioProcessingStrategy.Transcode =>
                            $"Production processor reported Transcode; it owns the eligibility decision. The result API does not expose the individual failed predicate (configured preserve ceiling {strategyOptions.PreserveMaxAverageBitrateKbps.ToString(CultureInfo.InvariantCulture)} kbps).",
                        _ => "Production processor did not report a strategy."
                    };
                    var outputDuration = outputInspection.IsValid ? outputInspection.DurationSeconds : (double?)null;
                    var waveformValid = processed.Waveform is { Peaks.Count: > 0 } wave &&
                        wave.Peaks.Count <= adaptiveOptions.WaveformPeakCount &&
                        wave.Peaks.All(value => float.IsFinite(value) && value is >= 0 and <= 1);
                    var row = new BenchmarkRun(sample.SampleId, sample.SourceCategory, policy, repetition,
                        outputInspection.IsValid, outputInspection.IsValid ? null : $"Output probe failure: {outputInspection.FailureReason}",
                        processed.Strategy?.ToString() ?? "Unknown", decision,
                        perRunInspection.FileSizeBytes, outputInfo.Length,
                        (double)outputInfo.Length / Math.Max(1, perRunInspection.FileSizeBytes),
                        perRunInspection.FileSizeBytes - outputInfo.Length,
                        (1 - (double)outputInfo.Length / Math.Max(1, perRunInspection.FileSizeBytes)) * 100,
                        outputDuration > 0 ? outputInfo.Length * 8.0 / outputDuration.Value / 1000.0 : null,
                        outputDuration > 0 ? outputInfo.Length / (outputDuration.Value / 60) : null,
                        preserved ? string.Equals(hashFrom(inventories, sample.SampleId), outputHash, StringComparison.OrdinalIgnoreCase) : null,
                        iterationInspectionWatch.Elapsed.TotalMilliseconds, processingWatch.Elapsed.TotalMilliseconds, null,
                        iterationInspectionWatch.Elapsed.TotalMilliseconds + processingWatch.Elapsed.TotalMilliseconds,
                        perRunInspection.DurationSeconds > 0 ? processingWatch.Elapsed.TotalSeconds / perRunInspection.DurationSeconds : 0,
                        monitor.FfmpegCpuSeconds, monitor.FfmpegPeakWorkingSetBytes, monitor.PeakWorkspaceBytes,
                        outputDuration, outputDuration.HasValue ? outputDuration.Value - perRunInspection.DurationSeconds : null,
                        outputInspection.IsValid ? outputInspection.Channels : null,
                        outputInspection.IsValid ? outputInspection.SampleRate : null,
                        inputSignal.ClippedPercent, outputSignal.ClippedPercent,
                        inputSignal.NearSilencePercent, outputSignal.NearSilencePercent,
                        outputInspection.IsValid, waveformValid,
                        RepresentativeSampleIds.Contains(sample.SampleId) && repetition == 1
                            ? Path.Combine(outputDirectory, "representative-pairs", sample.SampleId, $"{policy.ToLowerInvariant()}.webm")
                            : null,
                        "Processing time includes production inspection, encoding/preserve, output probe, strict decode and waveform; waveform sub-time is not exposed by production.");
                    runs.Add(row);
                    if (RepresentativeSampleIds.Contains(sample.SampleId) && repetition == 1)
                    {
                        var pairsDir = Path.Combine(outputDirectory, "representative-pairs", sample.SampleId);
                        Directory.CreateDirectory(pairsDir);
                        var originalCopy = Path.Combine(pairsDir, Path.GetFileName(sourcePath));
                        if (!File.Exists(originalCopy)) File.Copy(sourcePath, originalCopy);
                        var outputCopy = Path.Combine(pairsDir, $"{policy.ToLowerInvariant()}.webm");
                        File.Copy(processed.OutputPath, outputCopy, overwrite: true);
                    }
                    try { Directory.Delete(runDir, recursive: true); } catch { }
                }
            }
        }

        if (manifest.VideoExtractionSamples is not null)
        {
            foreach (var sample in manifest.VideoExtractionSamples)
                await RunExtractionAsync(sample, datasetDirectory, outputDirectory, ffmpeg, ffprobe, extractions);
        }

        var summary = Summary.Create(inventories, runs, extractions);
        var quality = new
        {
            SpeechQualityEvidence = "NOT AVAILABLE: no owner-provided speech recordings were present. Synthetic fixtures are technical-only.",
            ObjectiveSimilarity = "NOT CALCULATED: no alignment/resampling-comparable speech pairs; successful decode/bitrate are not perceptual equivalence.",
            ClippingAndNearSilence = "Measured sampled PCM ratios at 8 kHz mono for input/output; these are diagnostics, not a speech-quality score.",
            Waveform = "Production result waveform validity measured; generation sub-time is NOT ISOLATED by IAudioProcessor.",
            OutputVerification = "Production strict decode plus independent FFprobe output inspection.",
            DeliveryPhase = "NOT VERIFIED. Local benchmark never accesses SQL/S3 or production storage."
        };
        return new LocalBenchmarkResult(DateTimeOffset.UtcNow, AudioProcessingOptions.DefaultProfileId,
            AudioProcessingOptions.DefaultProfileVersion, adaptiveOptions.PreserveMaxAverageBitrateKbps,
            Repetitions, manifest.DatasetNotice ?? "Real speech/sample representativeness is owner-supplied and not independently verified.",
            inventories, runs, extractions, summary, quality);
    }

    public static async Task WriteArtifactsAsync(LocalBenchmarkResult result, string outputDirectory)
    {
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "summary.json"),
            JsonSerializer.Serialize(result, ProgramJson()));
        await WriteCsvAsync(Path.Combine(outputDirectory, "per-run.csv"), result.Runs);
        await WriteCsvAsync(Path.Combine(outputDirectory, "dataset-manifest.csv"), result.Samples);
        await WriteCsvAsync(Path.Combine(outputDirectory, "video-extraction.csv"), result.Extractions);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "benchmark-summary.json"),
            JsonSerializer.Serialize(result.Summary, ProgramJson()));
    }

    private static async Task RunExtractionAsync(
        DatasetSample sample, string datasetDirectory, string outputDirectory, string ffmpeg, string ffprobe,
        List<ExtractionRun> results)
    {
        var path = DatasetPreparation.ResolveSamplePath(datasetDirectory, sample.FilePath);
        var options = Policies.AdaptiveOptions();
        options.FfmpegExecutablePath = ffmpeg;
        options.FfprobeExecutablePath = ffprobe;
        var inspector = new FfprobeAudioInspector(Options.Create(options));
        using var processor = new FfmpegAudioProcessor(Options.Create(options), inspector);
        for (var repetition = 1; repetition <= Repetitions; repetition++)
        {
            var runDir = Path.Combine(outputDirectory, "_work", "video-extraction", sample.SampleId, repetition.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(runDir);
            var inspectWatch = Stopwatch.StartNew();
            var inspection = await processor.InspectAsync(path, await HashAsync(path), new FileInfo(path).Length, AudioInputMode.VideoExtraction);
            inspectWatch.Stop();
            var monitor = new ProcessAndWorkspaceMonitor(runDir);
            await monitor.StartAsync();
            var processWatch = Stopwatch.StartNew();
            var result = await processor.ProcessAsync(path, runDir, inspection, AudioInputMode.VideoExtraction);
            processWatch.Stop();
            await monitor.StopAsync();
            var success = result.IsSuccess && result.OutputPath is not null;
            var inputBytes = new FileInfo(path).Length;
            var outputBytes = success ? new FileInfo(result.OutputPath!).Length : 0;
            var outputPath = success ? Path.Combine(outputDirectory, "representative-pairs", sample.SampleId, "extracted-audio.webm") : null;
            if (success && repetition == 1)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath!)!);
                File.Copy(result.OutputPath!, outputPath!, overwrite: true);
            }
            results.Add(new ExtractionRun(sample.SampleId, sample.SourceCategory, repetition, success,
                result.FailureReason, inputBytes, outputBytes, inputBytes > 0 ? (double)outputBytes / inputBytes : 0,
                result.OutputDurationSeconds, inspectWatch.Elapsed.TotalMilliseconds, processWatch.Elapsed.TotalMilliseconds,
                inspectWatch.Elapsed.TotalMilliseconds + processWatch.Elapsed.TotalMilliseconds,
                result.OutputDurationSeconds > 0 ? processWatch.Elapsed.TotalSeconds / result.OutputDurationSeconds : 0,
                monitor.FfmpegCpuSeconds, monitor.FfmpegPeakWorkingSetBytes, monitor.PeakWorkspaceBytes, outputPath,
                "Extraction reported separately from ordinary audio compression."));
            try { Directory.Delete(runDir, recursive: true); } catch { }
        }
    }

    private static BenchmarkRun FailedRun(DatasetSample sample, string policy, int repetition, long inputBytes,
        string reason, double inspectionMs, double processingMs = 0, ProcessAndWorkspaceMonitor? monitor = null) =>
        new(sample.SampleId, sample.SourceCategory, policy, repetition, false, reason, "Rejected", "No storage decision: input/processing failed.",
            inputBytes, 0, 0, 0, 0, null, null, null, inspectionMs, processingMs, null,
            inspectionMs + processingMs, 0, monitor?.FfmpegCpuSeconds, monitor?.FfmpegPeakWorkingSetBytes,
            monitor?.PeakWorkspaceBytes ?? 0, null, null, null, null, null, null, null, null, false, false, null,
            "Failure retained in per-run CSV.");

    private static string? hashFrom(IEnumerable<SampleInventory> inventory, string sampleId) =>
        inventory.First(row => row.SampleId == sampleId).Sha256;

    private static async Task<string> HashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
    }

    private static async Task WriteCsvAsync<T>(string path, IReadOnlyCollection<T> rows)
    {
        var properties = typeof(T).GetProperties();
        var builder = new StringBuilder();
        builder.AppendLine(string.Join(",", properties.Select(property => Csv.Encode(property.Name))));
        foreach (var row in rows)
            builder.AppendLine(string.Join(",", properties.Select(property => Csv.Encode(Convert.ToString(property.GetValue(row), CultureInfo.InvariantCulture)))));
        await File.WriteAllTextAsync(path, builder.ToString(), new UTF8Encoding(false));
    }

    private static JsonSerializerOptions ProgramJson() => new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
}

internal sealed record SignalMetrics(double? ClippedPercent, double? NearSilencePercent, long? SampleCount);

internal static class SignalProbe
{
    public static async Task<SignalMetrics> MeasureAsync(string path, string ffmpeg)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var argument in new[] { "-v", "error", "-i", path, "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "8000", "-f", "s16le", "pipe:1" })
            process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var buffer = new byte[65536];
        long count = 0, clipped = 0, nearSilence = 0;
        var carry = -1;
        while (true)
        {
            var read = await process.StandardOutput.BaseStream.ReadAsync(buffer);
            if (read == 0) break;
            var index = 0;
            if (carry >= 0 && read > 0)
            {
                CountSample((short)(carry | buffer[0] << 8), ref count, ref clipped, ref nearSilence);
                index = 1;
                carry = -1;
            }
            for (; index + 1 < read; index += 2)
                CountSample((short)(buffer[index] | buffer[index + 1] << 8), ref count, ref clipped, ref nearSilence);
            if (index < read) carry = buffer[index];
        }
        await process.WaitForExitAsync();
        _ = await stderrTask;
        if (process.ExitCode != 0 || count == 0) return new SignalMetrics(null, null, count);
        return new SignalMetrics(clipped * 100.0 / count, nearSilence * 100.0 / count, count);
    }

    private static void CountSample(short sample, ref long count, ref long clipped, ref long nearSilence)
    {
        count++;
        var magnitude = Math.Abs((int)sample);
        if (magnitude >= 32760) clipped++;
        if (magnitude <= 32) nearSilence++;
    }
}

internal sealed class ProcessAndWorkspaceMonitor(string directory)
{
    private readonly HashSet<int> _baselineIds = Process.GetProcessesByName("ffmpeg").Select(p => { try { return p.Id; } finally { p.Dispose(); } }).ToHashSet();
    private readonly Dictionary<int, double> _cpu = [];
    private CancellationTokenSource? _cts;
    private Task? _task;
    public double? FfmpegCpuSeconds => _cpu.Count == 0 ? null : _cpu.Values.Sum();
    public double? FfmpegPeakWorkingSetBytes { get; private set; }
    public long PeakWorkspaceBytes { get; private set; }

    public Task StartAsync()
    {
        _cts = new CancellationTokenSource();
        _task = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    PeakWorkspaceBytes = Math.Max(PeakWorkspaceBytes, DirectoryBytes(directory));
                    foreach (var process in Process.GetProcessesByName("ffmpeg"))
                    {
                        try
                        {
                            if (_baselineIds.Contains(process.Id)) continue;
                            FfmpegPeakWorkingSetBytes = Math.Max(FfmpegPeakWorkingSetBytes ?? 0, process.WorkingSet64);
                            _cpu[process.Id] = Math.Max(_cpu.GetValueOrDefault(process.Id), process.TotalProcessorTime.TotalSeconds);
                        }
                        catch (InvalidOperationException) { }
                        finally { process.Dispose(); }
                    }
                    await Task.Delay(25, _cts.Token);
                }
                catch (OperationCanceledException) { break; }
            }
        });
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        if (_task is not null) await _task;
        PeakWorkspaceBytes = Math.Max(PeakWorkspaceBytes, DirectoryBytes(directory));
        _cts.Dispose();
    }

    private static long DirectoryBytes(string path)
    {
        try { return new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length); }
        catch (IOException) { return 0; }
    }
}

internal static class Summary
{
    public static long ProjectedSavingsBytes(long meanBytesSaved, double fraction, int uploads) =>
        checked((long)Math.Round(meanBytesSaved * fraction * uploads, MidpointRounding.AwayFromZero));

    public static object Create(IReadOnlyList<SampleInventory> inventory, IReadOnlyList<BenchmarkRun> runs,
        IReadOnlyList<ExtractionRun> extractions)
    {
        var perPolicy = runs.GroupBy(row => row.Policy).Select(group =>
        {
            var valid = group.Where(row => row.Success).GroupBy(row => row.SampleId).Select(sample => sample.OrderBy(row => row.Repetition).First()).ToList();
            var inputBytes = valid.Sum(row => row.InputBytes);
            var outputBytes = valid.Sum(row => row.OutputBytes);
            var processTimes = group.Where(row => row.Success && row.Policy != "Original").Select(row => row.ProcessingMs).Order().ToArray();
            var transcodeCount = group.Where(row => row.Repetition == 1 && row.Success && row.PreserveDecision == "Transcode").Select(row => row.SampleId).Distinct().Count();
            var preserveCount = group.Where(row => row.Repetition == 1 && row.Success && row.PreserveDecision == "Preserve").Select(row => row.SampleId).Distinct().Count();
            var increased = valid.Count(row => row.OutputBytes > row.InputBytes);
            return new
            {
                Policy = group.Key,
                IndependentValidSamples = valid.Count,
                RepeatedMeasurements = group.Count(),
                TotalOriginalBytes = inputBytes,
                TotalOutputBytes = outputBytes,
                TotalStorageSavedBytes = inputBytes - outputBytes,
                TotalStorageSavedPercent = inputBytes > 0 ? (1 - (double)outputBytes / inputBytes) * 100 : 0,
                MedianProcessingMs = Median(processTimes),
                WorstProcessingMs = processTimes.Length == 0 ? 0 : processTimes.Max(),
                FileSizeIncreasedCases = increased,
                PreserveSamples = preserveCount,
                TranscodeSamples = transcodeCount,
                ProjectionFor1000UploadsBytes = ProjectedSavingsBytes(
                    valid.Count == 0 ? 0 : (inputBytes - outputBytes) / valid.Count, 1, 1000),
                ProjectionFor10000UploadsBytes = ProjectedSavingsBytes(
                    valid.Count == 0 ? 0 : (inputBytes - outputBytes) / valid.Count, 1, 10000)
            };
        }).ToList();
        return new
        {
            IndependentInputSamples = inventory.Count,
            ValidInputSamples = inventory.Count(row => row.IsValid),
            RejectedInputSamples = inventory.Count(row => !row.IsValid),
            RepeatedAudioMeasurements = runs.Count,
            Policies = perPolicy,
            ExtractionSamples = extractions.Select(row => row.SampleId).Distinct().Count(),
            ExtractionRuns = extractions.Count,
            ExtractionTotalInputBytes = extractions.Where(row => row.Repetition == 1).Sum(row => row.InputVideoBytes),
            ExtractionTotalOutputBytes = extractions.Where(row => row.Repetition == 1).Sum(row => row.OutputAudioBytes),
            ExtractionAveragesExcludedFromAudioCompression = true,
            GroupedByFormatAndCategory = runs.Where(row => row.Repetition == 1)
                .GroupBy(row => new { row.Policy, row.SourceCategory })
                .Select(group => new { group.Key.Policy, group.Key.SourceCategory, Samples = group.Count(),
                    OriginalBytes = group.Sum(row => row.InputBytes), OutputBytes = group.Sum(row => row.OutputBytes),
                    StorageSavedPercent = group.Sum(row => row.InputBytes) > 0
                        ? (1 - (double)group.Sum(row => row.OutputBytes) / group.Sum(row => row.InputBytes)) * 100 : 0 }).ToList()
        };
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        var middle = values.Length / 2;
        return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }
}

internal static class Csv
{
    public static string Encode(string? value)
    {
        value ??= string.Empty;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}

internal static class ProcessUtil
{
    public static async Task RunAsync(string executable, IEnumerable<string> arguments, TimeSpan timeout)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(executable)
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
        }};
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(executable)} exceeded {timeout}.");
        }
        var error = await stderr;
        _ = await stdout;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} failed ({process.ExitCode}): {error}");
    }
}
