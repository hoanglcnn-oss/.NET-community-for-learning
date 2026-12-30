using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Wave;

// [C#] Top-level statements keep this smoke tool to one entry point and no application framework.
if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: ResourceLab.WhisperSmoke <ggml-base.bin> <input-16khz-pcm.wav>");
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
var audioPath = Path.GetFullPath(args[1]);
if (!File.Exists(modelPath))
{
    Console.Error.WriteLine($"Model file not found: {modelPath}");
    Console.Error.WriteLine("Acquire the Base multilingual model separately; see tools/ResourceLab.WhisperSmoke/README.md.");
    return 2;
}

if (!File.Exists(audioPath))
{
    Console.Error.WriteLine($"PCM WAV file not found: {audioPath}");
    return 2;
}

try
{
    // [.NET API] File.OpenRead owns the file handle; using disposes it even if model loading or inference fails.
    using var audioStream = File.OpenRead(audioPath);

    // [Whisper.net API] WaveParser validates the WAV header and exposes its sample metadata.
    // In v1.9.6 it accepts PCM WAV at 16 kHz; InitializeAsync reads the header, not the whole audio.
    var waveParser = new WaveParser(audioStream);
    await waveParser.InitializeAsync();
    var inputDuration = waveParser.SamplesCount / (double)waveParser.SampleRate;
    if (!double.IsFinite(inputDuration) || inputDuration <= 0)
    {
        Console.Error.WriteLine($"PCM WAV has no usable samples: {audioPath}");
        return 2;
    }

    // [BCL property] FileStream is seekable. Rewind because ProcessAsync creates its own WaveParser.
    audioStream.Position = 0;

    Console.WriteLine($"Model: {modelPath} ({new FileInfo(modelPath).Length.ToString("N0", CultureInfo.InvariantCulture)} bytes; expected ggml-base.bin, Base multilingual)");
    Console.WriteLine($"Input: {audioPath}");
    Console.WriteLine($"Input PCM: {waveParser.SampleRate} Hz, {waveParser.Channels} channel(s), {waveParser.BitsPerSample} bit");
    Console.WriteLine($"Input duration: {inputDuration:F3} s");
    Console.WriteLine("Language: Vietnamese (vi)");

    // [Whisper.net API] Prefer only the CPU runtime. RuntimeOptions keeps compatibility checks enabled;
    // unlike ForcedRuntimeLibrary, RuntimeLibraryOrder does not bypass native CPU compatibility checks.
    RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];

    // [BCL API] Stopwatch measures wall time, including native/model initialization and transcription.
    var totalTimer = Stopwatch.StartNew();

    // [Whisper.net API] The factory owns the loaded native model/context and can create processors from it.
    // [C# using] Reverse-scope disposal releases processor before factory, including on exceptions.
    using var whisperFactory = WhisperFactory.FromPath(modelPath);
    Console.WriteLine($"Loaded native runtime: {WhisperFactory.GetRuntimeInfo() ?? "runtime info unavailable"}");

    // [Whisper.net API] Builder configures a multilingual Whisper model to transcribe, not translate, Vietnamese.
    using var processor = whisperFactory.CreateBuilder()
        .WithLanguage("vi")
        .Build();

    // [BCL API] A second stopwatch isolates the ProcessAsync enumeration from factory/model setup.
    var transcriptionTimer = Stopwatch.StartNew();
    var segmentCount = 0;

    // [Whisper.net API] ProcessAsync accepts WAV stream input and yields timestamped SegmentData asynchronously.
    // [C# await foreach] Each result is consumed as it arrives; no transcript file or in-memory transcript list is made.
    await foreach (var segment in processor.ProcessAsync(audioStream))
    {
        Console.WriteLine(
            $"[{segment.Start.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)} - " +
            $"{segment.End.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)}] {segment.Text}");
        segmentCount++;
    }

    transcriptionTimer.Stop();
    totalTimer.Stop();
    Console.WriteLine($"Segments: {segmentCount}");
    Console.WriteLine($"Transcription elapsed (segment enumeration): {transcriptionTimer.Elapsed}");
    Console.WriteLine($"Total elapsed (model/runtime setup + transcription): {totalTimer.Elapsed}");
    return 0;
}
catch (Exception ex)
{
    // [Application logic] Surface native/model/WAV errors with context; do not mask them as successful inference.
    Console.Error.WriteLine($"Whisper smoke test failed: {ex.GetType().Name}: {ex.Message}");
    return 1;
}
