using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Video;

// Bộ xử lý video bằng FFmpeg: chuẩn hóa video nguồn sang bộ output HLS (adaptive streaming:
// poster.webp + master.m3u8 + media playlist từng rendition + segments .ts).
// Lưu ý: HLS tối ưu trải nghiệm phát, KHÔNG cam kết tổng dung lượng output nhỏ hơn file gốc.
//
// PSEUDOCODE TỔNG QUAN (có SemaphoreSlim giới hạn đồng thời, timeout & giám sát MaxTempWorkspaceBytes):
//   1. Inspect: dùng existingInspection hoặc gọi IVideoInspector.InspectAsync (lỗi / VideoStreamIndex < 0 -> Reject).
//   2. Plan: ComputeTargetFps() + BuildRenditionPlan() -> chọn các mức chất lượng phù hợp nguồn, tránh upscale & trùng lặp.
//   3. Transcode & Package: chạy FFmpeg xuất poster + HLS; timeout / vượt workspace -> dọn output dở & trả Failure.
//   4. ValidateHlsOutputs(): kiểm tra đầy đủ & nhất quán poster, master playlist, media playlists và segments trước khi publish.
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

    // Điều phối pipeline video: inspect -> lập rendition plan -> chạy FFmpeg HLS có guard -> validate output.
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

            if (inspection.VideoStreamIndex < 0)
            {
                return VideoProcessingResult.Failure(
                    _options.ProfileId,
                    _options.ProfileVersion,
                    VideoInspectionFailureReason.NoVideoStream.ToString(),
                    "Inspection result does not specify a valid VideoStreamIndex.",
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

            try
            {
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
                    CleanupOwnedOutputs(outputDirectory, plans);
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
                    CleanupOwnedOutputs(outputDirectory, plans);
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
                    CleanupOwnedOutputs(outputDirectory, plans);
                    return VideoProcessingResult.Failure(
                        _options.ProfileId,
                        _options.ProfileVersion,
                        "TranscodeFailed",
                        $"ffmpeg exited with code {transcodeRun.ExitCode}: {transcodeRun.Stderr}",
                        inspection,
                        sw.ElapsedMilliseconds);
                }

                var posterArgs = BuildPosterArguments(sourceFilePath, inspection, _options);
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
                    CleanupOwnedOutputs(outputDirectory, plans);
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
                    CleanupOwnedOutputs(outputDirectory, plans);
                    return VideoProcessingResult.Failure(
                        _options.ProfileId,
                        _options.ProfileVersion,
                        "PosterFailed",
                        $"Poster generation failed (exit={posterRun.ExitCode}, timedOut={posterRun.TimedOut}): {posterRun.Stderr}",
                        inspection,
                        sw.ElapsedMilliseconds);
                }

                var validated = ValidateHlsOutputs(outputDirectory, inspection, plans, targetFps, _options, sw.ElapsedMilliseconds);
                if (!validated.IsSuccess)
                {
                    CleanupOwnedOutputs(outputDirectory, plans);
                }

                return validated;
            }
            catch (OperationCanceledException)
            {
                CleanupOwnedOutputs(outputDirectory, plans);
                throw;
            }
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    // Tính FPS đích từ video nguồn và kẹp trần maxOutputFps.
    internal static double ComputeTargetFps(VideoInspectionResult inspection, double maxOutputFps)
    {
        /*  Nghiệp vụ:
        1. Ưu tiên Average FPS của source.
        2. Nếu không có, sử dụng Nominal FPS.
        3. Nếu cả hai không xác định được, sử dụng 24 FPS.
        4. Giới hạn FPS tối đa theo processing profile.
        5. Làm tròn FPS nếu source được nhận diện là VFR.*/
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

    // Lập kế hoạch các rendition HLS phù hợp với độ phân giải nguồn (không upscale, tránh rendition dư thừa).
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
        /*  Policy:
            1. No Upscaling: Không tạo phiên bản lớn hơn source đối với video có kích thước thông thường.
            2. Minimum Rendition Gap: Nếu source chỉ có cạnh ngắn 400 px, 
                việc tạo thêm một rendition 360p có thể mang lại quá ít khác biệt
                so với chi phí encode và lưu trữ thêm.*/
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

    // Sử dụng h.264 + pixel format yuv420p 
    // -> cần làm chẵn để đáp ứng kích thước -> hạn chế lỗi encode
    private static int MakeEven(int value) => Math.Max(2, value & ~1);

    internal static string BuildFfmpegHlsArguments(
        string sourceFilePath,
        VideoInspectionResult inspection,
        IReadOnlyList<VideoRenditionPlan> plans,
        VideoProcessingOptions options)
    {
        var sb = new StringBuilder();
        sb.Append("-y -hide_banner -loglevel error ");
        sb.Append("-xerror -err_detect explode ");
        sb.Append($"-i \"{sourceFilePath}\" ");

        var videoInputSpec = $"[0:{inspection.VideoStreamIndex}]";

        // Filter complex: split into N rungs, normalize FPS, scale to even dimensions, yuv420p
        sb.Append("-filter_complex \"");
        if (plans.Count == 1)
        {
            var p = plans[0];
            var fpsStr = p.TargetFps.ToString("0.###", CultureInfo.InvariantCulture);
            sb.Append($"{videoInputSpec}fps={fpsStr},scale={p.Width}:{p.Height}:flags=lanczos,format=yuv420p[vout0]");
        }
        else
        {
            /*  Filter	        Trách nhiệm
                split:          Chia video thành các nhánh xử lý
                fps:            Chuẩn hóa frame rate
                scale:          Thay đổi kích thước
                lanczos:        Phương pháp nội suy khi scale
                format=yuv420p:	Chuẩn hóa pixel format */
            sb.Append($"{videoInputSpec}split={plans.Count}");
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

            /*  -Keyframe là điểm mà quá trình giải mã video có thể bắt đầu
                 mà không cần phụ thuộc vào những frame trước đó
                 theo cách của các frame dự đoán thông thường.
                -GOP là nhóm frame được tổ chức giữa các keyframe.*/
            var gop = Math.Max(1, (int)Math.Round(p.TargetFps * segSec));

            sb.Append($"-map \"[vout{i}]\" ");
            // libx264: encoder tạo video theo chuẩn H.264
            // preset: tốc độ encode, càng chậm chất lượng càng tốt
            // crf: chất lượng video, càng nhỏ càng tốt (trong khoảng 0-51)
            sb.Append($"-c:v:{i} libx264 -preset {options.Preset} -crf {options.Crf} ");
            // maxrate và bufsize: giới hạn bitrate tối đa và bộ đệm
            sb.Append($"-maxrate:v:{i} {p.MaxBitrateKbps}k -bufsize:v:{i} {p.BufSizeKbps}k ");

            sb.Append($"-g:v:{i} {gop} -keyint_min:v:{i} {gop} -sc_threshold:v:{i} 0 ");
            sb.Append($"-force_key_frames:v:{i} \"expr:gte(t,n_forced*{segSec})\" ");


            if (inspection.HasAudio && inspection.AudioStreamIndex.HasValue && p.AudioBitrateKbps.HasValue)
            {
                /*  Nghiệp vụ:
                - Nếu video có âm thanh, encode lại thành AAC.
                - Chuẩn hóa sample rate về 48 kHz.
                - Giữ mono hoặc chuyển về stereo theo policy.
                - Audio bitrate tương ứng với từng rendition.
                - Nếu source không có audio, không tạo một audio track giả.*/
                sb.Append($"-map 0:{inspection.AudioStreamIndex.Value} ");
                sb.Append($"-c:a:{i} aac -ar 48000 -ac {audioChannels} -b:a:{i} {p.AudioBitrateKbps.Value}k ");
                varStreamMapParts.Add($"v:{i},a:{i},name:{p.Name}");
            }
            else
            {
                varStreamMapParts.Add($"v:{i},name:{p.Name}");
            }
        }

        var varStreamMap = string.Join(' ', varStreamMapParts);
        //hls packaging: chia nhỏ video thành các file nhỏ 
        sb.Append($"-f hls -hls_time {segSec} -hls_playlist_type vod -hls_flags independent_segments ");
        sb.Append($"-master_pl_name master.m3u8 -var_stream_map \"{varStreamMap}\" ");
        sb.Append("-hls_segment_filename \"%v/seg%04d.ts\" \"%v/index.m3u8\"");
        /*video-output/ (Ví dụ output)
            ├── poster.webp
            ├── master.m3u8
            ├── 720p/
            │   ├── index.m3u8
            │   ├── seg0000.ts
            │   ├── seg0001.ts
            │   └── ...
            └── 360p/
                ├── index.m3u8
                ├── seg0000.ts
                ├── seg0001.ts
                └── ...
        */
        return sb.ToString();
    }

    internal static string BuildPosterArguments(
        string sourceFilePath,
        VideoInspectionResult inspection,
        VideoProcessingOptions options)
    {
        var seekSec = Math.Min(1.0, Math.Max(0.0, inspection.DurationSeconds * 0.1));
        var seekStr = seekSec.ToString("0.###", CultureInfo.InvariantCulture);
        return $"-y -hide_banner -loglevel error -xerror -err_detect explode -ss {seekStr} -i \"{sourceFilePath}\" -map 0:{inspection.VideoStreamIndex} -frames:v 1 -vf \"scale='min({options.PosterMaxWidth},iw)':-2\" -c:v libwebp -quality {options.PosterQuality} \"poster.webp\"";
    }

    internal static void CleanupOwnedOutputs(string outputDirectory, IReadOnlyList<VideoRenditionPlan> plans)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory))
        {
            return;
        }

        TryDeleteFile(Path.Combine(outputDirectory, "poster.webp"));
        TryDeleteFile(Path.Combine(outputDirectory, "master.m3u8"));

        foreach (var plan in plans)
        {
            TryDeleteDirectory(Path.Combine(outputDirectory, plan.Name));
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of processor-owned artifact
        }
    }

    private static void TryDeleteDirectory(string path)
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
            // Best-effort cleanup of processor-owned directory
        }
    }

    // Kiểm tra tính đầy đủ và nhất quán của poster, master playlist, media playlist và từng segment HLS trước khi publish.
    internal static VideoProcessingResult ValidateHlsOutputs(
        string outputDirectory,
        VideoInspectionResult inspection,
        IReadOnlyList<VideoRenditionPlan> plans,
        double targetFps,
        VideoProcessingOptions options,
        long elapsedMs)
    {
        /*  kiểm tra kiến trúc
        - Poster tồn tại và không rỗng.
        - Master Playlist tồn tại và có định dạng cơ bản hợp lệ.
        - Master Playlist chứa đúng số rendition đã lập kế hoạch.
        - Resolution được khai báo trong playlist khớp với Rendition Plan.
        - Các Media Playlist và segment được tham chiếu phải tồn tại.
        - Đường dẫn playlist và segment phải đáp ứng quy tắc relative path.
        - Không có segment rỗng hoặc file dư thừa trong thư mục rendition.*/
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

        if (!TryParseMasterPlaylist(masterLines, out var masterEntries, out var masterError))
        {
            return VideoProcessingResult.Failure(
                options.ProfileId, options.ProfileVersion, "InvalidOutput", masterError!, inspection, elapsedMs);
        }

        if (masterEntries.Count != plans.Count)
        {
            return VideoProcessingResult.Failure(
                options.ProfileId,
                options.ProfileVersion,
                "InvalidOutput",
                $"master.m3u8 has {masterEntries.Count} rendition(s), expected exactly {plans.Count}.",
                inspection,
                elapsedMs);
        }

        var renditionOutputs = new List<VideoHlsRenditionOutput>(plans.Count);
        long totalOutputBytes = posterSize + masterSize;

        foreach (var plan in plans)
        {
            var expectedMediaRel = $"{plan.Name}/index.m3u8";
            if (!masterEntries.TryGetValue(expectedMediaRel, out var streamInfo))
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"master.m3u8 does not reference '{expectedMediaRel}'.",
                    inspection,
                    elapsedMs);
            }

            if (streamInfo.Width != plan.Width || streamInfo.Height != plan.Height)
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"master.m3u8 RESOLUTION for '{expectedMediaRel}' is {streamInfo.Width}x{streamInfo.Height}, expected {plan.Width}x{plan.Height}.",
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
            if (!TryParseMediaPlaylist(mediaLines, expectedMediaRel, out var parsedSegments, out var mediaError))
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    mediaError!,
                    inspection,
                    elapsedMs);
            }

            var segments = new List<VideoHlsSegment>(parsedSegments.Count);
            var expectedFilesOnDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "index.m3u8"
            };
            double totalDuration = 0;

            foreach (var (segFile, segDur) in parsedSegments)
            {
                expectedFilesOnDisk.Add(segFile);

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

            var rungDir = Path.Combine(outputDirectory, plan.Name);
            var actualFilesOnDisk = Directory.EnumerateFiles(rungDir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(rungDir, f).Replace('\\', '/'))
                .ToList();

            var orphanFiles = actualFilesOnDisk.Where(f => !expectedFilesOnDisk.Contains(f)).ToList();
            if (orphanFiles.Count > 0)
            {
                return VideoProcessingResult.Failure(
                    options.ProfileId,
                    options.ProfileVersion,
                    "InvalidOutput",
                    $"Rendition directory '{plan.Name}' contains unexpected unreferenced file(s): {string.Join(", ", orphanFiles)}.",
                    inspection,
                    elapsedMs);
            }

            /*  Kiểm tra thời lượng: chấp nhận sai lệch tối thiểu 2 giây,
                hoặc 5% thời lượng source, tùy cái nào lớn hơn*/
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
                BandwidthBps: streamInfo.Bandwidth,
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
                if (other.Segments.Count != baseline.Segments.Count) //Các rendition phải có cùng số segment.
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
                    if (diff > 0.5) //Thời lượng của từng segment tương ứng không được chênh quá 0.5 giây.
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
            ProfileId: options.ProfileId, //Processing Profile
            ProfileVersion: options.ProfileVersion,
            Inspection: inspection, //Inspection Result
            TargetFps: targetFps, //Target FPS
            PosterRelativePath: "poster.webp", //Poster
            PosterSizeBytes: posterSize,
            MasterPlaylistRelativePath: "master.m3u8", //Master Playlist
            MasterPlaylistSizeBytes: masterSize,
            Renditions: renditionOutputs, //Danh sách rendition và segment
            TotalOutputBytes: totalOutputBytes, //Tổng dung lượng output
            ElapsedMs: elapsedMs); //Thời gian xử lý
    }

    private static bool TryParseMasterPlaylist(
        string[] lines,
        out Dictionary<string, (int Bandwidth, int Width, int Height)> entries,
        out string? error)
    {
        entries = new Dictionary<string, (int, int, int)>(StringComparer.Ordinal);
        error = null;
        (int Bandwidth, int Width, int Height)? pending = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                if (pending.HasValue)
                {
                    error = "master.m3u8 has consecutive #EXT-X-STREAM-INF entries without a URI.";
                    return false;
                }

                var bwMatch = BandwidthRegex().Match(line);
                if (!bwMatch.Success || !int.TryParse(bwMatch.Groups[1].Value, out var bw) || bw <= 0)
                {
                    error = $"master.m3u8 has invalid BANDWIDTH in '{line}'.";
                    return false;
                }

                var resMatch = ResolutionRegex().Match(line);
                if (!resMatch.Success ||
                    !int.TryParse(resMatch.Groups[1].Value, out var w) || w <= 0 ||
                    !int.TryParse(resMatch.Groups[2].Value, out var h) || h <= 0)
                {
                    error = $"master.m3u8 has invalid RESOLUTION in '{line}'.";
                    return false;
                }

                pending = (bw, w, h);
            }
            else if (!line.StartsWith('#'))
            {
                if (!pending.HasValue)
                {
                    error = $"master.m3u8 has URI '{line}' without preceding #EXT-X-STREAM-INF.";
                    return false;
                }

                if (!IsSafeRelativePlaylistPath(line))
                {
                    error = $"master.m3u8 has unsafe or non-relative URI '{line}'.";
                    return false;
                }

                if (!entries.TryAdd(line, pending.Value))
                {
                    error = $"master.m3u8 has duplicate rendition URI '{line}'.";
                    return false;
                }

                pending = null;
            }
        }

        if (pending.HasValue)
        {
            error = "master.m3u8 ends with trailing #EXT-X-STREAM-INF without URI.";
            return false;
        }

        return true;
    }

    private static bool TryParseMediaPlaylist(
        string[] lines,
        string playlistName,
        out List<(string FileName, double Duration)> segments,
        out string? error)
    {
        segments = [];
        error = null;

        if (lines.Length == 0 ||
            !string.Equals(lines[0].Trim(), "#EXTM3U", StringComparison.Ordinal) ||
            !lines.Any(l => string.Equals(l.Trim(), "#EXT-X-ENDLIST", StringComparison.Ordinal)))
        {
            error = $"Media playlist '{playlistName}' is incomplete (missing #EXTM3U or #EXT-X-ENDLIST).";
            return false;
        }

        var seenSegments = new HashSet<string>(StringComparer.Ordinal);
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
                if (pendingDuration.HasValue)
                {
                    error = $"Media playlist '{playlistName}' has consecutive #EXTINF tags without segment URI.";
                    return false;
                }

                var afterColon = line["#EXTINF:".Length..];
                var commaIdx = afterColon.IndexOf(',');
                var numPart = commaIdx >= 0 ? afterColon[..commaIdx] : afterColon;
                if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var dur) ||
                    !double.IsFinite(dur) || dur <= 0)
                {
                    error = $"Media playlist '{playlistName}' has invalid #EXTINF duration '{line}'.";
                    return false;
                }

                pendingDuration = dur;
            }
            else if (!line.StartsWith('#'))
            {
                if (!pendingDuration.HasValue)
                {
                    error = $"Media playlist '{playlistName}' has segment URI '{line}' without preceding #EXTINF.";
                    return false;
                }

                if (!IsSafeSingleSegmentName(line))
                {
                    error = $"Non-relative or unsafe segment reference '{line}' in '{playlistName}'.";
                    return false;
                }

                if (!seenSegments.Add(line))
                {
                    error = $"Duplicate segment reference '{line}' in '{playlistName}'.";
                    return false;
                }

                segments.Add((line, pendingDuration.Value));
                pendingDuration = null;
            }
        }

        if (pendingDuration.HasValue)
        {
            error = $"Media playlist '{playlistName}' ends with trailing #EXTINF without segment URI.";
            return false;
        }

        if (segments.Count == 0)
        {
            error = $"Media playlist '{playlistName}' contains zero segments.";
            return false;
        }

        return true;
    }

    private static bool IsSafeRelativePlaylistPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            Path.IsPathRooted(path) ||
            path.StartsWith('/') ||
            path.EndsWith('/') ||
            path.Contains('\\') ||
            path.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = path.Split('/');
        return parts.All(p => p.Length > 0 && p != "." && p != "..");
    }

    private static bool IsSafeSingleSegmentName(string fileName)
    {
        return !string.IsNullOrWhiteSpace(fileName) &&
               !Path.IsPathRooted(fileName) &&
               !fileName.Contains('/') &&
               !fileName.Contains('\\') &&
               fileName != "." &&
               fileName != ".." &&
               !fileName.Contains("..", StringComparison.Ordinal);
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
                    linkedCts.Cancel();
                    TryKillProcessTree(process);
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
        if (workspaceExceeded)
        {
            return (-1, "Workspace output limit exceeded.", false, true);
        }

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
                process.WaitForExit(5000);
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

    [GeneratedRegex(@"RESOLUTION=(\d+)x(\d+)")]
    private static partial Regex ResolutionRegex();
}