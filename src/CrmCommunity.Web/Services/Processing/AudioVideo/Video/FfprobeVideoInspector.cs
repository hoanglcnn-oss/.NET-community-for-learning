using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Video;

public sealed class FfprobeVideoInspector : IVideoInspector
{
    private readonly VideoProcessingOptions _options;

    public FfprobeVideoInspector(IOptions<VideoProcessingOptions> options)
    {
        _options = options.Value;
    }

    /*  - Kiểm tra file tồn tại, không rỗng và không vượt giới hạn dung lượng.
        - Gọi ffprobe để đọc thông tin video.
        - Kiểm soát timeout và lỗi subprocess.
        - Chuyển JSON thu được cho ParseFfprobeJson().*/
    public async Task<VideoInspectionResult> InspectAsync(string sourceFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return VideoInspectionResult.Failure(
                VideoInspectionFailureReason.FileNotFound,
                $"Source file '{sourceFilePath}' does not exist.");
        }

        var fileInfo = new FileInfo(sourceFilePath);
        if (fileInfo.Length <= 0)
        {
            return VideoInspectionResult.Failure(
                VideoInspectionFailureReason.EmptyFile,
                "Source video file is empty.",
                fileInfo.Length);
        }

        if (fileInfo.Length > _options.MaxVideoSizeBytes)
        {
            return VideoInspectionResult.Failure(
                VideoInspectionFailureReason.FileTooLarge,
                $"Source video size {fileInfo.Length} bytes exceeds MaxVideoSizeBytes ({_options.MaxVideoSizeBytes} bytes).",
                fileInfo.Length);
        }
        /*  Ý nghĩa:
        -v error: Giảm lượng log, chỉ hiển thị lỗi.
        -print_format json: Xuất kết quả dưới dạng JSON.
        -show_format: Thu thập thông tin container.
        -show_streams: Thu thập thông tin của các media stream bên trong container.*/
        var args = $"-v error -print_format json -show_format -show_streams \"{sourceFilePath}\"";
        var (exitCode, stdout, stderr, timedOut) = await RunProcessCaptureAsync(
            _options.FfprobeExecutablePath,
            args,
            TimeSpan.FromSeconds(Math.Max(1, _options.FfprobeTimeoutSeconds)),
            _options.MaxSubprocessLogBytes,
            ct);

        if (timedOut)
        {
            return VideoInspectionResult.Failure(
                VideoInspectionFailureReason.ProbeTimeout,
                $"ffprobe timed out after {_options.FfprobeTimeoutSeconds}s.",
                fileInfo.Length);
        }

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            var reason = string.IsNullOrWhiteSpace(stderr)
                ? $"ffprobe exited with code {exitCode}."
                : $"ffprobe exited with code {exitCode}: {stderr.Trim()}";
            return VideoInspectionResult.Failure(
                VideoInspectionFailureReason.InvalidOrCorrupt,
                reason,
                fileInfo.Length);
        }

        return ParseFfprobeJson(stdout, fileInfo.Length, _options);
    }

    internal static VideoInspectionResult ParseFfprobeJson(
        string json,
        long fileSizeBytes,
        VideoProcessingOptions options)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? containerFormat = null;
            double formatDuration = 0;
            long? overallBitrate = null;

            if (root.TryGetProperty("format", out var formatEl) && formatEl.ValueKind == JsonValueKind.Object)
            {
                containerFormat = GetString(formatEl, "format_name");
                formatDuration = ParseDouble(formatEl, "duration");
                overallBitrate = ParseLongNullable(formatEl, "bit_rate");
            }

            if (!root.TryGetProperty("streams", out var streamsEl) || streamsEl.ValueKind != JsonValueKind.Array)
            {
                return VideoInspectionResult.Failure(
                    VideoInspectionFailureReason.InvalidOrCorrupt,
                    "ffprobe output does not contain streams.",
                    fileSizeBytes);
            }

            JsonElement? videoStream = null;
            int videoStreamIndex = -1;
            JsonElement? audioStream = null;
            int? audioStreamIndex = null;
            int streamCounter = 0;

            foreach (var stream in streamsEl.EnumerateArray())
            {
                var currentIdx = stream.TryGetProperty("index", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out var parsedIdx)
                    ? parsedIdx
                    : streamCounter;
                streamCounter++;

                /*  Nghiệp vụ:
                - Chọn video stream đầu tiên không phải ảnh đính kèm.
                - Chọn audio stream đầu tiên nếu có.
                - Không yêu cầu video phải có âm thanh.
                - Không bảo toàn toàn bộ audio track hoặc subtitle track.*/
                var codecType = GetString(stream, "codec_type");
                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase) && videoStream is null)
                {
                    if (IsAttachedPicture(stream))
                    {
                        continue;
                    }

                    videoStream = stream;
                    videoStreamIndex = currentIdx;
                }
                else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase) && audioStream is null)
                {
                    audioStream = stream;
                    audioStreamIndex = currentIdx;
                }
            }

            if (videoStream is null)
            {
                return VideoInspectionResult.Failure(
                    VideoInspectionFailureReason.NoVideoStream,
                    "No primary video stream found in container.",
                    fileSizeBytes);
            }

            var vs = videoStream.Value;
            var rawWidth = GetInt(vs, "width");
            var rawHeight = GetInt(vs, "height");
            if (rawWidth <= 0 || rawHeight <= 0)
            {
                return VideoInspectionResult.Failure(
                    VideoInspectionFailureReason.InvalidDimensions,
                    $"Invalid video dimensions {rawWidth}x{rawHeight}.",
                    fileSizeBytes);
            }

            var rotation = ExtractRotationDegrees(vs);
            var swapDims = rotation is 90 or 270;
            var effWidth = swapDims ? rawHeight : rawWidth;
            var effHeight = swapDims ? rawWidth : rawHeight;

            if (!IsWithinResolutionBounds(effWidth, effHeight, options.MaxLongSide, options.MaxShortSide))
            {
                return VideoInspectionResult.Failure(
                    VideoInspectionFailureReason.ResolutionTooLarge,
                    $"Effective resolution {effWidth}x{effHeight} exceeds bounds (long <= {options.MaxLongSide}, short <= {options.MaxShortSide}).",
                    fileSizeBytes);
            }

            var streamDuration = ParseDouble(vs, "duration");
            var duration = formatDuration > 0 ? formatDuration : streamDuration;
            if (duration <= 0 || double.IsNaN(duration) || double.IsInfinity(duration))
            {
                return VideoInspectionResult.Failure(
                    VideoInspectionFailureReason.InvalidDuration,
                    $"Invalid video duration ({duration}).",
                    fileSizeBytes);
            }

            if (duration > options.MaxDurationSeconds)
            {
                return VideoInspectionResult.Failure(
                    VideoInspectionFailureReason.DurationTooLong,
                    $"Video duration {duration:F2}s exceeds MaxDurationSeconds ({options.MaxDurationSeconds}s).",
                    fileSizeBytes);
            }

            var avgFps = ParseFraction(GetString(vs, "avg_frame_rate"));
            var nominalFps = ParseFraction(GetString(vs, "r_frame_rate"));
            // Mức chênh lệch vượt 10% -> đánh dấu video có khả năng sử dụng variable frame rate.
            var isVfr = avgFps > 0 && nominalFps > 0 &&
                        Math.Abs(nominalFps - avgFps) / Math.Max(nominalFps, avgFps) > 0.10;

            var hasAudio = audioStream is not null;
            string? audioCodec = null;
            int? audioChannels = null;
            int? audioSampleRate = null;
            long? audioBitrate = null;

            if (audioStream is { } aus)
            {
                audioCodec = GetString(aus, "codec_name");
                var ch = GetInt(aus, "channels");
                audioChannels = ch > 0 ? ch : null;
                var sr = (int)ParseLongNullable(aus, "sample_rate").GetValueOrDefault();
                audioSampleRate = sr > 0 ? sr : null;
                audioBitrate = ParseLongNullable(aus, "bit_rate");
            }

            return new VideoInspectionResult(
                IsValid: true,
                FailureReason: VideoInspectionFailureReason.None,
                Detail: null,
                FileSizeBytes: fileSizeBytes,
                ContainerFormat: containerFormat,
                VideoCodec: GetString(vs, "codec_name"),
                VideoProfile: GetString(vs, "profile"),
                PixelFormat: GetString(vs, "pix_fmt"),
                RawWidth: rawWidth,
                RawHeight: rawHeight,
                RotationDegrees: rotation,
                EffectiveWidth: effWidth,
                EffectiveHeight: effHeight,
                DurationSeconds: duration,
                AverageFrameRate: avgFps,
                NominalFrameRate: nominalFps,
                IsVariableFrameRate: isVfr,
                VideoBitrateBps: ParseLongNullable(vs, "bit_rate"),
                OverallBitrateBps: overallBitrate,
                VideoStreamIndex: videoStreamIndex,
                HasAudio: hasAudio,
                AudioStreamIndex: audioStreamIndex,
                AudioCodec: audioCodec,
                AudioChannels: audioChannels,
                AudioSampleRate: audioSampleRate,
                AudioBitrateBps: audioBitrate);
        }
        catch (JsonException ex)
        {
            return VideoInspectionResult.Failure(
                VideoInspectionFailureReason.InvalidOrCorrupt,
                $"Failed to parse ffprobe JSON: {ex.Message}",
                fileSizeBytes);
        }
    }

    internal static bool IsWithinResolutionBounds(int effWidth, int effHeight, int maxLongSide, int maxShortSide)
    {
        if (effWidth <= 0 || effHeight <= 0)
        {
            return false;
        }

        /* Không cố định Width ≤ 3840 và Height ≤ 2160, mà cho phép 
        Video ngang: 3840 × 2160 / Video dọc: 2160 × 3840.*/
        var longSide = Math.Max(effWidth, effHeight);
        var shortSide = Math.Min(effWidth, effHeight);
        return longSide <= maxLongSide && shortSide <= maxShortSide;
    }

    internal static int ExtractRotationDegrees(JsonElement videoStream)
    {
        if (videoStream.TryGetProperty("tags", out var tags) &&
            tags.ValueKind == JsonValueKind.Object &&
            tags.TryGetProperty("rotate", out var rotateTag))
        {
            var raw = rotateTag.ValueKind == JsonValueKind.Number
                ? rotateTag.GetDouble()
                : double.TryParse(rotateTag.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0;
            return NormalizeRotation(raw);
        }

        if (videoStream.TryGetProperty("side_data_list", out var sideDataList) &&
            sideDataList.ValueKind == JsonValueKind.Array)
        {
            foreach (var sd in sideDataList.EnumerateArray())
            {
                if (sd.TryGetProperty("rotation", out var rotEl))
                {
                    var raw = rotEl.ValueKind == JsonValueKind.Number
                        ? rotEl.GetDouble()
                        : double.TryParse(rotEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                            ? parsed
                            : 0;
                    return NormalizeRotation(raw);
                }
            }
        }

        return 0;
    }

    private static int NormalizeRotation(double rawDegrees)
    {
        var rounded = (int)Math.Round(rawDegrees);
        var mod = ((rounded % 360) + 360) % 360;
        return mod switch
        {
            >= 45 and < 135 => 90,
            >= 135 and < 225 => 180,
            >= 225 and < 315 => 270,
            _ => 0
        };
    }

    private static bool IsAttachedPicture(JsonElement stream)
    {
        if (!stream.TryGetProperty("disposition", out var disp) || disp.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return disp.TryGetProperty("attached_pic", out var pic) &&
               pic.ValueKind == JsonValueKind.Number &&
               pic.GetInt32() == 1;
    }

    private static double ParseFraction(string? fraction)
    {
        if (string.IsNullOrWhiteSpace(fraction))
        {
            return 0;
        }

        var parts = fraction.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return num / den;
        }

        return double.TryParse(fraction, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : 0;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static int GetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i)
            ? i
            : 0;

    private static double ParseDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val))
        {
            return 0;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out var d))
        {
            return d;
        }

        if (val.ValueKind == JsonValueKind.String &&
            double.TryParse(val.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0;
    }

    private static long? ParseLongNullable(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var l))
        {
            return l;
        }

        if (val.ValueKind == JsonValueKind.String &&
            long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> RunProcessCaptureAsync(
        string executable,
        string arguments,
        TimeSpan timeout,
        int maxOutputBytes,
        CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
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
                return (-1, string.Empty, $"Failed to start '{executable}'.", false);
            }
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, $"Failed to start '{executable}': {ex.Message}", false);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var stdoutTask = ReadStreamBoundedAsync(process.StandardOutput, maxOutputBytes, timeoutCts.Token);
        var stderrTask = ReadStreamBoundedAsync(process.StandardError, maxOutputBytes, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            return (-1, string.Empty, "ffprobe timed out.", true);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return (process.ExitCode, stdout, stderr, false);
    }

    private static async Task<string> ReadStreamBoundedAsync(StreamReader reader, int maxBytes, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        var totalChars = 0;
        var maxChars = Math.Max(4096, maxBytes);

        while (!ct.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            var remaining = maxChars - totalChars;
            if (remaining > 0)
            {
                var toTake = Math.Min(read, remaining);
                sb.Append(buffer, 0, toTake);
                totalChars += toTake;
            }
        }

        return sb.ToString();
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
}
