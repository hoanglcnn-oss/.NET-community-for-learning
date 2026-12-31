using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using ResourceLab.WhisperSmoke;

// [C#] Top-level statements keep this smoke tool to one entry point and no application framework.
// [Encoding] Redirected stdout has no interactive terminal to negotiate a code page; explicitly preserve Vietnamese as UTF-8.
Console.OutputEncoding = Encoding.UTF8;
if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: ResourceLab.WhisperSmoke <ggml-base.bin> <input-audio-path>");
    return 2;
}

// [.NET APIs] RuntimeInformation and Environment report the process/runtime view of this machine.
Console.WriteLine($"OS: {RuntimeInformation.OSDescription}");
Console.WriteLine($"Process architecture: {RuntimeInformation.ProcessArchitecture}");
Console.WriteLine($".NET runtime: {RuntimeInformation.FrameworkDescription}");
Console.WriteLine($"CPU identifier: {Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "not reported"}");
Console.WriteLine($"Logical processors visible to process: {Environment.ProcessorCount}");
if (X86Base.IsSupported)
{
    // [BCL intrinsics] CPUID leaf 1, ECX bit 29 advertises F16C; the other IsSupported checks include OS state support.
    var hasF16C = (X86Base.CpuId(1, 0).Ecx & (1 << 29)) != 0;
    Console.WriteLine($"CPU runtime prerequisites: AVX={Avx.IsSupported}, AVX2={Avx2.IsSupported}, FMA={Fma.IsSupported}, F16C={hasF16C}");
}
else
{
    Console.WriteLine("CPU runtime prerequisites: x86 CPUID unavailable for this process architecture.");
}
Console.WriteLine("Whisper.net package: 1.9.6");
Console.WriteLine("Whisper.net.Runtime package: 1.9.6 (CPU runtime)");

// [Application logic] Paths are explicit. This tool never downloads a model or writes a transcript.
var modelPath = Path.GetFullPath(args[0]);
var sourceAudioPath = Path.GetFullPath(args[1]);
if (!File.Exists(modelPath))
{
    Console.Error.WriteLine($"Model file not found: {modelPath}");
    Console.Error.WriteLine("Acquire the Base multilingual model separately; see tools/ResourceLab.WhisperSmoke/README.md.");
    return 2;
}

if (!File.Exists(sourceAudioPath))
{
    Console.Error.WriteLine($"Audio file not found: {sourceAudioPath}");
    return 2;
}

using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
{
    // Chặn kết thúc process ngay lập tức để token được chuyển xuống FFmpeg/Whisper và cleanup chạy.
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += cancelHandler;

try
{
    // [Logic ứng dụng] Mỗi lần chạy sở hữu một workspace riêng; dispose sẽ xóa WAV tạm cả khi inference lỗi.
    // [FFmpeg] Chuyển mọi input được hỗ trợ sang profile PCM mà Whisper.net đọc ổn định.
    var audioPreparer = new AudioInputPreparer("ffmpeg", TimeSpan.FromMinutes(2));
    var preparationTimer = Stopwatch.StartNew();
    using var preparedAudio = await audioPreparer.PrepareAsync(sourceAudioPath, cancellation.Token);
    preparationTimer.Stop();
    var audioPath = preparedAudio.WavPath;

    Console.WriteLine($"Model path: {modelPath}");
    Console.WriteLine($"Source audio: {sourceAudioPath}");
    Console.WriteLine($"Prepared WAV: {audioPath}");
    Console.WriteLine($"Audio preparation elapsed: {preparationTimer.Elapsed}");
    var result = await new WhisperTranscriber().TranscribeAsync(modelPath, audioPath, cancellation.Token);
    Console.WriteLine($"Input PCM: 16000 Hz, 1 channel, 16 bit");
    Console.WriteLine($"Input duration: {result.AudioDuration.TotalSeconds:F3} s");
    Console.WriteLine("Language: Vietnamese (vi)");
    Console.WriteLine($"Loaded native runtime: {result.RuntimeInfo}");
    foreach (var segment in result.Segments)
    {
        Console.WriteLine(
            $"[{segment.Start.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)} - " +
            $"{segment.End.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)}] {segment.Text}");
    }

    Console.WriteLine($"Segments: {result.Segments.Count}");
    Console.WriteLine($"Model initialization elapsed: {result.ModelInitializationTime}");
    Console.WriteLine($"Inference elapsed: {result.InferenceTime}");
    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Whisper smoke test cancelled.");
    return 130;
}
catch (Exception ex)
{
    // [Application logic] Surface native/model/WAV errors with context; do not mask them as successful inference.
    Console.Error.WriteLine($"Whisper smoke test failed: {ex.GetType().Name}: {ex.Message}");
    return 1;
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
}
