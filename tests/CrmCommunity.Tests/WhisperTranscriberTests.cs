using System.Diagnostics;
using ResourceLab.WhisperSmoke;
using Whisper.net;

namespace CrmCommunity.Tests;

public sealed class WhisperTranscriberTests
{
    [Fact]
    public async Task TranscribeAsync_MissingModelFailsBeforeOpeningAudio()
    {
        var missingModel = Path.Combine(Path.GetTempPath(), $"missing-whisper-{Guid.NewGuid():N}.bin");
        var missingAudio = Path.Combine(Path.GetTempPath(), $"missing-audio-{Guid.NewGuid():N}.wav");

        var error = await Assert.ThrowsAsync<FileNotFoundException>(
            () => new WhisperTranscriber().TranscribeAsync(missingModel, missingAudio));

        Assert.Equal(missingModel, error.FileName);
    }

    [Fact]
    public async Task TranscribeAsync_EmptyModelIsRejectedBeforeOpeningAudio()
    {
        var emptyModel = Path.Combine(Path.GetTempPath(), $"empty-whisper-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(emptyModel, []);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => new WhisperTranscriber().TranscribeAsync(
                    emptyModel,
                    Path.Combine(Path.GetTempPath(), $"missing-audio-{Guid.NewGuid():N}.wav")));
        }
        finally
        {
            File.Delete(emptyModel);
        }
    }

    [EnvFact("RUN_WHISPER_RUNTIME_TESTS")]
    public async Task TranscribeAsync_ReturnsTimedVietnameseSegments()
    {
        var modelPath = GetRuntimeSetting("WHISPER_MODEL_PATH");
        var sourceAudioPath = GetRuntimeSetting("WHISPER_AUDIO_PATH");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"whisper-result-test-{Guid.NewGuid():N}");
        try
        {
            var preparer = new AudioInputPreparer("ffmpeg", TimeSpan.FromMinutes(2), tempRoot);
            using var prepared = await preparer.PrepareAsync(sourceAudioPath);
            var result = await new WhisperTranscriber().TranscribeAsync(modelPath, prepared.WavPath);

            Assert.NotEmpty(result.TranscriptText);
            Assert.NotEmpty(result.Segments);
            Assert.Equal(string.Concat(result.Segments.Select(segment => segment.Text)), result.TranscriptText);
            Assert.True(result.AudioDuration > TimeSpan.Zero);
            Assert.True(result.ModelInitializationTime > TimeSpan.Zero);
            Assert.True(result.InferenceTime > TimeSpan.Zero);
            Assert.NotEmpty(result.RuntimeInfo);
            Assert.All(result.Segments, segment =>
            {
                Assert.False(string.IsNullOrWhiteSpace(segment.Text));
                Assert.True(segment.Start >= TimeSpan.Zero);
                Assert.True(segment.End >= segment.Start);
            });
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [EnvFact("RUN_WHISPER_RUNTIME_TESTS")]
    public async Task TranscribeAsync_CancellationPropagatesAndCallerStillOwnsPreparedWorkspace()
    {
        var modelPath = GetRuntimeSetting("WHISPER_MODEL_PATH");
        var sourceAudioPath = GetRuntimeSetting("WHISPER_AUDIO_PATH");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"whisper-cancel-test-{Guid.NewGuid():N}");
        var preparer = new AudioInputPreparer("ffmpeg", TimeSpan.FromMinutes(2), tempRoot);
        try
        {
            using var prepared = await preparer.PrepareAsync(sourceAudioPath);
            var workspacePath = prepared.WorkspacePath;

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => new WhisperTranscriber().TranscribeAsync(modelPath, prepared.WavPath, cancellation.Token));

            Assert.True(Directory.Exists(workspacePath));
            prepared.Dispose();
            Assert.False(Directory.Exists(workspacePath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [EnvFact("RUN_WHISPER_RUNTIME_TESTS")]
    public async Task TranscribeAsync_CorruptNonEmptyModelFailsAndPreparedWorkspaceRemainsCallerOwned()
    {
        var sourceAudioPath = GetRuntimeSetting("WHISPER_AUDIO_PATH");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"whisper-corrupt-test-{Guid.NewGuid():N}");
        var badModelPath = Path.Combine(tempRoot, "corrupt-model.bin");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // File có bytes nhưng không phải GGML model; kiểm tra lỗi native model loading, không chỉ file rỗng.
            await File.WriteAllBytesAsync(badModelPath, new byte[256]);
            var preparer = new AudioInputPreparer(
                "ffmpeg",
                TimeSpan.FromMinutes(2),
                Path.Combine(tempRoot, "audio-temp"));
            using var prepared = await preparer.PrepareAsync(sourceAudioPath);
            var workspacePath = prepared.WorkspacePath;

            await Assert.ThrowsAsync<WhisperModelLoadException>(
                () => new WhisperTranscriber().TranscribeAsync(badModelPath, prepared.WavPath));

            Assert.True(Directory.Exists(workspacePath));
            prepared.Dispose();
            Assert.False(Directory.Exists(workspacePath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [EnvFact("RUN_WHISPER_RUNTIME_TESTS")]
    public async Task TranscribeAsync_SilenceIsACompletedInferenceNotATechnicalFailure()
    {
        var modelPath = GetRuntimeSetting("WHISPER_MODEL_PATH");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"whisper-silence-test-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(tempRoot, "silence.wav");
        Directory.CreateDirectory(tempRoot);
        try
        {
            await CreateSilenceWavAsync(sourcePath);
            var preparer = new AudioInputPreparer(
                "ffmpeg",
                TimeSpan.FromMinutes(2),
                Path.Combine(tempRoot, "prepared"));
            using var prepared = await preparer.PrepareAsync(sourcePath);

            var result = await new WhisperTranscriber().TranscribeAsync(modelPath, prepared.WavPath);

            Assert.True(result.AudioDuration > TimeSpan.Zero);
            Assert.True(result.InferenceTime > TimeSpan.Zero);
            // Silence may hallucinate text or return no segment; either is inference output, not tool failure.
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static async Task CreateSilenceWavAsync(string outputPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
                 {
                     "-y", "-hide_banner", "-loglevel", "error",
                     "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono",
                     "-t", "5", "-c:a", "pcm_s16le", outputPath
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start FFmpeg silence fixture generator.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var errorText = await stderr;
        _ = await stdout;
        Assert.True(process.ExitCode == 0, errorText);
    }

    private static string GetRuntimeSetting(string name) =>
        Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Set {name} to run the Whisper runtime tests.");
}
