# ResourceLab.WhisperSmoke

Standalone .NET 10 CPU smoke tool for the Whisper.net 1.9.6 API. It takes two explicit paths: a local GGML model and a PCM WAV. The first intended model is **Base multilingual** (`ggml-base.bin`), not `ggml-base.en.bin`; the language is fixed to Vietnamese (`vi`).

## Acquire the model separately

Model weights are not NuGet packages and are not included in this repository. Download the Base multilingual model yourself from the upstream `whisper.cpp` model repository and place it outside the repository, for example:

```powershell
$modelDir = Join-Path $env:USERPROFILE "models\whisper"
New-Item -ItemType Directory -Force $modelDir | Out-Null
curl.exe -L --fail --output (Join-Path $modelDir "ggml-base.bin") `
  "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin"
```

The command is intentionally separate from inference. The smoke tool never invokes a downloader. Verify the downloaded file using the model publisher's current checksum/provenance information before using it.

## Audio input

Whisper.net 1.9.6's `ProcessAsync(Stream)` WAV path uses its `WaveParser`: RIFF/WAVE PCM (including WAVE_FORMAT_EXTENSIBLE with PCM subformat), 16 kHz, and supported 8/16/24/32-bit samples. The tool prints the detected WAV metadata and duration. Resample/convert a consented recording beforehand if necessary; for example, with the repository's available FFmpeg:

```powershell
ffmpeg -i "consented-recording.wav" -vn -ac 1 -ar 16000 -c:a pcm_s16le "consented-recording-16k.wav"
```

Keep recordings and model weights local and out of git. Use only recordings whose speaker consent permits transcription. The tool prints transcript segments to the console and does not persist them.

## Build and run

```powershell
dotnet build tools/ResourceLab.WhisperSmoke/ResourceLab.WhisperSmoke.csproj -c Release
dotnet run --project tools/ResourceLab.WhisperSmoke -c Release -- `
  "$env:USERPROFILE\models\whisper\ggml-base.bin" `
  "D:\private-audio\consented-recording-16k.wav"
```

Whisper.net's CPU runtime documentation lists Windows 11/Windows Server 2022 or later and the Microsoft Visual C++ Redistributable for Visual Studio 2022 (x64) as prerequisites. Its regular x86/x64 CPU runtime expects AVX, AVX2, FMA and F16C; machines without the required SIMD support need the matching `Whisper.net.Runtime.NoAvx` package instead. This project does not silently switch engines or runtime versions.
