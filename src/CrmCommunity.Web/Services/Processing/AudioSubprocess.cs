using System.Diagnostics;
using System.Text;

namespace CrmCommunity.Web.Services.Processing;

internal readonly record struct AudioProcessTextResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    bool StartFailed);

internal static class AudioSubprocess
{
    internal static async Task<AudioProcessTextResult> RunTextAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout,
        int maxOutputBytes,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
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

        var token = timeoutCts?.Token ?? ct;
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, maxOutputBytes, token);
        var stderrTask = ReadBoundedAsync(process.StandardError, maxOutputBytes, token);

        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException) when (timeoutCts is not null && !ct.IsCancellationRequested)
        {
            KillProcessTree(process);
            await SafeAwaitAsync(stdoutTask);
            await SafeAwaitAsync(stderrTask);
            return new AudioProcessTextResult(-1, string.Empty, "Process timed out.", true, false);
        }
        catch (OperationCanceledException)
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
            if (remaining > 0)
            {
                sb.Append(buffer, 0, Math.Min(read, remaining));
            }
        }

        return sb.ToString();
    }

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
