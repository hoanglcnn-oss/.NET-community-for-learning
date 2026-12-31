using System.Diagnostics;
using System.Text;

namespace ResourceLab.WhisperSmoke;

/// <summary>Chuẩn hóa một file audio thành WAV PCM để Whisper.net đọc trực tiếp.</summary>
public sealed class AudioInputPreparer
{
    private const int MaxDiagnosticCharacters = 16 * 1024;
    private readonly string _ffmpegExecutablePath;
    private readonly TimeSpan _timeout;
    private readonly string _workspaceRoot;

    public AudioInputPreparer(
        string ffmpegExecutablePath,
        TimeSpan timeout,
        string? workspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegExecutablePath);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be greater than zero.");
        }

        _ffmpegExecutablePath = ffmpegExecutablePath;
        _timeout = timeout;
        _workspaceRoot = Path.GetFullPath(workspaceRoot ??
            Path.Combine(Path.GetTempPath(), "ResourceLab.WhisperSmoke"));
    }

    public async Task<PreparedAudioWorkspace> PrepareAsync(
        string sourceAudioPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceAudioPath);
        cancellationToken.ThrowIfCancellationRequested();

        var fullSourcePath = Path.GetFullPath(sourceAudioPath);
        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException("Audio input file was not found.", fullSourcePath);
        }

        Directory.CreateDirectory(_workspaceRoot);
        var workspacePath = Path.Combine(_workspaceRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspacePath);
        var wavPath = Path.Combine(workspacePath, "prepared-audio.wav");

        try
        {
            // FFmpeg chọn audio stream đầu tiên; -ac 1 để libswresample downmix mặc định,
            // không ép chọn riêng left/right và không thêm filter xử lý chất lượng âm thanh.
            // PCM s16le + 16 kHz mono là WAV profile mà Whisper.net WaveParser chấp nhận.
            var arguments = new[]
            {
                "-y",
                "-hide_banner",
                "-loglevel", "error",
                "-nostdin",
                "-xerror",
                "-err_detect", "explode",
                "-i", fullSourcePath,
                "-map", "0:a:0",    // chọn audio stream đầu tiên của input thứ nhất, không phải chọn stream có index 0 bất kể loại stream.
                "-vn",
                "-sn",
                "-dn",
                "-c:a", "pcm_s16le",
                "-ac", "1",
                "-ar", "16000",
                "-map_metadata", "-1",
                "-map_chapters", "-1",
                "-f", "wav",
                wavPath
            };

            // ProcessStartInfo + ArgumentList gọi FFmpeg trực tiếp, không qua shell và không ghép command string.
            var startInfo = new ProcessStartInfo
            {
                FileName = _ffmpegExecutablePath,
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

            // using var sở hữu Process và luôn dispose handle OS khi method return hoặc ném lỗi.
            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException($"Could not start FFmpeg '{_ffmpegExecutablePath}'.");
                }
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"Could not start FFmpeg '{_ffmpegExecutablePath}': {ex.Message}", ex);
            }

            // Đọc đồng thời stdout/stderr; nếu pipe đầy, FFmpeg có thể bị block khi ghi log.
            var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxDiagnosticCharacters);
            var stderrTask = ReadBoundedAsync(process.StandardError, MaxDiagnosticCharacters);
            // Token liên kết giữ nguyên caller cancellation; CancelAfter tạo deadline riêng cho FFmpeg.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeout);

            try
            {
                // CancellationToken chỉ ngắt thao tác chờ; vì vậy khi timeout/cancel phải kill process tree.
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                KillProcessTree(process);
                await Task.WhenAll(stdoutTask, stderrTask);
                cancellationToken.ThrowIfCancellationRequested();

                throw new TimeoutException($"FFmpeg audio preparation exceeded {_timeout}.");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException(
                    $"FFmpeg could not prepare the audio (exit {process.ExitCode}): {stderr.Trim()}");
            }

            var output = new FileInfo(wavPath);
            if (!output.Exists || output.Length <= 44)
            {
                throw new InvalidDataException(
                    $"FFmpeg did not create a non-empty WAV output. {stdout.Trim()} {stderr.Trim()}".Trim());
            }

            return new PreparedAudioWorkspace(workspacePath, wavPath);
        }
        catch
        {
            TryDeleteWorkspace(workspacePath);
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxCharacters)
    {
        // Giữ log chẩn đoán có giới hạn nhưng vẫn drain phần dư để subprocess không kẹt pipe.
        var retained = new StringBuilder(Math.Min(maxCharacters, 1024));
        var buffer = new char[2048];
        while (true)
        {
            // ReadAsync nhận Memory<char> để đọc bất đồng bộ mà không cấp phát chuỗi cho từng chunk.
            var count = await reader.ReadAsync(buffer.AsMemory());
            if (count == 0)
            {
                break;
            }

            var remaining = maxCharacters - retained.Length;
            if (remaining > 0)
            {
                retained.Append(buffer, 0, Math.Min(count, remaining));
            }
        }

        return retained.ToString();
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                // Kill(true) dừng cả tiến trình con FFmpeg; WaitForExit có giới hạn để cleanup không treo vô hạn.
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
            // Cố gắng dừng process tree để giải phóng các pipe và file handle trước khi thực hiện cleanup.
            // Không đảm bảo process đã dừng nếu Kill thất bại.
        }
    }

    private static void TryDeleteWorkspace(string workspacePath)
    {
        try
        {
            if (Directory.Exists(workspacePath))
            {
                Directory.Delete(workspacePath, recursive: true);
            }
        }
        catch
        {
            // Chỉ xóa workspace do preparer sở hữu; cleanup best-effort không che exception gốc.
        }
    }
}

/// <summary>
/// Sở hữu WAV tạm và xóa toàn bộ workspace khi caller dispose.
/// </summary>
public sealed class PreparedAudioWorkspace : IDisposable
{
    internal PreparedAudioWorkspace(string workspacePath, string wavPath)
    {
        WorkspacePath = workspacePath;
        WavPath = wavPath;
    }

    public string WorkspacePath { get; }

    public string WavPath { get; }

    public void Dispose()
    {
        // Caller dispose stream trước workspace; sau đó file tạm có thể được xóa an toàn.
        try
        {
            if (Directory.Exists(WorkspacePath))
            {
                Directory.Delete(WorkspacePath, recursive: true);
            }
        }
        catch
        {
            // File stream phải được dispose trước workspace; OS lock có thể khiến cleanup best-effort fail.
        }
    }
}
