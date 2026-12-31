using System.Diagnostics;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Wave;

namespace ResourceLab.WhisperSmoke;

/// <summary>Kết quả bất biến do ứng dụng gom từ các segment Whisper trả về.</summary>
public sealed record WhisperTranscriptionSegment(TimeSpan Start, TimeSpan End, string Text);

/// <summary>
/// Chứa output và hai khoảng thời gian tách biệt: khởi tạo model/processor và xử lý audio.
/// </summary>
public sealed record WhisperTranscriptionResult(
    string TranscriptText,
    IReadOnlyList<WhisperTranscriptionSegment> Segments,
    TimeSpan AudioDuration,
    TimeSpan ModelInitializationTime,
    TimeSpan InferenceTime,
    string RuntimeInfo);

/// <summary>
/// Sở hữu factory, processor và WAV stream trong một lượt inference tuần tự.
/// </summary>
public sealed class WhisperTranscriber
{
    public async Task<WhisperTranscriptionResult> TranscribeAsync(
        string modelPath,
        string preparedWavPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(preparedWavPath);
        cancellationToken.ThrowIfCancellationRequested();

        var fullModelPath = Path.GetFullPath(modelPath);
        var fullAudioPath = Path.GetFullPath(preparedWavPath);
        if (!File.Exists(fullModelPath))
        {
            throw new FileNotFoundException("Whisper model file was not found.", fullModelPath);
        }

        if (new FileInfo(fullModelPath).Length == 0)
        {
            throw new InvalidDataException($"Whisper model file is empty: {fullModelPath}");
        }

        if (!File.Exists(fullAudioPath))
        {
            throw new FileNotFoundException("Prepared WAV file was not found.", fullAudioPath);
        }

        // Stream thuộc lượt gọi này; khai báo trước factory/processor để chúng được dispose trước stream.
        await using var audioStream = File.OpenRead(fullAudioPath);
        var waveParser = new WaveParser(audioStream);
        await waveParser.InitializeAsync(cancellationToken);
        var duration = waveParser.SamplesCount / (double)waveParser.SampleRate;
        if (waveParser.SampleRate != 16000 ||
            waveParser.Channels != 1 ||
            waveParser.BitsPerSample != 16 ||
            !double.IsFinite(duration) ||
            duration <= 0)
        {
            throw new InvalidDataException(
                $"Prepared WAV must be PCM 16-bit, 16 kHz, mono and non-empty; " +
                $"received {waveParser.SampleRate} Hz, {waveParser.Channels} channel(s), " +
                $"{waveParser.BitsPerSample} bit, {duration:F3} s.");
        }

        // ProcessAsync(Stream) tạo WaveParser riêng; stream phải quay lại đầu sau lần kiểm tra header.
        audioStream.Position = 0;

        cancellationToken.ThrowIfCancellationRequested();
        // Preference chỉ chọn CPU; Whisper.net vẫn giữ nguyên kiểm tra tương thích native.
        RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];

        var initializationTimer = Stopwatch.StartNew();
        // Model weights được nạp vào factory; factory tạo processor/context dùng cho đúng một lượt.
        // FromPath là API đồng bộ và không nhận token, nên hủy trong lúc load chỉ được quan sát sau khi nó trả về.
        using var factory = WhisperFactory.FromPath(fullModelPath);
        await using var processor = factory.CreateBuilder()
            .WithLanguage("vi")
            .Build();
        initializationTimer.Stop();
        cancellationToken.ThrowIfCancellationRequested();

        var runtimeInfo = WhisperFactory.GetRuntimeInfo() ?? "runtime info unavailable";
        var segments = new List<WhisperTranscriptionSegment>();
        var transcript = new StringBuilder();
        // Đo toàn bộ ProcessAsync(Stream): đọc WAV/đổi sample sang float và native decode,
        // nhưng không tính validation WAV hoặc thời gian tạo model/processor ở phía trên.
        var inferenceTimer = Stopwatch.StartNew();

        // Token của Whisper.net hủy parser/iterator và được kiểm tra bởi abort callback native.
        // Đây là hủy hợp tác, không phải kill process; DisposeAsync phía trên chờ processor kết thúc/nhả state.
        await foreach (var segment in processor.ProcessAsync(audioStream, cancellationToken))
        {
            // Whisper cung cấp text và timestamps; gom thành kết quả là logic thuộc ứng dụng.
            var resultSegment = new WhisperTranscriptionSegment(segment.Start, segment.End, segment.Text);
            segments.Add(resultSegment);
            transcript.Append(segment.Text);
        }

        inferenceTimer.Stop();
        return new WhisperTranscriptionResult(
            transcript.ToString(),
            segments.AsReadOnly(),
            TimeSpan.FromSeconds(duration),
            initializationTimer.Elapsed,
            inferenceTimer.Elapsed,
            runtimeInfo);
    }
}
