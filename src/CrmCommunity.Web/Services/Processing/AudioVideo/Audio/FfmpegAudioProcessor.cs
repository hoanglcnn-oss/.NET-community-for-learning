using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Audio;

/// <summary>
/// Tạo canonical audio cục bộ theo pipeline Inspect → Preserve/Transcode → Verify → Optional Waveform → Local Output.
/// Preserve chỉ áp dụng cho input đủ điều kiện của audio mode; VideoExtraction luôn transcode.
/// Processor sở hữu file partial và subprocess của mình, nhưng không publish lên S3 hay ghi database;
/// các bước đó thuộc AudioUploadPipelineService.
/// </summary>
public sealed class FfmpegAudioProcessor : IAudioProcessor, IDisposable
{
    public const string OutputFileName = "audio.webm";

    private readonly AudioProcessingOptions _options;
    private readonly IAudioInspector _inspector;
    private readonly FfprobeAudioInspector _outputInspector;
    private readonly SemaphoreSlim _concurrencyGate;

    public FfmpegAudioProcessor(IOptions<AudioProcessingOptions> options, IAudioInspector inspector)
    {
        _options = options.Value;
        _inspector = inspector;
        _outputInspector = new FfprobeAudioInspector(Microsoft.Extensions.Options.Options.Create(CreateVerificationOptions(_options)));
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentJobs));
    }

    public Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        CancellationToken ct = default) =>
        ProcessCoreAsync(sourceFilePath, outputDirectory, preparedInspection: null, AudioInputMode.Audio, ct);

    public Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        AudioInputMode mode,
        CancellationToken ct = default) =>
        ProcessCoreAsync(sourceFilePath, outputDirectory, preparedInspection: null, mode, ct);

    // Reuse input inspection from the upload pipeline.
    // Verify the current payload's mode, size and SHA-256
    // before trusting the prepared inspection.
    public Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        AudioPreparedInspection preparedInspection,
        CancellationToken ct = default) =>
        ProcessCoreAsync(sourceFilePath, outputDirectory, preparedInspection, preparedInspection.InputMode, ct);

    public Task<AudioProcessingResult> ProcessAsync(
        string sourceFilePath,
        string outputDirectory,
        AudioPreparedInspection preparedInspection,
        AudioInputMode mode,
        CancellationToken ct = default) =>
        ProcessCoreAsync(sourceFilePath, outputDirectory, preparedInspection, mode, ct);

    public async Task<AudioPreparedInspection> InspectAsync(
        string sourceFilePath,
        string sourceSha256,
        long sourceSizeBytes,
        AudioInputMode mode,
        CancellationToken ct = default)
    {
        // Inspection chuẩn bị dùng chung budget với ProcessAsync khi pipeline chuyển tiếp prepared result.
        // Semaphore bảo vệ cùng tài nguyên processor; file size phải khớp payload mà caller đã ingest.
        var deadlineUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, _options.ProcessingDeadlineSeconds));
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remaining = deadlineUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new TimeoutException("Audio processing deadline elapsed before inspection.");
        deadlineCts.CancelAfter(remaining);

        await _concurrencyGate.WaitAsync(deadlineCts.Token);
        try
        {
            var inspection = await _inspector.InspectAsync(sourceFilePath, mode, deadlineCts.Token);
            if (inspection.FileSizeBytes != sourceSizeBytes)
                throw new InvalidDataException("Audio inspection size does not match the ingested payload.");
            return new AudioPreparedInspection(inspection, sourceSha256, sourceSizeBytes, deadlineUtc, mode);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    public async Task<AudioPreparedInspection> InspectAsync(
        string sourceFilePath,
        string sourceSha256,
        long sourceSizeBytes,
        CancellationToken ct = default)
    {
        // Overload Audio mặc định giữ tương thích với caller không truyền InputMode.
        var deadlineUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, _options.ProcessingDeadlineSeconds));
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remaining = deadlineUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new TimeoutException("Audio processing deadline elapsed before inspection.");
        deadlineCts.CancelAfter(remaining);

        await _concurrencyGate.WaitAsync(deadlineCts.Token);
        try
        {
            var inspection = await _inspector.InspectAsync(sourceFilePath, deadlineCts.Token);
            if (inspection.FileSizeBytes != sourceSizeBytes)
                throw new InvalidDataException("Audio inspection size does not match the ingested payload.");
            return new AudioPreparedInspection(inspection, sourceSha256, sourceSizeBytes, deadlineUtc);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<AudioProcessingResult> ProcessCoreAsync(
        string sourceFilePath,
        string outputDirectory,
        AudioPreparedInspection? preparedInspection,
        AudioInputMode mode,
        CancellationToken ct)
    {
        // Deadline là budget cho inspection/processing bên trong processor (kể cả chờ concurrency gate),
        // không phải hard timeout cho toàn bộ upload request hoặc các bước ingest/storage bên ngoài.
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("outputDirectory is required.", nameof(outputDirectory));
        }

        var sw = Stopwatch.StartNew();
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadlineSeconds = Math.Max(0, _options.ProcessingDeadlineSeconds);
        var deadlineUtc = preparedInspection?.DeadlineUtc ??
            DateTimeOffset.UtcNow.AddSeconds(deadlineSeconds);
        var remaining = deadlineUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            deadlineCts.Cancel();
        }
        else
        {
            deadlineCts.CancelAfter(remaining);
        }

        var deadlineToken = deadlineCts.Token;
        var acquired = false;
        try
        {
            // Gate giới hạn số job xử lý đồng thời trên instance này. Caller cancellation được giữ riêng
            // với deadline để không biến thao tác hủy của caller thành lỗi timeout thông thường.
            try
            {
                await _concurrencyGate.WaitAsync(deadlineToken);
                acquired = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return Failure("ProcessingTimeout", $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded.", null, null, sw.ElapsedMilliseconds);
            }

            var fullSource = Path.GetFullPath(sourceFilePath);
            var finalPath = Path.GetFullPath(Path.Combine(outputDirectory, OutputFileName));
            var pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (string.Equals(fullSource, finalPath, pathComparison))
            {
                return Failure(
                    "OutputConflictsWithSource",
                    "Output path would overwrite the caller-owned source file.",
                    null,
                    null,
                    sw.ElapsedMilliseconds);
            }

            AudioInspectionResult inspection;
            if (preparedInspection is not null)
            {
                // Prepared inspection chỉ tái sử dụng khi mode, size và SHA-256 của payload hiện tại khớp.
                // Hash chống dùng inspection stale nếu file bị thay giữa upload inspection và processing.
                if (preparedInspection.InputMode != mode)
                    return Failure("PreparedInspectionMismatch", "Prepared inspection mode does not match the requested processing mode.", preparedInspection.Inspection, null, sw.ElapsedMilliseconds);
                try
                {
                    var sourceInfo = new FileInfo(fullSource);
                    var expectedHash = preparedInspection.SourceSha256?.Trim();
                    if (!sourceInfo.Exists ||
                        sourceInfo.Length != preparedInspection.SourceSizeBytes ||
                        expectedHash is null ||
                        expectedHash.Length != 64 ||
                        !expectedHash.All(char.IsAsciiHexDigit))
                    {
                        return Failure(
                            "PreparedInspectionMismatch",
                            "Prepared inspection does not match the source file size or expected hash format.",
                            preparedInspection.Inspection,
                            null,
                            sw.ElapsedMilliseconds);
                    }

                    var actualHash = Convert.ToHexStringLower(await ComputeSha256Async(fullSource, deadlineToken));
                    if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        return Failure(
                            "PreparedInspectionMismatch",
                            "Source file content changed after inspection; refusing to reuse stale inspection.",
                            preparedInspection.Inspection,
                            null,
                            sw.ElapsedMilliseconds);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return Failure("ProcessingTimeout", $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded during source verification.", null, null, sw.ElapsedMilliseconds);
                }

                inspection = preparedInspection.Inspection;
            }
            else
            {
                try
                {
                    inspection = await _inspector.InspectAsync(fullSource, mode, deadlineToken);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return Failure("ProcessingTimeout", $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded during inspection.", null, null, sw.ElapsedMilliseconds);
                }
            }

            if (TryDeadlineFailure(ct, deadlineToken, sw, inspection, null, out var deadlineResult))
            {
                return deadlineResult!;
            }

            if (!inspection.IsValid)
            {
                return Failure(
                    inspection.FailureReason.ToString(),
                    inspection.Detail ?? "Audio inspection failed.",
                    inspection,
                    null,
                    sw.ElapsedMilliseconds);
            }

            // VideoExtraction always transcodes. Preserve is only available for standalone audio inputs.
            var strategy = mode == AudioInputMode.Audio && ShouldPreserve(inspection, _options)
                ? AudioProcessingStrategy.Preserve
                : AudioProcessingStrategy.Transcode;

            // Giới hạn workspace là guard cho temporary output, không phải quota cứng cho disk.
            // Preserve copy có thể kiểm tra size trước; transcode được poll trong lúc FFmpeg ghi output.
            if (strategy == AudioProcessingStrategy.Preserve &&
                inspection.FileSizeBytes > _options.MaxTempWorkspaceBytes)
            {
                return Failure(
                    "WorkspaceLimitExceeded",
                    $"Preserved output size {inspection.FileSizeBytes} bytes exceeds MaxTempWorkspaceBytes ({_options.MaxTempWorkspaceBytes} bytes).",
                    inspection,
                    strategy,
                    sw.ElapsedMilliseconds);
            }

            Directory.CreateDirectory(outputDirectory);
            var tempPath = Path.Combine(
                outputDirectory,
                $".{OutputFileName}.{Guid.NewGuid():N}.partial.webm");

            try
            {
                if (strategy == AudioProcessingStrategy.Preserve)
                {
                    // Copy vào file partial do processor tạo; source vẫn caller-owned và không bị sửa.
                    // Byte identity được xác minh trước khi artifact có thể đi tiếp đến publication boundary.
                    try
                    {
                        await CopyPreserveAsync(fullSource, tempPath, deadlineToken);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        return Failure("ProcessingTimeout", $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded during preserve copy.", inspection, strategy, sw.ElapsedMilliseconds);
                    }

                    if (TryDeadlineFailure(ct, deadlineToken, sw, inspection, strategy, out deadlineResult))
                    {
                        return deadlineResult!;
                    }

                    // Verify preserved content using SHA-256.
                    // Preserve must not modify or re-encode source bytes.
                    if (!await FilesAreByteIdenticalAsync(fullSource, tempPath, deadlineToken))
                    {
                        return Failure("PreserveByteMismatch", "Preserved output is not byte-identical to the source.", inspection, strategy, sw.ElapsedMilliseconds);
                    }
                }
                else
                {
                    // VideoExtraction luôn vào nhánh này; source video không bao giờ được preserve làm audio.
                    var transcodeArgs = BuildTranscodeArguments(fullSource, inspection, tempPath, _options);
                    TranscodeRunOutcome transcodeRun;
                    try
                    {
                        transcodeRun = await RunTranscodeWithGuardsAsync(
                            _options.FfmpegExecutablePath,
                            transcodeArgs,
                            outputDirectory,
                            tempPath,
                            deadlineToken,
                            ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }

                    if (transcodeRun.WorkspaceExceeded)
                    {
                        return Failure(
                            "WorkspaceLimitExceeded",
                            $"Output workspace exceeded MaxTempWorkspaceBytes ({_options.MaxTempWorkspaceBytes} bytes).",
                            inspection,
                            strategy,
                            sw.ElapsedMilliseconds);
                    }

                    if (transcodeRun.TimedOut || (deadlineToken.IsCancellationRequested && !ct.IsCancellationRequested))
                    {
                        return Failure(
                            "ProcessingTimeout",
                            $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded during transcode.",
                            inspection,
                            strategy,
                            sw.ElapsedMilliseconds);
                    }

                    if (transcodeRun.StartFailed)
                    {
                        return Failure(
                            "TranscodeFailed",
                            $"Failed to start ffmpeg: {transcodeRun.Stderr}",
                            inspection,
                            strategy,
                            sw.ElapsedMilliseconds);
                    }

                    if (transcodeRun.ExitCode != 0)
                    {
                        return Failure(
                            "TranscodeFailed",
                            $"ffmpeg exited with code {transcodeRun.ExitCode}: {transcodeRun.Stderr}",
                            inspection,
                            strategy,
                            sw.ElapsedMilliseconds);
                    }
                }

                var outputFile = new FileInfo(tempPath);
                // Layer 1 — File verification
                if (!outputFile.Exists || outputFile.Length <= 0)
                {   // output tồn tại + không rỗng
                    return Failure("OutputVerificationFailed", "Canonical output is missing or empty.", inspection, strategy, sw.ElapsedMilliseconds);
                }

                if (outputFile.Length > _options.MaxTempWorkspaceBytes)
                {   // output không vượt quá MaxTempWorkspaceBytes
                    return Failure(
                        "WorkspaceLimitExceeded",
                        $"Canonical output size {outputFile.Length} bytes exceeds MaxTempWorkspaceBytes ({_options.MaxTempWorkspaceBytes} bytes).",
                        inspection,
                        strategy,
                        sw.ElapsedMilliseconds);
                }

                // Lớp 2 — Metadata verification (như inspection)
                AudioInspectionResult outputInspection;
                try
                {
                    outputInspection = await _outputInspector.InspectAsync(tempPath, deadlineToken);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return Failure("ProcessingTimeout", $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded during output probe.", inspection, strategy, sw.ElapsedMilliseconds);
                }

                if (TryDeadlineFailure(ct, deadlineToken, sw, inspection, strategy, out deadlineResult))
                {
                    return deadlineResult!;
                }

                if (!outputInspection.IsValid ||
                    outputInspection.InputFamily != AudioInputFamily.WebmOpus ||
                    !string.Equals(outputInspection.Codec, "opus", StringComparison.OrdinalIgnoreCase) ||
                    outputInspection.Channels != _options.CanonicalChannels ||
                    outputInspection.SampleRate != _options.CanonicalSampleRate ||
                    !outputInspection.HasReliableDurationMetadata ||
                    !double.IsFinite(outputInspection.DurationSeconds) ||
                    outputInspection.DurationSeconds <= 0)
                {
                    return Failure(
                        "OutputVerificationFailed",
                        $"Canonical output does not match profile: format={outputInspection.ContainerFormat}, codec={outputInspection.Codec}, channels={outputInspection.Channels}, rate={outputInspection.SampleRate}, duration={outputInspection.DurationSeconds}, detail={outputInspection.Detail}",
                        inspection,
                        strategy,
                        sw.ElapsedMilliseconds);
                }

                // Xác minh duration canonical không lệch quá tolerance hiện hành so với source đã inspect.
                var durationTolerance = Math.Max(0.5, inspection.DurationSeconds * 0.02);
                if (Math.Abs(outputInspection.DurationSeconds - inspection.DurationSeconds) > durationTolerance)
                {
                    return Failure(
                        "DurationMismatch",
                        $"Output duration {outputInspection.DurationSeconds:F3}s differs from source {inspection.DurationSeconds:F3}s beyond tolerance {durationTolerance:F3}s.",
                        inspection,
                        strategy,
                        sw.ElapsedMilliseconds);
                }

                //Lớp 3 — Strict decode verification
                AudioProcessTextResult decodeRun;
                try
                {
                    // Probe metadata không chứng minh toàn bộ payload decode được; bước này yêu cầu FFmpeg
                    // decode strict toàn bộ canonical stream trước publication.
                    decodeRun = await AudioSubprocess.RunTextAsync(
                        _options.FfmpegExecutablePath,
                        BuildDecodeVerifyArguments(tempPath, 0),
                        null,
                        _options.MaxSubprocessLogBytes,
                        deadlineToken);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return Failure("ProcessingTimeout", $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded during decode verification.", inspection, strategy, sw.ElapsedMilliseconds);
                }

                if (decodeRun.TimedOut || (deadlineToken.IsCancellationRequested && !ct.IsCancellationRequested))
                {
                    return Failure("ProcessingTimeout", $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded during decode verification.", inspection, strategy, sw.ElapsedMilliseconds);
                }

                if (decodeRun.StartFailed || decodeRun.ExitCode != 0)
                {
                    var code = strategy == AudioProcessingStrategy.Preserve
                        ? "InvalidOrCorrupt"
                        : "DecodeVerificationFailed";
                    return Failure(
                        code,
                        $"Strict decode verification failed: {decodeRun.Stderr}",
                        inspection,
                        strategy,
                        sw.ElapsedMilliseconds);
                }

                AudioWaveform? waveform;
                try
                {
                    // Waveform là metadata phụ. Hết deadline hoặc lỗi waveform trả null; caller cancellation
                    // vẫn ném cancellation. Vì vậy deadline hết riêng trong bước optional này không làm
                    // canonical output đã verify thất bại.
                    waveform = await GenerateWaveformAsync(tempPath, ct, deadlineToken);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }

                ct.ThrowIfCancellationRequested();

                try
                {
                    // Chỉ file partial đã qua mandatory output probe/decode mới được chuyển thành local output.
                    // S3/database publication tiếp tục thuộc upload pipeline.
                    File.Move(tempPath, finalPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    return Failure("OutputPublishFailed", $"Failed to publish canonical output: {ex.Message}", inspection, strategy, sw.ElapsedMilliseconds);
                }

                tempPath = null;
                return new AudioProcessingResult(
                    IsSuccess: true,
                    FailureCode: null,
                    FailureReason: null,
                    ProfileId: _options.ProfileId,
                    ProfileVersion: _options.ProfileVersion,
                    Inspection: inspection,
                    Strategy: strategy,
                    OutputPath: finalPath,
                    OutputFormat: "webm",
                    OutputCodec: outputInspection.Codec,
                    OutputChannels: outputInspection.Channels,
                    OutputSampleRate: outputInspection.SampleRate,
                    OutputDurationSeconds: outputInspection.DurationSeconds,
                    OutputBytes: outputFile.Length,
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Waveform: waveform);
            }
            finally
            {
                if (tempPath is not null)
                {
                    TryDeleteFile(tempPath);
                }
            }
        }
        finally
        {
            if (acquired)
            {
                _concurrencyGate.Release();
            }
        }
    }

    internal static bool ShouldPreserve(AudioInspectionResult inspection, AudioProcessingOptions options)
    {
        // Tránh re-encode input đã đạt canonical technical profile: preserve copy giữ bytes nguyên vẹn
        // thay vì đưa Opus qua thêm một vòng encode lossy. Đây là eligibility policy, không phải quality guarantee.
        // Điều kiện còn yêu cầu một audio stream, duration metadata đáng tin và bitrate estimate trong ceiling.
        // Ceiling là configurable trial assumption. Mọi output vẫn qua profile probe và strict decode verification.
        return inspection.IsValid && // Input đã vượt qua inspection

       // Container & Codec: phải là WebM/Opus
       inspection.InputFamily == AudioInputFamily.WebmOpus &&
       string.Equals(inspection.Codec, "opus", StringComparison.OrdinalIgnoreCase) &&

       // Audio properties: khớp canonical profile (mono, 48 kHz)
       inspection.Channels == options.CanonicalChannels &&
       inspection.SampleRate == options.CanonicalSampleRate &&

       // Stream structure: chỉ có một audio stream, không chứa ảnh bìa
       inspection.AudioStreamCount == 1 &&
       !inspection.HasAttachedCoverArt &&

       // Duration: có metadata hợp lệ, hữu hạn và trong giới hạn
       inspection.HasReliableDurationMetadata &&    // Duration đo được bằng decode chưa đủ để thỏa điều kiện này.
       double.IsFinite(inspection.DurationSeconds) &&   // Loại bỏ NaN, dương vô cực và âm vô cực.
       inspection.DurationSeconds > 0 &&
       inspection.DurationSeconds <= options.MaxDurationSeconds &&

       // Bitrate: bật preserve threshold và kiểm tra average bitrate
       options.PreserveMaxAverageBitrateKbps > 0 &&  // Nếu cấu hình threshold bằng 0 hoặc âm thì không cho phép Preserve.
       double.IsFinite(inspection.AverageBitrateKbps) &&
       inspection.AverageBitrateKbps > 0 &&
       inspection.AverageBitrateKbps <= options.PreserveMaxAverageBitrateKbps;
    }

    internal static IReadOnlyList<string> BuildTranscodeArguments(
        string sourceFilePath,
        AudioInspectionResult inspection,
        string outputPath,
        AudioProcessingOptions options)
    {
        // Map đúng audio stream đã inspect, bỏ video/subtitle/data; encode profile canonical và loại metadata/
        // chapters để không mang nội dung phụ sang output. -xerror/err_detect explode yêu cầu FFmpeg fail
        // thay vì âm thầm tiếp tục qua lỗi decode. Bitrate/channel/rate lấy từ options (default 48 kbps VBR,
        // mono/48 kHz); transcode không cam kết file nhỏ hơn hay giữ perceptual quality.
        var bitrateKbps = Math.Max(1, options.TargetBitrateKbps);
        var channels = Math.Max(1, options.CanonicalChannels);
        var sampleRate = Math.Max(8000, options.CanonicalSampleRate);
        return
        [
            "-y",                       // Cho phép ghi đè output
            "-hide_banner",             // Ẩn startup banner của FFmpeg
            "-loglevel", "error",       // Chỉ hiển thị log mức error
            "-nostdin",                 // Tắt tương tác qua stdin
            "-xerror",                  // Dừng xử lý khi gặp lỗi
            "-err_detect", "explode",   // Phát hiện lỗi decoding nghiêm ngặt hơn
            "-i", sourceFilePath,       // Input file

            "-map", $"0:{inspection.AudioStreamIndex}", // Chọn audio stream đã được Inspector xác định
            "-vn",                      // Không xuất video stream
            "-sn",                      // Không xuất subtitle stream
            "-dn",                      // Không xuất data stream

            "-c:a", "libopus",          // Sử dụng Opus encoder
            "-application", "audio",    // Opus application mode dành cho audio nói chung

            "-ac", channels.ToString(System.Globalization.CultureInfo.InvariantCulture), // Số kênh đầu ra (default: mono)
            "-ar", sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), // Output sample rate (default: 48 kHz)
            "-b:a", $"{bitrateKbps.ToString(System.Globalization.CultureInfo.InvariantCulture)}k", // Target bitrate (default: 48 kbps)
            "-vbr", "on",               // Sử dụng Variable Bitrate

            "-map_metadata", "-1",      // Không tự động copy metadata từ input
            "-map_chapters", "-1",      // Không copy chapters
            "-f", "webm",               // Output container: WebM
            outputPath
        ];
    }

    internal static IReadOnlyList<string> BuildDecodeVerifyArguments(string path, int audioStreamIndex) =>
    [
        "-hide_banner",
        "-loglevel", "error",
        "-nostdin",
        "-xerror",
        "-err_detect", "explode",
        "-i", path,
        "-map", $"0:{audioStreamIndex}",
        "-vn",
        "-sn",
        "-dn",
        "-f", "null",
        "-"
    ];

    internal static IReadOnlyList<string> BuildWaveformArguments(
        string outputPath,
        int sampleRate,
        int maxDurationSeconds)
    {
        // Decode canonical output về PCM mono ở sample rate giới hạn để tính waveform; bound duration giữ thao tác hữu hạn. Đây là metadata in-memory, không tạo thêm artifact audio.
        var boundedSeconds = Math.Max(1, maxDurationSeconds) + 1;
        return
        [
            "-hide_banner",
            "-loglevel", "error",
            "-nostdin",
            "-xerror",
            "-err_detect", "explode",
            "-i", outputPath,
            "-map", "0:0",
            "-vn",
            "-sn",
            "-dn",
            "-ac", "1", // PCM mono
            "-ar", Math.Max(8000, sampleRate).ToString(System.Globalization.CultureInfo.InvariantCulture),  // Output sample rate (default: 8.000 samples mỗi giây)
            "-t", boundedSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-f", "s16le",  // Signed 16-bit PCM, little-endian
            "pipe:1"    // Truyền dữ liệu binary qua stdout
        ];
    }

    ///<summary>
    /// Divide PCM samples into evenly distributed buckets.
    ///Find the maximum absolute amplitude in each bucket.
    ///Normalize signed 16-bit PCM amplitude to [0, 1].
    ///The resulting peaks are used for waveform visualization, not audio playback or loudness measurement.
    ///</summary>
    internal static float[] ComputeWaveformPeaks(ReadOnlySpan<short> samples, int peakCount)
    {
        // Chia PCM đều thành các bucket, lấy absolute peak mỗi bucket và scale về [0,1];
        // đây là peak envelope, không phải RMS/loudness hoặc quality score.
        var peaks = new float[Math.Max(0, peakCount)];
        if (peaks.Length == 0 || samples.Length == 0)
        {
            return peaks;
        }

        var sampleCount = samples.Length;
        for (var i = 0; i < peaks.Length; i++)
        {
            var start = (int)((long)i * sampleCount / peaks.Length);
            var end = (int)((long)(i + 1) * sampleCount / peaks.Length);
            if (end <= start)
            {
                continue;
            }

            var max = 0;
            for (var j = start; j < end; j++)
            {
                var amplitude = Math.Abs((int)samples[j]);
                if (amplitude > max)
                {
                    max = amplitude;
                }
            }

            peaks[i] = Math.Min(1f, max / 32768f);
        }

        return peaks;
    }

    internal async Task<AudioWaveform?> GenerateWaveformAsync(
        string outputPath,
        CancellationToken callerCt,
        CancellationToken deadlineToken)
    {
        // Bounded PCM decode → peak aggregation → normalized peak values. Giới hạn PCM là memory guard
        // cho waveform; khi vượt thì kill subprocess và bỏ waveform, không làm hỏng canonical audio.
        callerCt.ThrowIfCancellationRequested();

        try
        {
            var maxBytes = _options.MaxWaveformPcmBytes;
            if (maxBytes <= 0)
            {
                return null;
            }

            var sampleRate = Math.Max(8000, _options.WaveformSampleRate);
            var args = BuildWaveformArguments(outputPath, sampleRate, _options.MaxDurationSeconds);
            var startInfo = new ProcessStartInfo
            {
                FileName = _options.FfmpegExecutablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                {
                    return null;
                }
            }
            catch
            {
                return null;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken);
            var token = linkedCts.Token;
            // Helper giữ tối đa số character cấu hình trong mỗi log stream (không phải giới hạn byte chính xác).
            var stderrTask = AudioSubprocess.ReadBoundedAsync(process.StandardError, _options.MaxSubprocessLogBytes, token);
            var exceeded = 0;
            var pcm = new MemoryStream();

            var stdoutTask = Task.Run(async () =>
            {
                var buffer = new byte[8192];
                while (!token.IsCancellationRequested)
                {
                    int read;
                    try
                    {
                        read = await process.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        break;
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    if (pcm.Length + read > maxBytes)
                    {
                        Interlocked.Exchange(ref exceeded, 1);
                        linkedCts.Cancel();
                        AudioSubprocess.KillProcessTree(process);
                        break;
                    }

                    pcm.Write(buffer, 0, read);
                }
            });

            try
            {
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                AudioSubprocess.KillProcessTree(process);
                await AudioSubprocess.SafeAwaitAsync(stdoutTask);
                await AudioSubprocess.SafeAwaitAsync(stderrTask);
                throw new OperationCanceledException(callerCt);
            }
            catch (OperationCanceledException)
            {
                // Deadline cancellation chỉ làm mất optional waveform; caller cancellation ở catch riêng phía trên.
                AudioSubprocess.KillProcessTree(process);
                await AudioSubprocess.SafeAwaitAsync(stdoutTask);
                await AudioSubprocess.SafeAwaitAsync(stderrTask);
                return null;
            }

            await AudioSubprocess.SafeAwaitAsync(stdoutTask);
            await AudioSubprocess.SafeAwaitAsync(stderrTask);

            if (Volatile.Read(ref exceeded) != 0 || callerCt.IsCancellationRequested)
            {
                if (callerCt.IsCancellationRequested)
                {
                    callerCt.ThrowIfCancellationRequested();
                }

                return null;
            }

            if (process.ExitCode != 0)
            {
                return null;
            }

            var bytes = pcm.ToArray();
            var sampleCount = bytes.Length / 2;
            if (sampleCount == 0)
            {
                return null;
            }

            var samples = new short[sampleCount];
            for (var i = 0; i < sampleCount; i++)
            {   // API .NET chuyển hai bytes thành một signed 16-bit integer
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2, 2));
            }

            var peakCount = Math.Max(1, _options.WaveformPeakCount);
            var peaks = ComputeWaveformPeaks(samples, peakCount);
            var duration = sampleCount / (double)sampleRate;
            return new AudioWaveform(duration, peaks);
        }
        catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
        {
            throw new OperationCanceledException(callerCt);
        }
        catch
        {
            // Waveform là optional; lỗi ngoài caller cancellation không làm canonical output thất bại.
            return null;
        }
    }

    private bool TryDeadlineFailure(
        CancellationToken callerCt,
        CancellationToken deadlineToken,
        Stopwatch sw,
        AudioInspectionResult? inspection,
        AudioProcessingStrategy? strategy,
        out AudioProcessingResult? result)
    {
        // Chỉ classify deadline khi caller chưa hủy; các điểm gọi trước publication làm mandatory stage fail.
        result = null;
        callerCt.ThrowIfCancellationRequested();

        if (!deadlineToken.IsCancellationRequested)
        {
            return false;
        }

        result = Failure(
            "ProcessingTimeout",
            $"Processing deadline of {_options.ProcessingDeadlineSeconds}s exceeded.",
            inspection,
            strategy,
            sw.ElapsedMilliseconds);
        return true;
    }

    private AudioProcessingResult Failure(
        string failureCode,
        string failureReason,
        AudioInspectionResult? inspection,
        AudioProcessingStrategy? strategy,
        long elapsedMs) =>
        AudioProcessingResult.Failure(
            _options.ProfileId,
            _options.ProfileVersion,
            failureCode,
            failureReason,
            inspection,
            strategy,
            elapsedMs);

    // Output inspector không dùng giới hạn admission của source: source size/duration được validate trước
    // processing. Output vẫn phải qua kiểm tra profile tại đây, strict decode và workspace guard trước File.Move;
    // UploadPipeline mới là boundary publication lên storage/database.
    private static AudioProcessingOptions CreateVerificationOptions(AudioProcessingOptions source) => new()
    {
        ProfileId = source.ProfileId,
        ProfileVersion = source.ProfileVersion,
        FfmpegExecutablePath = source.FfmpegExecutablePath,
        FfprobeExecutablePath = source.FfprobeExecutablePath,
        MaxInputSizeBytes = long.MaxValue,
        MaxVideoExtractionInputSizeBytes = long.MaxValue,
        MaxDurationSeconds = int.MaxValue,
        ProcessingDeadlineSeconds = source.ProcessingDeadlineSeconds,
        MaxConcurrentJobs = source.MaxConcurrentJobs,
        MaxTempWorkspaceBytes = source.MaxTempWorkspaceBytes,
        MaxSubprocessLogBytes = source.MaxSubprocessLogBytes,
        FfprobeTimeoutSeconds = source.FfprobeTimeoutSeconds,
        DurationMeasureTimeoutSeconds = source.DurationMeasureTimeoutSeconds,
        WorkspacePollIntervalMs = source.WorkspacePollIntervalMs
    };

    private static async Task CopyPreserveAsync(string sourcePath, string tempPath, CancellationToken token)
    {   //Mở source và destination
        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            FileOptions.Asynchronous);
        await source.CopyToAsync(destination, token);   // Copy dữ liệu giữa hai stream
        await destination.FlushAsync(token);    // Đẩy dữ liệu đang được buffer xuống underlying stream
    }   // Đóng gói quy trình copy, có cancellation

    private static async Task<bool> FilesAreByteIdenticalAsync(string firstPath, string secondPath, CancellationToken token)
    {
        var first = await ComputeSha256Async(firstPath, token);
        var second = await ComputeSha256Async(secondPath, token);
        return CryptographicOperations.FixedTimeEquals(first, second);
    }

    //Method này chỉ đóng gói cách tính hash từ file stream.
    private static async Task<byte[]> ComputeSha256Async(string path, CancellationToken token)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        return await sha.ComputeHashAsync(stream, token);
    }

    private async Task<TranscodeRunOutcome> RunTranscodeWithGuardsAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string tempOutputPath,
        CancellationToken deadlineToken,
        CancellationToken callerCt)
    {
        // FFmpeg stdout/stderr được drain liên tục để tránh pipe block; monitor chỉ poll temporary output file.
        // Đây không phải tổng workspace/disk quota. KillProcessTree dừng process tree khi deadline/cap hỏng.
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new TranscodeRunOutcome(-1, $"Failed to start '{executable}'.", false, false, true);
            }
        }
        catch (Exception ex)
        {
            return new TranscodeRunOutcome(-1, $"Failed to start '{executable}': {ex.Message}", false, false, true);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(deadlineToken);
        var token = linkedCts.Token;
        // MaxSubprocessLogBytes truyền vào helper nhưng helper thực tế giữ tối đa số character, không byte-exact.
        var stdoutTask = AudioSubprocess.ReadBoundedAsync(process.StandardOutput, _options.MaxSubprocessLogBytes, token);
        var stderrTask = AudioSubprocess.ReadBoundedAsync(process.StandardError, _options.MaxSubprocessLogBytes, token);
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var workspaceExceeded = 0;

        var monitorTask = Task.Run(async () =>
        {
            var interval = Math.Clamp(_options.WorkspacePollIntervalMs, 25, 1000);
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

                try
                {
                    if (File.Exists(tempOutputPath) &&
                        new FileInfo(tempOutputPath).Length > _options.MaxTempWorkspaceBytes)
                    {
                        Interlocked.Exchange(ref workspaceExceeded, 1);
                        linkedCts.Cancel();
                        AudioSubprocess.KillProcessTree(process);
                        break;
                    }
                }
                catch
                {
                    // Bỏ qua race tạm thời khi FFmpeg đang tạo hoặc hệ điều hành đang khóa file output.
                }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref workspaceExceeded) != 0)
        {
            AudioSubprocess.KillProcessTree(process);
            monitorCts.Cancel();
            await AudioSubprocess.SafeAwaitAsync(monitorTask);
            await AudioSubprocess.SafeAwaitAsync(stdoutTask);
            await AudioSubprocess.SafeAwaitAsync(stderrTask);
            return new TranscodeRunOutcome(-1, "Workspace output limit exceeded.", false, true, false);
        }
        catch (OperationCanceledException)
        {
            AudioSubprocess.KillProcessTree(process);
            monitorCts.Cancel();
            await AudioSubprocess.SafeAwaitAsync(monitorTask);
            await AudioSubprocess.SafeAwaitAsync(stdoutTask);
            await AudioSubprocess.SafeAwaitAsync(stderrTask);
            return callerCt.IsCancellationRequested
                ? throw new OperationCanceledException(callerCt)
                : new TranscodeRunOutcome(-1, "Processing deadline exceeded.", true, false, false);
        }

        monitorCts.Cancel();
        await AudioSubprocess.SafeAwaitAsync(monitorTask);
        await AudioSubprocess.SafeAwaitAsync(stdoutTask);
        var stderr = await SafeAwaitTextAsync(stderrTask);

        if (Volatile.Read(ref workspaceExceeded) != 0)
        {
            return new TranscodeRunOutcome(-1, "Workspace output limit exceeded.", false, true, false);
        }

        return new TranscodeRunOutcome(process.ExitCode, stderr.Trim(), false, false, false);
    }

    private static async Task<string> SafeAwaitTextAsync(Task<string> task)
    {
        try
        {
            return await task;
        }
        catch
        {
            return string.Empty;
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
            // Dọn file partial do processor sở hữu theo best effort; không xóa source/caller-owned file.
        }
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
    }

    private readonly record struct TranscodeRunOutcome(
        int ExitCode,
        string Stderr,
        bool TimedOut,
        bool WorkspaceExceeded,
        bool StartFailed);
}
