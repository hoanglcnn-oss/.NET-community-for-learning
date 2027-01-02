using System.Diagnostics;
using System.Text;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Audio;

//cấu trúc dữ liệu trả về
//Ví dụ, FFprobe thường trả JSON qua stdout, 
//còn FFmpeg thường ghi thông tin xử lý qua stderr
internal readonly record struct AudioProcessTextResult(
    int ExitCode, // Mã kết thúc, 0 -> thành công, != 0 -> thất bại
    string Stdout,
    string Stderr,
    bool TimedOut,
    bool StartFailed);

/// <summary>
/// Shared helper for running external executables.
/// Handles process startup, output capture, timeout,
/// cancellation and best-effort process termination.
/// </summary>
internal static class AudioSubprocess
{

    // Runs an external executable and captures stdout/stderr.
    // Both streams are drained while the process is running
    // to avoid blocking on full output pipes.
    // Terminates the process on timeout or caller cancellation.
    internal static async Task<AudioProcessTextResult> RunTextAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout,
        int maxOutputBytes,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {   //cấu hình cách khởi chạy chương trình
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {   //C# truyền từng argument vào ArgumentList
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {   //Bắt đầu chạy process
            if (!process.Start())
            {
                return new AudioProcessTextResult(-1, string.Empty, $"Failed to start '{executable}'.", false, true);
            }
        }
        catch (Exception ex)
        {
            return new AudioProcessTextResult(-1, string.Empty, $"Failed to start '{executable}': {ex.Message}", false, true);
        }

        using var timeoutCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (timeoutCts is not null)
        {
            if (timeout!.Value <= TimeSpan.Zero)
            {
                timeoutCts.Cancel();
            }
            else
            {
                timeoutCts.CancelAfter(timeout.Value);
            }
        }

        //đọc output trước khi chờ process kết thúc, tránh 2 bên đùn buffer gây block
        var token = timeoutCts?.Token ?? ct;
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, maxOutputBytes, token);
        var stderrTask = ReadBoundedAsync(process.StandardError, maxOutputBytes, token);
        try
        {   //Hủy WaitForExitAsync không đồng nghĩa với hủy FFmpeg.
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException) when (timeoutCts is not null && !ct.IsCancellationRequested)
        {   //Khi quá timeout, agent gọi KillProcessTree rồi trả về kết quả timeout.
            KillProcessTree(process);
            await SafeAwaitAsync(stdoutTask);
            await SafeAwaitAsync(stderrTask);
            return new AudioProcessTextResult(-1, string.Empty, "Process timed out.", true, false);
        }
        catch (OperationCanceledException)  //Nếu caller chủ động cancel, agent cũng cố gắng dừng process nhưng ném lại cancellation để caller biết.
        {
            KillProcessTree(process);
            await SafeAwaitAsync(stdoutTask);
            await SafeAwaitAsync(stderrTask);
            throw;
        }

        var stdout = await SafeAwaitTextAsync(stdoutTask);
        var stderr = await SafeAwaitTextAsync(stderrTask);
        return new AudioProcessTextResult(process.ExitCode, stdout, stderr, false, false);
    }

    // Cancelling the await does not stop the external process.
    // Attempt to terminate the process and its descendants,
    // then wait briefly for termination.    
    internal static void KillProcessTree(Process process)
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
            // Best-effort process-tree termination.
        }
    }

    // Limit retained process output to control memory usage.
    // Continue draining the stream after reaching the limit
    // so the external process does not block on a full pipe.
    internal static async Task<string> ReadBoundedAsync(StreamReader reader, int maxBytes, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[2048];
        var maxChars = Math.Max(0, maxBytes);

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

            var remaining = maxChars - sb.Length;
            if (remaining > 0)  //đạt giới hạn lưu trữ không có nghĩa là ngừng đọc stream.
            {
                sb.Append(buffer, 0, Math.Min(read, remaining));
            }
        }

        return sb.ToString();
    }

    // Không truyền exception ra ngoài
    internal static async Task SafeAwaitAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // Ignore cancellation/cleanup exceptions.
        }
    }

    // trả chuỗi rỗng nếu xảy ra exception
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
}
