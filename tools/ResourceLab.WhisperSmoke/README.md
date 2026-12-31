# ResourceLab.WhisperSmoke

Standalone .NET 10 CPU smoke tool for the Whisper.net 1.9.6 API. It takes two explicit paths: a local GGML model and an audio input. The tool uses FFmpeg to prepare a temporary WAV with PCM signed 16-bit samples, 16 kHz and one channel before inference. The first intended model is **Base multilingual** (`ggml-base.bin`), not `ggml-base.en.bin`; the language is fixed to Vietnamese (`vi`).

## Acquire the model separately

Model weights are not NuGet packages and are not included in this repository. Download the Base multilingual model yourself from the upstream `whisper.cpp` model repository and place it outside the repository, for example:

```powershell
$modelDir = Join-Path $env:USERPROFILE "models\whisper"
New-Item -ItemType Directory -Force $modelDir | Out-Null
curl.exe -L --fail --output (Join-Path $modelDir "ggml-base.bin") `
  "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin"
```

The command is intentionally separate from inference. The smoke tool never invokes a downloader. Verify the downloaded file using the model publisher's current checksum/provenance information before using it.

## Audio input preparation

FFmpeg must be available as `ffmpeg` on `PATH`. The tool accepts WAV fixtures and canonical ResourceLab WebM/Opus; other FFmpeg-readable audio inputs can also be attempted. It selects the first audio stream and requests mono output with FFmpeg's default downmix behavior. It does not apply noise reduction, loudness normalization, or a custom channel-selection filter.

The process has a two-minute timeout. FFmpeg stdout/stderr are drained to avoid pipe blockage, and the process tree is terminated on timeout or cancellation. A unique temporary workspace is owned by each run and removed after inference on both success and failure. The prepared WAV profile and duration are checked before Whisper.net processes it.

`WhisperTranscriber` loads the model and creates one Vietnamese processor per call, then disposes the processor, factory, and WAV stream in reverse ownership order. Its result contains the concatenated segment text, each segment's text and start/end timestamps, audio duration, native runtime information, model/processor initialization time, and `ProcessAsync(Stream)` elapsed time. Inference elapsed includes reading/decoding the prepared WAV into samples and native transcription; it excludes audio preparation and model initialization.

Ctrl+C sends cancellation to FFmpeg or Whisper.net. Whisper.net 1.9.6 accepts a cancellation token for `ProcessAsync(Stream, token)` and checks it through its native abort callback, so cancellation is cooperative rather than an external process kill. Synchronous model loading through `WhisperFactory.FromPath` has no cancellation-token overload; cancellation during that call is observed immediately after initialization finishes.

Keep recordings and model weights local and out of git. Use only recordings whose speaker consent permits transcription. The tool prints transcript segments to the console and does not persist them.

## Build and run

```powershell
dotnet build tools/ResourceLab.WhisperSmoke/ResourceLab.WhisperSmoke.csproj -c Release
dotnet run --project tools/ResourceLab.WhisperSmoke -c Release -- `
  "$env:USERPROFILE\models\whisper\ggml-base.bin" `
  "D:\private-audio\consented-recording.webm"
```

## Reproducible Base/Small benchmark

Build Release first, then run `benchmark.ps1` in Windows PowerShell with explicit model, fixture and output paths:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/ResourceLab.WhisperSmoke/benchmark.ps1 `
  -BaseModelPath "$env:USERPROFILE\models\whisper\ggml-base.bin" `
  -SmallModelPath "$env:USERPROFILE\models\whisper\ggml-small.bin" `
  -AudioDirectory "D:\lifetime\mxh cho crm\test-assets\audio" `
  -OutputDirectory "$env:LOCALAPPDATA\Temp\opencode\whisper-benchmark"
```

The script runs `01.wav`–`05.wav`, three times per model/fixture, sequentially, using a fresh smoke process for every run. It writes `runs.csv`, `summary.csv` (average/min/max), and raw console output/transcripts plus stderr under `transcripts\`; keep that output outside git and access-controlled because transcripts may be private. RTF is inference wall time divided by audio duration; process CPU time is a separate OS counter and is not the same as elapsed time. Sampled peak working set polls the smoke process every 25 ms; it can miss short spikes and excludes FFmpeg child memory and system-wide/shared native allocations. Treat it as a potentially low per-process estimate, not a total model footprint; validate it against a suitable profiler before relying on it. A zero-segment completed run is distinct from a technical failure and does not imply recognition correctness.

Whisper.net's CPU runtime documentation lists Windows 11/Windows Server 2022 or later and the Microsoft Visual C++ Redistributable for Visual Studio 2022 (x64) as prerequisites. Its regular x86/x64 CPU runtime expects AVX, AVX2, FMA and F16C; machines without the required SIMD support need the matching `Whisper.net.Runtime.NoAvx` package instead. This project does not silently switch engines or runtime versions.
