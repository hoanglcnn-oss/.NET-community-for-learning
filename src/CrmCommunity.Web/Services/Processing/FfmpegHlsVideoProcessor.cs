using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing;

public sealed partial class FfmpegHlsVideoProcessor : IVideoProcessor, IDisposable
{
    private readonly VideoProcessingOptions _options;
    private readonly IVideoInspector _inspector;
    private readonly SemaphoreSlim _concurrencyGate;

    public FfmpegHlsVideoProcessor(IOptions<VideoProcessingOptions> options, IVideoInspector inspector)
    {
        _options = options.Value;
        _inspector = inspector;
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentJobs));
    }

    public async Task<VideoProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        VideoInspectionResult? existingInspection = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("outputDirectory is required.", nameof(outputDirectory));
        }

        var sw = Stopwatch.StartNew();
        await _concurrencyGate.WaitAsync(ct);

        try
        {
            var inspection = existingInspection ?? await _inspector.InspectAsync(sourceFilePath, ct);
            if (!inspection.IsValid)
            {
                return VideoProcessingResult.Failure(
                    _options.ProfileId,
                    _options.ProfileVersion,
                    inspection.FailureReason.ToString(),
                    inspection.Detail ?? "Video inspection failed.",
                    inspection,
                    sw.ElapsedMilliseconds);
            }

            Directory.CreateDirectory(outputDirectory);
            var targetFps = ComputeTargetFps(inspection, _options.MaxOutputFps);
            var plans = BuildRenditionPlan(inspection, _options, targetFps);

            foreach (var plan in plans)
            {
                Directory.CreateDirectory(Path.Combine(outputDirectory, plan.Name));
            }

            var transcodeArgs = BuildFfmpegHlsArguments(sourceFilePath, inspection, plans, _options);
            var transcodeRun = await RunFfmpegWithGuardsAsync(
                _options.FfmpegExecutablePath,
                transcodeArgs,
                outputDirectory,
                TimeSpan.FromSeconds(Math.Max(1, _options.FfmpegTimeoutSeconds)),
                _options.MaxTempWorkspaceBytes,
                _options.WorkspacePollIntervalMs,
                _options.MaxSubprocessLogBytes,
                ct);

            if (transcodeRun.WorkspaceExceeded)
            {
                return VideoProcessingResult.Failure(
                    _options.ProfileId,
                    _options.ProfileVersion,
                    "WorkspaceLimitExceeded",
                    $"Output workspace exceeded MaxTempWorkspaceBytes ({_options.MaxTempWorkspaceBytes} bytes).",
                    inspection,
                    sw.ElapsedMilliseconds);
            }

            if (transcodeRun.TimedOut)
            {
                return VideoProcessingResult.Failure(
                    _options.ProfileId,
                    _options.ProfileVersion,
                    "TranscodeTimeout",
                    $"ffmpeg timed out after {_options.FfmpegTimeoutSeconds}s.",
                    inspection,
                    sw.ElapsedMilliseconds);
            }

            if (transcodeRun.ExitCode != 0)
            {
                return VideoProcessingResult.Failure(
                    _options.ProfileId,
                    _options.ProfileVersion,
                    "TranscodeFailed",
                    $"ffmpeg exited with code {transcodeRun.ExitCode}: {transcodeRun.Stderr}",
                    inspection,
                    sw.ElapsedMilliseconds);
            }

            var posterArgs = BuildPosterArguments(sourceFilePath, inspection.DurationSeconds, _options);
            var posterRun = await RunFfmpegWithGuardsAsync(
                _options.FfmpegExecutablePath,
                posterArgs,
                outputDirectory,
                TimeSpan.FromSeconds(Math.Max(5, _options.FfprobeTimeoutSeconds)),
                _options.MaxTempWorkspaceBytes,
                _options.WorkspacePollIntervalMs,
                _options.MaxSubprocessLogBytes,
                ct);

            if (posterRun.WorkspaceExceeded)
            {
                return VideoProcessingResult.Failure(
                    _options.ProfileId,
                    _options.ProfileVersion,
                    "WorkspaceLimitExceeded",
                    $"Output workspace exceeded MaxTempWorkspaceBytes ({_options.MaxTempWorkspaceBytes} bytes) during poster generation.",
                    inspection,
                    sw.ElapsedMilliseconds);
            }

            if (posterRun.TimedOut || posterRun.ExitCode != 0)
            {
                return VideoProcessingResult.Failure(
                    _options.ProfileId,
                    _options.ProfileVersion,
                    "PosterFailed",
                    $"Poster generation failed (exit={posterRun.ExitCode}, timedOut={posterRun.TimedOut}): {posterRun.Stderr}",
                    inspection,
                    sw.ElapsedMilliseconds);
            }

            return ValidateHlsOutputs(outputDirectory, inspection, plans, targetFps, _options, sw.ElapsedMilliseconds);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    internal static double ComputeTargetFps(VideoInspectionResult inspection, double maxOutputFps)
    {
        var cap = maxOutputFps > 0 ? maxOutputFps : 30.0;
        var sourceAvg = inspection.AverageFrameRate > 0
            ? inspection.AverageFrameRate
            : (inspection.NominalFrameRate > 0 ? inspection.NominalFrameRate : 24.0);

        if (sourceAvg > cap)
        {
            return cap;
        }

        if (inspection.IsVariableFrameRate)
        {
            return Math.Clamp(Math.Round(sourceAvg), 1.0, cap);
        }

        return Math.Max(1.0, Math.Round(sourceAvg, 3));
    }

    internal static IReadOnlyList<VideoRenditionPlan> BuildRenditionPlan(
        VideoInspectionResult inspection,
        VideoProcessingOptions options,
        double targetFps)
    {
        var effW = inspection.EffectiveWidth;
        var effH = inspection.EffectiveHeight;
        var isPortrait = effH > effW;
        var shortSide = Math.Min(effW, effH);

        var plans = new List<VideoRenditionPlan>();
        var seenDims = new HashSet<(int W, int H)>();

        void TryAddRung(string name, int targetShortSide, int maxBitrateKbps, int bufSizeKbps, int? audioBitrateKbps)
        {
            var (w, h) = ComputeScaledEvenDimensions(effW, effH, isPortrait, targetShortSide);
            if (!seenDims.Add((w, h)))
            {
                return;
            }

            plans.Add(new VideoRenditionPlan(
                Name: name,
                Width: w,
                Height: h,
                MaxBitrateKbps: maxBitrateKbps,
                BufSizeKbps: bufSizeKbps,
                AudioBitrateKbps: inspection.HasAudio ? audioBitrateKbps : null,
                TargetFps: targetFps));
        }

        if (shortSide >= 720)
        {
            TryAddRung("720p", 720, options.Rung720MaxBitrateKbps, options.Rung720BufSizeKbps, options.Rung720AudioBitrateKbps);
            TryAddRung("360p", 360, options.Rung360MaxBitrateKbps, options.Rung360BufSizeKbps, options.Rung360AudioBitrateKbps);
        }
        else if (shortSide > 360)
        {
            var evenShort = MakeEven(shortSide);
            TryAddRung($"{evenShort}p", evenShort, options.Rung720MaxBitrateKbps, options.Rung720BufSizeKbps, options.Rung720AudioBitrateKbps);
            if (evenShort - 360 >= options.MinRungGapPixels)
            {
                TryAddRung("360p", 360, options.Rung360MaxBitrateKbps, options.Rung360BufSizeKbps, options.Rung360AudioBitrateKbps);
            }
        }
        else
        {
            var evenShort = MakeEven(shortSide);
            TryAddRung($"{evenShort}p", evenShort, options.Rung360MaxBitrateKbps, options.Rung360BufSizeKbps, options.Rung360AudioBitrateKbps);
        }

        return plans;
    }

    private static (int Width, int Height) ComputeScaledEvenDimensions(
        int effW,
        int effH,
        bool isPortrait,
        int targetShortSide)
    {
        var clampedShort = Math.Min(targetShortSide, Math.Min(effW, effH));
        var evenShort = MakeEven(clampedShort);

        if (isPortrait)
        {
            var w = evenShort;
            var h = MakeEven((int)Math.Round(effH * (w / (double)effW)));
            h = Math.Min(h, MakeEven(effH));
            return (w, h);
        }
        else
        {
            var h = evenShort;
            var w = MakeEven((int)Math.Round(effW * (h / (double)effH)));
            w = Math.Min(w, MakeEven(effW));
            return (w, h);
        }
    }

    private static int MakeEven(int value) => Math.Max(2, value & ~1);

    internal static string BuildFfmpegHlsArguments(
        string sourceFilePath,
        VideoInspectionResult inspection,
        IReadOnlyList<VideoRenditionPlan> plans,
        VideoProcessingOptions options)
    {
        var sb = new StringBuilder();
        sb.Append("-y -hide_banner -loglevel error ");
        sb.Append($"-i \"{sourceFilePath}\" ");

        // Filter complex: split into N rungs, normalize FPS, scale to even dimensions, yuv420p
        sb.Append("-filter_complex \"");
        if (plans.Count == 1)
        {
            var p = plans[0];
            var fpsStr = p.TargetFps.ToString("0.###", CultureInfo.InvariantCulture);
            sb.Append($"[0:v:0]fps={fpsStr},scale={p.Width}:{p.Height}:flags=lanczos,format=yuv420p[vout0]");
        }
        else
        {
            sb.Append($"[0:v:0]split={plans.Count}");
            for (var i = 0; i < plans.Count; i++)
            {
                sb.Append($"[vin{i}]");
            }

            sb.Append(';');
            for (var i = 0; i < plans.Count; i++)
            {
                var p = plans[i];
                var fpsStr = p.TargetFps.ToString("0.###", CultureInfo.InvariantCulture);
                sb.Append($"[vin{i}]fps={fpsStr},scale={p.Width}:{p.Height}:flags=lanczos,format=yuv420p[vout{i}]");
                if (i < plans.Count - 1)
                {
                    sb.Append(';');
                }
            }
        }

        sb.Append("\" ");

        var segSec = Math.Max(1, options.SegmentDurationSeconds);
        var audioChannels = inspection.AudioChannels is > 0 and < 2 ? 1 : 2;
        var varStreamMapParts = new List<string>(plans.Count);

        for (var i = 0; i < plans.Count; i++)
        {
            var p = plans[i];
            var gop = Math.Max(1, (int)Math.Round(p.TargetFps * segSec));

            sb.Append($"-map \"[vout{i}]\" ");
            sb.Append($"-c:v:{i} libx264 -preset {options.Preset} -crf {options.Crf} ");
            sb.Append($"-maxrate:v:{i} {p.MaxBitrateKbps}k -bufsize:v:{i} {p.BufSizeKbps}k ");
            sb.Append($"-g:v:{i} {gop} -keyint_min:v:{i} {gop} -sc_threshold:v:{i} 0 ");
            sb.Append($"-force_key_frames:v:{i} \"expr:gte(t,n_forced*{segSec})\" ");

            if (inspection.HasAudio && p.AudioBitrateKbps.HasValue)
            {
                sb.Append("-map 0:a:0 ");
                sb.Append($"-c:a:{i} aac -ar 48000 -ac {audioChannels} -b:a:{i} {p.AudioBitrateKbps.Value}k ");
                varStreamMapParts.Add($"v:{i},a:{i},name:{p.Name}");
            }
            else
            {
                varStreamMapParts.Add($"v:{i},name:{p.Name}");
            }
        }

        var varStreamMap = string.Join(' ', varStreamMapParts);
        sb.Append($"-f hls -hls_time {segSec} -hls_playlist_type vod -hls_flags independent_segments ");
        sb.Append($"-master_pl_name master.m3u8 -var_stream_map \"{varStreamMap}\" ");
        sb.Append("-hls_segment_filename \"%v/seg%04d.ts\" \"%v/index.m3u8\"");

        return sb.ToString();
    }

    internal static string BuildPosterArguments(
        string sourceFilePath,
        double durationSeconds,
        VideoProcessingOptions options)
    {
        var seekSec = Math.Min(1.0, Math.Max(0.0, durationSeconds * 0.1));
        var seekStr = seekSec.ToString("0.###", CultureInfo.InvariantCulture);
        return $"-y -hide_banner -loglevel error -ss {seekStr} -i \"{sourceFilePath}\" -frames:v 1 -vf \"scale='min({options.PosterMaxWidth},iw)':-2\" -c:v libwebp -quality {options.PosterQuality} \"poster.webp\"";
    }

    internal static VideoProcessingResult ValidateHlsOutputs(
        string outputDirectory,
        VideoInspectionResult inspection,
        IReadOnlyList<VideoRenditionPlan> plans,
        double targetFps,
        VideoProcessingOptions options,
        long elapsedMs)
    {
        var posterPath = Path.Combine(outputDirectory, "poster.webp");
        if (!File.Exists(posterPath))
        {
            return VideoProcessingResult.Failure(
                options.ProfileId, options.ProfileVersion, "InvalidOutput", "Missing poster.webp.", inspection, elapsedMs);
        }

        var posterSize = new FileInfo(posterPath).Length;
        if (posterSize <= 0)
        {
            return VideoProcessingResult.Failure(
                options.ProfileId, options.ProfileVersion, "InvalidOutput", "poster.webp is empty.", inspection, elapsedMs);
        }

        var masterPath = Path.Combine(outputDirectory, "master.m3u8");
        if (!File.Exists(masterPath))
        {
            return VideoProcessingResult.Failure(
                options.ProfileId, options.ProfileVersion, "InvalidOutput", "Missing master.m3u8.", inspection, elapsedMs);
        }

        var masterSize = new FileInfo(masterPath).Length;
        var masterLines = File.ReadAllLines(masterPath);
        if (masterLines.Length == 0 || !string.Equals(masterLines[0].Trim(), "#EXTM3U", StringComparison.Ordinal))
        {
            return VideoProcessingResult.Failure(
                options.ProfileId, options.ProfileVersion, "InvalidOutput", "master.m3u8 missing #EXTM3U header.", inspection, elapsedMs);
        }

        var masterEntries = ParseMasterPlaylistEntries(masterLines);
        var renditionOutputs = new List<VideoHlsRenditionOutput>(plans.Count);
        long totalOutputBytes = posterSize + masterSize;

        foreach (var plan in plans)
        {
            var expectedMediaRel = $"{plan.Name}/index.m3u8";
            if (!masterEntries.TryGetValue(expectedMediaRel, out var bandwidth))
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"master.m3u8 does not reference '{expectedMediaRel}'.",
                    inspection,
                    elapsedMs);
            }

            var mediaPath = Path.Combine(outputDirectory, plan.Name, "index.m3u8");
            if (!File.Exists(mediaPath))
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"Missing media playlist '{expectedMediaRel}'.",
                    inspection,
                    elapsedMs);
            }

            var mediaSize = new FileInfo(mediaPath).Length;
            totalOutputBytes += mediaSize;

            var mediaLines = File.ReadAllLines(mediaPath);
            if (mediaLines.Length == 0 ||
                !string.Equals(mediaLines[0].Trim(), "#EXTM3U", StringComparison.Ordinal) ||
                !mediaLines.Any(l => string.Equals(l.Trim(), "#EXT-X-ENDLIST", StringComparison.Ordinal)))
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"Media playlist '{expectedMediaRel}' is incomplete (missing #EXTM3U or #EXT-X-ENDLIST).",
                    inspection,
                    elapsedMs);
            }

            var parsedSegments = ParseMediaSegments(mediaLines);
            if (parsedSegments.Count == 0)
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"Media playlist '{expectedMediaRel}' contains zero segments.",
                    inspection,
                    elapsedMs);
            }

            var segments = new List<VideoHlsSegment>(parsedSegments.Count);
            double totalDuration = 0;

            foreach (var (segFile, segDur) in parsedSegments)
            {
                if (segFile.Contains('/') || segFile.Contains('\\') || segFile.Contains("..", StringComparison.Ordinal))
                {
                    return VideoProcessingResult.Failure(
                        options.ProfileId,
                        options.ProfileVersion,
                        "InvalidOutput",
                        $"Non-relative or unsafe segment reference '{segFile}' in '{expectedMediaRel}'.",
                        inspection,
                        elapsedMs);
                }

                var fullSegPath = Path.Combine(outputDirectory, plan.Name, segFile);
                if (!File.Exists(fullSegPath))
                {
                    return VideoProcessingResult.Failure(
                        options.ProfileId,
                        options.ProfileVersion,
                        "InvalidOutput",
                        $"Missing segment '{plan.Name}/{segFile}'.",
                        inspection,
                        elapsedMs);
                }

                var segSize = new FileInfo(fullSegPath).Length;
                if (segSize <= 0)
                {
                    return VideoProcessingResult.Failure(
                        options.ProfileId,
                        options.ProfileVersion,
                        "InvalidOutput",
                        $"Segment '{plan.Name}/{segFile}' is empty.",
                        inspection,
                        elapsedMs);
                }

                totalOutputBytes += segSize;
                totalDuration += segDur;
                segments.Add(new VideoHlsSegment($"{plan.Name}/{segFile}", segSize, segDur));
            }

            var durationTolerance = Math.Max(2.0, inspection.DurationSeconds * 0.05);
            if (Math.Abs(totalDuration - inspection.DurationSeconds) > durationTolerance)
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"Rendition '{plan.Name}' duration {totalDuration:F2}s differs from source {inspection.DurationSeconds:F2}s beyond tolerance {durationTolerance:F2}s.",
                    inspection,
                    elapsedMs);
            }

            renditionOutputs.Add(new VideoHlsRenditionOutput(
                Name: plan.Name,
                Width: plan.Width,
                Height: plan.Height,
                BandwidthBps: bandwidth,
                TargetFps: plan.TargetFps,
                PlaylistRelativePath: expectedMediaRel,
                PlaylistSizeBytes: mediaSize,
                Segments: segments,
                TotalDurationSeconds: totalDuration));
        }

        // Verify aligned segment boundaries across renditions
        if (renditionOutputs.Count > 1)
        {
            var baseline = renditionOutputs[0];
            for (var r = 1; r < renditionOutputs.Count; r++)
            {
                var other = renditionOutputs[r];
                if (other.Segments.Count != baseline.Segments.Count)
                {
                    return VideoProcessingResult.Failure(
                        options.ProfileId,
                        options.ProfileVersion,
                        "MisalignedSegments",
                        $"Segment count mismatch: '{baseline.Name}' has {baseline.Segments.Count}, '{other.Name}' has {other.Segments.Count}.",
                        inspection,
                        elapsedMs);
                }

                for (var s = 0; s < baseline.Segments.Count; s++)
                {
                    var diff = Math.Abs(baseline.Segments[s].DurationSeconds - other.Segments[s].DurationSeconds);
                    if (diff > 0.5)
                    {
                        return VideoProcessingResult.Failure(
                            options.ProfileId,
                            options.ProfileVersion,
                            "MisalignedSegments",
                            $"Segment #{s} duration mismatch between '{baseline.Name}' ({baseline.Segments[s].DurationSeconds:F3}s) and '{other.Name}' ({other.Segments[s].DurationSeconds:F3}s).",
                            inspection,
                            elapsedMs);
                    }
                }
            }
        }

        if (totalOutputBytes > options.MaxTempWorkspaceBytes)
        {
            return VideoProcessingResult.Failure(
                options.ProfileId,
                options.ProfileVersion,
                "WorkspaceLimitExceeded",
                $"Total output size {totalOutputBytes} bytes exceeded MaxTempWorkspaceBytes ({options.MaxTempWorkspaceBytes} bytes).",
                inspection,
                elapsedMs);
        }

        return new VideoProcessingResult(
            IsSuccess: true,
            FailureCode: null,
            FailureReason: null,
            ProfileId: options.ProfileId,
            ProfileVersion: options.ProfileVersion,
            Inspection: inspection,
            TargetFps: targetFps,
            PosterRelativePath: "poster.webp",
            PosterSizeBytes: posterSize,
            MasterPlaylistRelativePath: "master.m3u8",
            MasterPlaylistSizeBytes: masterSize,
            Renditions: renditionOutputs,
            TotalOutputBytes: totalOutputBytes,
            ElapsedMs: elapsedMs);
    }

    private static Dictionary<string, int> ParseMasterPlaylistEntries(string[] lines)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        int pendingBandwidth = 0;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var match = BandwidthRegex().Match(line);
                pendingBandwidth = match.Success && int.TryParse(match.Groups[1].Value, out var bw) ? bw : 0;
            }
            else if (!line.StartsWith('#'))
            {
                result[line] = pendingBandwidth;
                pendingBandwidth = 0;
            }
        }

        return result;
    }

    private static List<(string FileName, double Duration)> ParseMediaSegments(string[] lines)
    {
        var segments = new List<(string, double)>();
        double? pendingDuration = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var afterColon = line["#EXTINF:".Length..];
                var commaIdx = afterColon.IndexOf(',');
                var numPart = commaIdx >= 0 ? afterColon[..commaIdx] : afterColon;
                if (double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var dur))
                {
                    pendingDuration = dur;
                }
            }
            else if (!line.StartsWith('#') && pendingDuration.HasValue)
            {
                segments.Add((line, pendingDuration.Value));
                pendingDuration = null;
            }
        }

        return segments;
    }

    private static async Task<(int ExitCode, string Stderr, bool TimedOut, bool WorkspaceExceeded)> RunFfmpegWithGuardsAsync(
        string executable,
        string arguments,
        string workingDirectory,
        TimeSpan timeout,
        long maxWorkspaceBytes,
        int pollIntervalMs,
        int maxLogBytes,
        CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        try
        {
            if (!process.Start())
            {
                return (-1, $"Failed to start '{executable}'.", false, false);
            }
        }
        catch (Exception ex)
        {
            return (-1, $"Failed to start '{executable}': {ex.Message}", false, false);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        var workspaceExceeded = false;
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);

        var stdoutTask = DrainStreamAsync(process.StandardOutput, linkedCts.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, maxLogBytes, linkedCts.Token);
        var monitorTask = Task.Run(async () =>
        {
            var interval = Math.Clamp(pollIntervalMs, 25, 1000);
            while (!monitorCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(interval, monitorCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (GetDirectoryBytes(workingDirectory) > maxWorkspaceBytes)
                {
                    workspaceExceeded = true;
                    TryKillProcessTree(process);
                    linkedCts.Cancel();
                    break;
                }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
            monitorCts.Cancel();
        }
        catch (OperationCanceledException) when (workspaceExceeded)
        {
            TryKillProcessTree(process);
            await SafeAwaitAsync(monitorTask);
            return (-1, "Workspace output limit exceeded.", false, true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            monitorCts.Cancel();
            await SafeAwaitAsync(monitorTask);
            return (-1, "ffmpeg timed out.", true, false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            monitorCts.Cancel();
            await SafeAwaitAsync(monitorTask);
            throw;
        }

        await SafeAwaitAsync(monitorTask);
        await SafeAwaitAsync(stdoutTask);
        var stderr = await stderrTask;
        return (process.ExitCode, stderr, false, false);
    }

    private static long GetDirectoryBytes(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
            {
                return 0;
            }

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // Ignore transient file locks during polling
                }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static async Task DrainStreamAsync(StreamReader reader, CancellationToken ct)
    {
        var buf = new char[2048];
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct) == 0)
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxBytes, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[2048];
        var maxChars = Math.Max(2048, maxBytes);

        while (!ct.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            var remaining = maxChars - sb.Length;
            if (remaining > 0)
            {
                sb.Append(buf, 0, Math.Min(read, remaining));
            }
        }

        return sb.ToString();
    }

    private static async Task SafeAwaitAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // Ignore cancellation/cleanup exceptions
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
    }

    [GeneratedRegex(@"BANDWIDTH=(\d+)")]
    private static partial Regex BandwidthRegex();
}
