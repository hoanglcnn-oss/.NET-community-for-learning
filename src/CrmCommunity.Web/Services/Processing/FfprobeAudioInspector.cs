using System.Globalization;
using System.Text;
using System.Text.Json;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing;

internal sealed record AudioProbeParseOutcome(
    AudioInspectionResult Inspection,
    bool NeedsDurationMeasurement);

/// <summary>
/// Inspects local standalone audio files using FFprobe.
/// Validates file size, detected container, codec,
/// audio streams and duration against application policy.
/// Reads EBML DocType to distinguish WebM from Matroska.
/// Falls back to bounded FFmpeg decoding when duration
/// metadata is missing or invalid.
/// Returns inspection metadata for the audio processor.
/// Does not transcode or decide whether to preserve input.
/// </summary>
public sealed class FfprobeAudioInspector : IAudioInspector
{
    private readonly AudioProcessingOptions _options;

    public FfprobeAudioInspector(IOptions<AudioProcessingOptions> options)
    {
        _options = options.Value;
    }

    public async Task<AudioInspectionResult> InspectAsync(string sourceFilePath, CancellationToken ct = default)
        => await InspectAsync(sourceFilePath, AudioInputMode.Audio, ct);

    // Reject missing, empty or oversized files before
    // spawning an external inspection process.
    public async Task<AudioInspectionResult> InspectAsync(
        string sourceFilePath,
        AudioInputMode mode,
        CancellationToken ct = default)
    {
        // Hai mode dùng input-size và validation policy khác nhau; giới hạn extraction là giới hạn video nguồn.
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return AudioInspectionResult.Failure(   // Tạo kết quả inspection thất bại
                AudioInspectionFailureReason.FileNotFound,
                $"Source file '{sourceFilePath}' does not exist.");
        }

        var fullPath = Path.GetFullPath(sourceFilePath);
        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length <= 0)
        {
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.EmptyFile,
                "Source audio file is empty.",
                fileInfo.Length);
        }

        var maxInput = mode == AudioInputMode.VideoExtraction
            ? _options.MaxVideoExtractionInputSizeBytes
            : _options.MaxInputSizeBytes;
        if (fileInfo.Length > maxInput)
        {
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.FileTooLarge,
                $"Source size {fileInfo.Length} bytes exceeds the mode input limit ({maxInput} bytes).",
                fileInfo.Length);
        }

        // FFprobe nhận diện container, còn DocType giúp phân biệt WebM với Matroska khi family cần được xác minh.
        var ebmlDocType = TryReadEbmlDocType(fullPath);    // xác định loại file
        var probeArgs = BuildProbeArguments(fullPath);  // ffprobe -v error -print_format json -show_format -show_streams input.mp3
        var probeTimeout = TimeSpan.FromSeconds(Math.Max(1, _options.FfprobeTimeoutSeconds));
        var probe = await AudioSubprocess.RunTextAsync(
            _options.FfprobeExecutablePath,
            probeArgs,
            probeTimeout,
            _options.MaxSubprocessLogBytes,
            ct);

        if (probe.StartFailed)
        {   // kiểm tra nếu ko chạy được ffprobe
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.ProbeFailed,
                probe.Stderr,
                fileInfo.Length);
        }

        if (probe.TimedOut)
        {   // hết thời gian chờ
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.ProbeTimeout,
                $"ffprobe timed out after {_options.FfprobeTimeoutSeconds}s.",
                fileInfo.Length);
        }

        if (probe.ExitCode != 0 || string.IsNullOrWhiteSpace(probe.Stdout))
        {   // Kết thúc bất thường / không có dữ liệu phân tích
            var detail = string.IsNullOrWhiteSpace(probe.Stderr)
                ? $"ffprobe exited with code {probe.ExitCode}."
                : $"ffprobe exited with code {probe.ExitCode}: {probe.Stderr.Trim()}";
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.InvalidOrCorrupt,
                detail,
                fileInfo.Length);
        }
        // thành công -> phân tích json
        var parsed = ParseFfprobeJson(probe.Stdout, fileInfo.Length, _options, ebmlDocType, mode);
        if (!parsed.Inspection.IsValid)
        {
            return parsed.Inspection;
        }

        if (!parsed.NeedsDurationMeasurement)
        {
            return parsed.Inspection;
        }

        // Một số WebM từ browser không có duration metadata: thiếu metadata không có nghĩa duration bằng 0.
        // Duration đo được dùng để validate; nó không biến metadata thiếu thành metadata đáng tin cho Preserve.
        var measured = await MeasureDecodedDurationAsync(
            fullPath,
            parsed.Inspection.AudioStreamIndex,
            _options,
            ct);

        if (measured.StartFailed)
        {
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.ProbeFailed,
                measured.Error,
                fileInfo.Length);
        }

        if (measured.TimedOut)
        {
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.DurationMeasureTimeout,
                measured.Error,
                fileInfo.Length);
        }

        if (!measured.Success)
        {
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.InvalidOrCorrupt,
                measured.Error,
                fileInfo.Length);
        }

        if (!double.IsFinite(measured.DurationSeconds) || measured.DurationSeconds <= 0)
        {
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.InvalidDuration,
                $"Measured decoded audio duration is invalid ({measured.DurationSeconds}).",
                fileInfo.Length);
        }

        if (measured.DurationSeconds > _options.MaxDurationSeconds)
        {
            return AudioInspectionResult.Failure(
                AudioInspectionFailureReason.DurationTooLong,
                $"Decoded audio duration {measured.DurationSeconds:F2}s exceeds MaxDurationSeconds ({_options.MaxDurationSeconds}s).",
                fileInfo.Length);
        }

        var avgKbps = fileInfo.Length * 8.0 / measured.DurationSeconds / 1000.0;
        return parsed.Inspection with
        {
            DurationSeconds = measured.DurationSeconds,
            HasReliableDurationMetadata = false,
            AverageBitrateKbps = avgKbps
        };
    }

    internal static IReadOnlyList<string> BuildProbeArguments(string sourceFilePath) =>
    [
        "-v", "error",          // Chỉ hiển thị log mức error
        "-print_format", "json",    // Trả metadata dạng JSON
        "-show_format",     // Thông tin format tổng thể (duration, bitrate, container type)
        "-show_streams",    // Thông tin chi tiết từng stream (audio, video, subtitle)
        sourceFilePath      // input
    ]; // Không tự viết thuật toán đọc bitstream MP3 để lấy sample rate, channels hay codec.

    // Decode slightly beyond the allowed duration to detect oversized-duration inputs without decoding the entire file.
    internal static IReadOnlyList<string> BuildDurationMeasureArguments(
        string sourceFilePath,
        int audioStreamIndex,
        int maxDurationSeconds)
    {   // Giới hạn decode tới cap + 1s để phát hiện input vượt policy mà không decode toàn file dài tùy ý.
        // Nếu chỉ decode tối đa 300 giây, 
        // kết quả 300 giây sẽ khó giúp phân biệt file thực sự dài 300 giây 
        // với file dài hơn nhưng đã bị cắt tại giới hạn.
        var boundedSeconds = Math.Max(1, maxDurationSeconds) + 1;
        return
        [
            "-hide_banner",                     // Ẩn banner chào mừng của ffprobe
            "-loglevel", "error",               // Chỉ hiển thị log mức error
            "-nostdin",                         // Không đọc input từ stdin
            "-progress", "pipe:1",              // Xuất progress qua stdout
            "-nostats",                         // Ẩn các thống kê khác
            "-xerror",                          // Báo lỗi
            "-err_detect", "explode",           // Báo lỗi khi có lỗi
            "-i", sourceFilePath,               // Input file
            "-map", $"0:{audioStreamIndex}",    // Chọn audio stream cụ thể
            "-vn",  // Bỏ video,
            "-sn",  // Bỏ subtitle,
            "-dn",  // và data
            "-t", boundedSeconds.ToString(CultureInfo.InvariantCulture),    // Giới hạn duration xử lý
            "-f", "null",                       // Không tạo output file
            "-"
        ];
    }

    internal static AudioProbeParseOutcome ParseFfprobeJson(
        string json,
        long fileSizeBytes,
        AudioProcessingOptions options,
        string? ebmlDocType,
        AudioInputMode mode = AudioInputMode.Audio)
    {
        try
        {   // Đọc json
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? containerFormat = null;
            double formatDuration = 0;

            if (root.TryGetProperty("format", out var formatEl) && formatEl.ValueKind == JsonValueKind.Object)
            {
                containerFormat = GetString(formatEl, "format_name");   //helper (như ParseDouble) đọc giá trị metadata
                formatDuration = ParseDouble(formatEl, "duration"); //helper trị "duration": 60.0 hoặc "duration": "60.0"
            }

            if (!root.TryGetProperty("streams", out var streamsEl) || streamsEl.ValueKind != JsonValueKind.Array)
            {
                return new AudioProbeParseOutcome(
                    AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.InvalidOrCorrupt,
                        "ffprobe output does not contain streams.",
                        fileSizeBytes),
                    false);
            }

            JsonElement? audioStream = null;
            var audioStreamIndex = -1;
            var audioStreamCount = 0;
            var validAudioStreams = new List<(JsonElement Stream, int Index, bool IsDefault)>();
            var hasRealVideo = false;
            var maxRealVideoDuration = 0d;
            var hasAttachedCoverArt = false;
            var streamCounter = 0;

            foreach (var stream in streamsEl.EnumerateArray())
            {   // Kiểm tra streams
                var currentIdx = stream.TryGetProperty("index", out var idxEl) &&
                                 idxEl.ValueKind == JsonValueKind.Number &&
                                 idxEl.TryGetInt32(out var parsedIdx)
                    ? parsedIdx
                    : streamCounter;
                streamCounter++;


                var codecType = GetString(stream, "codec_type");
                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
                {   // FFprobe exposes embedded cover art as a video stream.
                    if (IsAttachedPicture(stream))
                    {
                        hasAttachedCoverArt = true;
                    }
                    else
                    {   // Allow attached pictures, but reject actual video in the standalone audio pipeline.
                        hasRealVideo = true;
                        var streamDuration = ParseDouble(stream, "duration");
                        if (double.IsFinite(streamDuration) && streamDuration > maxRealVideoDuration)
                            maxRealVideoDuration = streamDuration;
                    }
                }
                else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase))
                {
                    audioStreamCount++;
                    var streamCodec = GetString(stream, "codec_name");
                    if (!string.IsNullOrWhiteSpace(streamCodec) &&
                        GetInt(stream, "channels") > 0 &&
                        ParseLongNullable(stream, "sample_rate").GetValueOrDefault() > 0)
                        validAudioStreams.Add((stream, currentIdx, IsDefaultStream(stream)));
                }
            }

            if (mode == AudioInputMode.Audio && hasRealVideo)
            {
                return new AudioProbeParseOutcome(
                    AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.RealVideoStream,
                        "Real video stream found in container; attached cover art is allowed but video is not.",
                        fileSizeBytes),
                    false);
            }

            if (mode == AudioInputMode.VideoExtraction)
            {
                // Extraction chỉ nhận MP4/MOV hoặc WebM có real video; chọn audio default nếu có,
                // nếu không thì lấy audio stream hợp lệ đầu tiên. Audio mode không cho real video.
                var format = (containerFormat ?? string.Empty).ToLowerInvariant();
                var supportedVideoContainer =
                    (format.Contains("webm", StringComparison.Ordinal) &&
                     string.Equals(ebmlDocType, "webm", StringComparison.OrdinalIgnoreCase)) ||
                    format.Split(',').Any(part => part is "mov" or "mp4" or "m4a" or "3gp" or "3g2" or "mj2");
                if (!supportedVideoContainer || !hasRealVideo)
                    return new AudioProbeParseOutcome(AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.UnsupportedFormat,
                        "Extraction accepts only MP4/MOV or WebM files containing a real video stream.",
                        fileSizeBytes), false);
                var sourceVideoDuration = Math.Max(formatDuration, maxRealVideoDuration);
                if (!double.IsFinite(sourceVideoDuration) || sourceVideoDuration <= 0)
                    return new AudioProbeParseOutcome(AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.InvalidDuration,
                        "Video duration metadata is missing or invalid.",
                        fileSizeBytes), false);
                if (sourceVideoDuration > options.MaxDurationSeconds)
                    return new AudioProbeParseOutcome(AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.DurationTooLong,
                        $"Video duration {sourceVideoDuration:F2}s exceeds MaxDurationSeconds ({options.MaxDurationSeconds}s).",
                        fileSizeBytes), false);
                formatDuration = sourceVideoDuration;

                var selected = validAudioStreams.FirstOrDefault(item => item.IsDefault);
                if (selected.Stream.ValueKind == JsonValueKind.Undefined)
                    selected = validAudioStreams.FirstOrDefault();
                if (selected.Stream.ValueKind != JsonValueKind.Undefined)
                {
                    audioStream = selected.Stream;
                    audioStreamIndex = selected.Index;
                }
            }
            else if (validAudioStreams.Count > 0)
            {
                audioStream = validAudioStreams[0].Stream;
                audioStreamIndex = validAudioStreams[0].Index;
            }

            if (audioStream is null)
            {
                return new AudioProbeParseOutcome(
                    AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.NoAudioStream,
                        "No audio stream found in container.",
                        fileSizeBytes),
                    false);
            }

            var audio = audioStream.Value;
            var codec = GetString(audio, "codec_name");
            var channels = GetInt(audio, "channels");
            var sampleRate = (int)ParseLongNullable(audio, "sample_rate").GetValueOrDefault();
            if (string.IsNullOrWhiteSpace(codec) || channels <= 0 || sampleRate <= 0)
            {
                return new AudioProbeParseOutcome(
                    AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.InvalidOrCorrupt,
                        "Audio stream is missing codec, channel, or sample-rate metadata.",
                        fileSizeBytes),
                    false);
            }

            var family = AudioInputFamily.Unknown;
            // Audio upload yêu cầu một cặp container–codec được hỗ trợ. Extraction chỉ cần stream audio
            // hợp lệ để transcode, nên không giới hạn source audio vào các family của upload audio thường.
            if (mode == AudioInputMode.Audio &&
                !TryClassifyFamily(containerFormat, codec, ebmlDocType, out family, out var familyError))
            {
                return new AudioProbeParseOutcome(
                    AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.UnsupportedFormat,
                        familyError!,
                        fileSizeBytes),
                    false);
            }
            var reliableDuration = double.IsFinite(formatDuration) && formatDuration > 0;
            if (reliableDuration)
            {
                if (formatDuration > options.MaxDurationSeconds)
                {
                    return new AudioProbeParseOutcome(
                        AudioInspectionResult.Failure(
                            AudioInspectionFailureReason.DurationTooLong,
                            $"Audio duration {formatDuration:F2}s exceeds MaxDurationSeconds ({options.MaxDurationSeconds}s).",
                            fileSizeBytes),
                        false);
                }
            }

            var selectedAudioDuration = mode == AudioInputMode.VideoExtraction
                ? ParseDouble(audio, "duration")
                : formatDuration;
            if (mode == AudioInputMode.VideoExtraction &&
                (!double.IsFinite(selectedAudioDuration) || selectedAudioDuration <= 0))
                selectedAudioDuration = formatDuration;
            if (double.IsFinite(selectedAudioDuration) && selectedAudioDuration > options.MaxDurationSeconds)
                return new AudioProbeParseOutcome(
                    AudioInspectionResult.Failure(
                        AudioInspectionFailureReason.DurationTooLong,
                        $"Selected audio duration {selectedAudioDuration:F2}s exceeds MaxDurationSeconds ({options.MaxDurationSeconds}s).",
                        fileSizeBytes),
                    false);

            var duration = double.IsFinite(selectedAudioDuration) && selectedAudioDuration > 0
                ? selectedAudioDuration
                : double.NaN;
            // Estimate = toàn bộ file bytes / duration. Với VideoExtraction nó gồm cả video;
            // container overhead/cover art cũng nằm trong size. Không nhầm với bitrate riêng của audio stream.
            var averageBitrateKbps = reliableDuration
                ? fileSizeBytes * 8.0 / Math.Max(duration, 0.001) / 1000.0
                : double.NaN;

            var result = new AudioInspectionResult(
                IsValid: true,
                FailureReason: AudioInspectionFailureReason.None,
                Detail: null,
                FileSizeBytes: fileSizeBytes,
                ContainerFormat: containerFormat,
                InputFamily: family,
                Codec: codec.ToLowerInvariant(),
                AudioStreamIndex: audioStreamIndex,
                AudioStreamCount: audioStreamCount,
                Channels: channels,
                SampleRate: sampleRate,
                DurationSeconds: duration,
                HasReliableDurationMetadata: reliableDuration && double.IsFinite(duration),
                AverageBitrateKbps: averageBitrateKbps,
                StreamBitrateBps: ParseLongNullable(audio, "bit_rate"),
                HasAttachedCoverArt: hasAttachedCoverArt,
                SourceDurationSeconds: formatDuration);

            return new AudioProbeParseOutcome(result, !reliableDuration);
        }
        catch (JsonException ex)
        {
            return new AudioProbeParseOutcome(
                AudioInspectionResult.Failure(
                    AudioInspectionFailureReason.InvalidOrCorrupt,
                    $"Failed to parse ffprobe JSON: {ex.Message}",
                    fileSizeBytes),
                false);
        }
    }

    private static bool IsDefaultStream(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition) &&
        disposition.ValueKind == JsonValueKind.Object &&
        disposition.TryGetProperty("default", out var defaultValue) &&
        ((defaultValue.ValueKind == JsonValueKind.Number &&
          defaultValue.TryGetInt32(out var number) && number == 1) ||
         (defaultValue.ValueKind == JsonValueKind.String &&
          string.Equals(defaultValue.GetString(), "1", StringComparison.Ordinal)));

    internal static bool IsAttachedPicture(JsonElement stream)
    {
        if (!stream.TryGetProperty("disposition", out var disp) || disp.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!disp.TryGetProperty("attached_pic", out var pic))
        {
            return false;
        }

        if (pic.ValueKind == JsonValueKind.Number)
        {
            return pic.TryGetInt32(out var value) && value == 1;
        }

        return pic.ValueKind == JsonValueKind.String &&
               string.Equals(pic.GetString(), "1", StringComparison.Ordinal);
    }
    /// <summary>
    /// FFprobe reports a shared Matroska/WebM format name.
    /// Inspect the EBML header's DocType to distinguish them.
    /// Only WebM is accepted by the standalone audio policy.
    /// </summary>
    internal static string? TryReadEbmlDocType(string path)
    {   // Method đọc tối đa 4.096 bytes đầu tiên của file, rồi chuyển chúng cho ParseEbmlDocType -> không phải full EBML parser.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);   // đọc/ghi file theo stream
            Span<byte> buffer = stackalloc byte[4096];  // Span<byte> để thao tác trên vùng nhớ
            var total = 0;  // stackalloc để cấp phát bộ nhớ trên stack
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer[total..]);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return ParseEbmlDocType(buffer[..total]);
        }
        catch
        {
            return null;
        }
    }

    internal static string? ParseEbmlDocType(ReadOnlySpan<byte> bytes)
    {
        // Kiểm tra EBML signature, header size hữu hạn (tối đa 4 KiB, nằm trong buffer), rồi quét
        // element ID/size để tìm DocType dài 1–32 byte. Không xác thực toàn bộ EBML structure/segment.
        if (bytes.Length < 5 ||
            bytes[0] != 0x1A || bytes[1] != 0x45 || bytes[2] != 0xDF || bytes[3] != 0xA3)
        {
            return null;
        }

        var pos = 4;
        if (!TryReadVint(bytes, ref pos, out var headerSize, out var headerSizeUnknown, preserveMarker: false) ||
            headerSizeUnknown ||
            headerSize == 0 ||
            headerSize > 4096 ||
            pos + (long)headerSize > bytes.Length)
        {
            return null;
        }

        var headerEnd = (int)(pos + (long)headerSize);
        while (pos < headerEnd)
        {
            if (!TryReadVint(bytes, ref pos, out var id, out _, preserveMarker: true))
            {
                return null;
            }
            // Nếu không đọc được size hoặc sizeUnknown, hoặc size lớn hơn buffer, trả về null
            if (!TryReadVint(bytes, ref pos, out var size, out var sizeUnknown, preserveMarker: false) ||
                sizeUnknown ||
                size > (ulong)(bytes.Length - pos))
            {
                return null;
            }

            if (id == 0x4282)
            {
                if (size == 0 || size > 32)
                {
                    return null;
                }
                // tìm thấy DocType
                return Encoding.ASCII.GetString(bytes.Slice(pos, (int)size));
            }

            pos += (int)size;
        }

        return null;
    }

    // VINT:Variable-Length Integer - số nguyên được biểu diễn bằng số lượng byte thay đổi.
    private static bool TryReadVint(
        ReadOnlySpan<byte> bytes,
        ref int pos,
        out ulong value,
        out bool unknown,
        bool preserveMarker)
    {
        // EBML VINT bắt đầu bằng bit marker xác định độ dài; giữ marker cho element ID,
        // bỏ marker cho size/value. Giá trị all-ones ở size biểu thị unknown length và bị caller reject.
        value = 0;
        unknown = false;
        if (pos >= bytes.Length)
        {
            return false;
        }

        var first = bytes[pos];
        if (first == 0)
        {
            return false;
        }

        var mask = 0x80;
        var length = 1;
        while ((first & mask) == 0)
        {
            mask >>= 1;
            length++;
            if (length > 8)
            {
                return false;
            }
        }

        if (pos + length > bytes.Length)
        {
            return false;
        }

        value = preserveMarker ? first : (ulong)(first & (mask - 1));
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | bytes[pos + i];
        }

        if (!preserveMarker)
        {
            var allOnes = (1UL << (7 * length)) - 1;
            unknown = value == allOnes;
        }

        pos += length;
        return true;
    }

    // Classify inputs using the detected container and codec, rather than trusting the filename extension.
    // This allowlist is application policy, not FFmpeg's complete list of supported formats.
    private static bool TryClassifyFamily(
        string? containerFormat,
        string codec,
        string? ebmlDocType,
        out AudioInputFamily family,
        out string? error)
    {
        // FFprobe format_name và codec_name được kiểm tra cùng nhau: extension/MIME không xác nhận payload.
        // WebM còn cần DocType webm vì FFprobe có thể gọi cả WebM và Matroska là matroska,webm.
        family = AudioInputFamily.Unknown;
        error = null;
        var format = (containerFormat ?? string.Empty).ToLowerInvariant();
        var codecLower = codec.ToLowerInvariant();

        if (format.Contains("matroska", StringComparison.Ordinal) ||
            format.Contains("webm", StringComparison.Ordinal))
        {
            if (!string.Equals(ebmlDocType, "webm", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Container '{containerFormat}' is not WebM (EBML DocType '{ebmlDocType ?? "unknown"}').";
                return false;
            }

            if (!string.Equals(codecLower, "opus", StringComparison.Ordinal))
            {
                error = $"WebM audio codec '{codec}' is not allowed; only Opus is accepted.";
                return false;
            }

            family = AudioInputFamily.WebmOpus;
            return true;
        }

        if (format == "ogg" || format.StartsWith("ogg,", StringComparison.Ordinal))
        {
            if (!string.Equals(codecLower, "opus", StringComparison.Ordinal))
            {
                error = $"OGG audio codec '{codec}' is not allowed; only Opus is accepted.";
                return false;
            }

            family = AudioInputFamily.OggOpus;
            return true;
        }

        if (format == "mp3")
        {
            if (!string.Equals(codecLower, "mp3", StringComparison.Ordinal))
            {
                error = $"MP3 container codec '{codec}' is not allowed.";
                return false;
            }

            family = AudioInputFamily.Mp3;
            return true;
        }

        if (format.Contains("mp4", StringComparison.Ordinal) ||
            format.Contains("m4a", StringComparison.Ordinal) ||
            format.Contains("mov", StringComparison.Ordinal) ||
            format == "aac")
        {
            if (!string.Equals(codecLower, "aac", StringComparison.Ordinal))
            {
                error = $"M4A/MP4 audio codec '{codec}' is not allowed; only AAC is accepted.";
                return false;
            }

            family = AudioInputFamily.M4aAac;
            return true;
        }

        if (format == "wav")
        {
            if (!codecLower.StartsWith("pcm_", StringComparison.Ordinal))
            {
                error = $"WAV audio codec '{codec}' is not allowed; only PCM is accepted.";
                return false;
            }

            family = AudioInputFamily.WavPcm;
            return true;
        }

        error = $"Unsupported audio container '{containerFormat}' with codec '{codec}'.";
        return false;
    }

    private async Task<DurationMeasureOutcome> MeasureDecodedDurationAsync(
        string sourceFilePath,
        int audioStreamIndex,
        AudioProcessingOptions options,
        CancellationToken ct)
    {
        var args = BuildDurationMeasureArguments(sourceFilePath, audioStreamIndex, options.MaxDurationSeconds);
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.DurationMeasureTimeoutSeconds));
        var run = await AudioSubprocess.RunTextAsync(
            options.FfmpegExecutablePath,
            args,
            timeout,
            options.MaxSubprocessLogBytes,
            ct);

        if (run.StartFailed)
        {
            return new DurationMeasureOutcome(false, false, true, 0, run.Stderr);
        }

        if (run.TimedOut)
        {
            return new DurationMeasureOutcome(false, true, false, 0, $"Duration measurement timed out after {options.DurationMeasureTimeoutSeconds}s.");
        }

        if (run.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(run.Stderr)
                ? $"ffmpeg duration measurement exited with code {run.ExitCode}."
                : $"ffmpeg duration measurement failed ({run.ExitCode}): {run.Stderr.Trim()}";
            return new DurationMeasureOutcome(false, false, false, 0, detail);
        }

        var duration = ParseProgressDuration(run.Stdout);
        return new DurationMeasureOutcome(true, false, false, duration, string.Empty);
    }

    //Method này duyệt các dòng, lấy timestamp dương cuối cùng
    internal static double ParseProgressDuration(string progressOutput)
    {
        long lastMicroseconds = 0;
        double lastParsedSeconds = 0;

        foreach (var rawLine in progressOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
            {   // ưu tiên out_time_us
                var value = line["out_time_us=".Length..].Trim();
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us > 0)
                {
                    lastMicroseconds = us;
                }
            }
            else if (line.StartsWith("out_time=", StringComparison.Ordinal))
            {   // nếu không có thì dùng out_time.
                var value = line["out_time=".Length..].Trim();
                if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero)
                {
                    lastParsedSeconds = parsed.TotalSeconds;
                }
            }
        }

        return lastMicroseconds > 0
            ? lastMicroseconds / 1_000_000.0
            : lastParsedSeconds;
    }   // FFmpeg cung cấp progress timestamp. AI viết logic trích xuất và chuyển nó về đơn vị giây.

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

    private readonly record struct DurationMeasureOutcome(
        bool Success,
        bool TimedOut,
        bool StartFailed,
        double DurationSeconds,
        string Error);
}
