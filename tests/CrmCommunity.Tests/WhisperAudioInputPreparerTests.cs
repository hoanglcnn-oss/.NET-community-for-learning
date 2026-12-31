using System.Diagnostics;
using ResourceLab.WhisperSmoke;
using Whisper.net.Wave;

namespace CrmCommunity.Tests;

public sealed class WhisperAudioInputPreparerTests
{
    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task PrepareAsync_ConvertsWavAndCanonicalWebmToWhisperPcm_AndCleansWorkspace()
    {
        var root = CreateTempDirectory();
        var workspaceRoot = Path.Combine(root, "workspaces");
        try
        {
            var wav = Path.Combine(root, "fixture.wav");
            var webm = Path.Combine(root, "fixture.webm");
            await RunFfmpegAsync(
                "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
                "-c:a", "pcm_s16le", "-ac", "2", "-ar", "44100", wav);
            await RunFfmpegAsync(
                "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
                "-c:a", "libopus", "-ac", "1", "-ar", "48000", "-f", "webm", webm);

            var preparer = new AudioInputPreparer("ffmpeg", TimeSpan.FromSeconds(30), workspaceRoot);
            foreach (var inputPath in new[] { wav, webm })
            {
                string workspacePath;
                using (var prepared = await preparer.PrepareAsync(inputPath))
                {
                    workspacePath = prepared.WorkspacePath;
                    Assert.True(File.Exists(prepared.WavPath));
                    Assert.True(new FileInfo(prepared.WavPath).Length > 44);

                    await using var stream = File.OpenRead(prepared.WavPath);
                    var parser = new WaveParser(stream);
                    await parser.InitializeAsync();
                    Assert.Equal(16000u, parser.SampleRate);
                    Assert.Equal(1u, parser.Channels);
                    Assert.Equal(16u, parser.BitsPerSample);
                    Assert.True(parser.SamplesCount > 0);
                    Assert.InRange((double)parser.SamplesCount / parser.SampleRate, 1.9, 2.1);
                }

                Assert.False(Directory.Exists(workspacePath));
            }

            Assert.Empty(Directory.EnumerateDirectories(workspaceRoot));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task PrepareAsync_InvalidInputFailsAndRemovesTemporaryWorkspace()
    {
        var root = CreateTempDirectory();
        var workspaceRoot = Path.Combine(root, "workspaces");
        try
        {
            var invalidInput = Path.Combine(root, "not-audio.bin");
            await File.WriteAllTextAsync(invalidInput, "not audio");
            var preparer = new AudioInputPreparer("ffmpeg", TimeSpan.FromSeconds(30), workspaceRoot);

            await Assert.ThrowsAsync<InvalidDataException>(() => preparer.PrepareAsync(invalidInput));

            Assert.True(Directory.Exists(workspaceRoot));
            Assert.Empty(Directory.EnumerateDirectories(workspaceRoot));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [EnvFact("RUN_AUDIO_TOOL_TESTS")]
    public async Task PrepareAsync_TimeoutAndCancellationRemoveTemporaryWorkspace()
    {
        var root = CreateTempDirectory();
        var workspaceRoot = Path.Combine(root, "workspaces");
        try
        {
            var wav = Path.Combine(root, "fixture.wav");
            await RunFfmpegAsync(
                "-f", "lavfi", "-i", "sine=frequency=440:duration=30",
                "-c:a", "pcm_s16le", "-ac", "2", "-ar", "44100", wav);

            var timeoutPreparer = new AudioInputPreparer("ffmpeg", TimeSpan.FromMilliseconds(1), workspaceRoot);
            await Assert.ThrowsAsync<TimeoutException>(() => timeoutPreparer.PrepareAsync(wav));
            Assert.Empty(Directory.EnumerateDirectories(workspaceRoot));

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(1));
            var cancellationPreparer = new AudioInputPreparer("ffmpeg", TimeSpan.FromSeconds(30), workspaceRoot);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => cancellationPreparer.PrepareAsync(wav, cancellation.Token));
            Assert.Empty(Directory.EnumerateDirectories(workspaceRoot));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static async Task RunFfmpegAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start FFmpeg fixture generator.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var diagnostic = await stderr;
        _ = await stdout;
        Assert.True(process.ExitCode == 0, diagnostic);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"whisper-preparer-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
