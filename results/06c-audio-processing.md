# Slice 06C — Standalone Audio Processing | Results & Evidence

- **Date** December 28, 2026
- **Baseline** commit `8ceda5a0` (06B checkpoint)
- **Scope** Standalone local audio inspection, adaptive preserve/transcode to one canonical WebM/Opus artifact, in-memory waveform, and guards. No browser, upload, database, S3, STT, API/controller/UI, migration, or new NuGet dependency.

## Dependencies checked

- `ffmpeg` 9.1-full_build (present)
- `ffprobe` 9.1-full_build (present)
- `libopus` encoder present in `ffmpeg -encoders`
- Nothing installed automatically.

## Implementation

- `src/CrmCommunity.Web/Options/AudioProcessingOptions.cs`: defaults `25 MiB` input, `300s` duration, `60s` shared deadline, bounded subprocess log bytes, `MaxConcurrentJobs = 2`, `64 MiB` temp workspace, 48 kbps VBR WebM/Opus mono/48 kHz profile, configurable trial preserve ceiling `64 kbps` average bitrate, configurable in-memory waveform (`320` peaks, `8 kHz` decode).
- `src/CrmCommunity.Web/Services/Processing/IAudioInspector.cs`, `FfprobeAudioInspector.cs`: ffprobe JSON validation against actual container/codec for WebM/Opus (EBML DocType `webm`), OGG/Opus, MP3, M4A/AAC (and raw ADTS AAC), WAV/PCM; rejects real video, accepts `attached_pic` cover art, rejects corrupt/unsupported/missing/empty/oversized/over-duration inputs; measures bounded decoded duration when WebM duration metadata is missing.
- `src/CrmCommunity.Web/Services/Processing/IAudioProcessor.cs`, `FfmpegAudioProcessor.cs`: preserve only canonical WebM/Opus mono/48 kHz inputs with reliable duration and average bitrate `<= 64 kbps` (byte-identical copy verified by SHA-256); otherwise transcode with `libopus` `-ac 1 -ar 48000 -b:a 48k -vbr on -f webm`. Strict input/output probe, duration tolerance, size/workspace checks, strict decode verification, `ArgumentList` subprocess arguments, process-tree kill, cancellation/deadline/concurrency guards, processor-owned partial cleanup, source collision guard.
- Waveform decoded in memory from the verified canonical output (not the original source), stored only on the result; non-caller waveform failures return `null` without invalidating the output; caller cancellation propagates.
- `tests/CrmCommunity.Tests/AudioProcessorTests.cs`: 5 pure tests and 5 `[EnvFact("RUN_AUDIO_TOOL_TESTS")]` synthetic-fixture FFmpeg tests.

## Verification matrix

| Step | Evidence |
|---|---|
| 06C.1 | Five allowed input families parsed and processed; content sniffing wins over `.wav` misnamed MP3; real video disguised as `.m4a` rejected (`RealVideoStream`); attached cover-art MP3 accepted and cover stripped; corrupt MP3 payload rejected; Firefox-style WebM without duration measured (`~2s`, not `0`) and duration limit enforced (`DurationTooLong`). |
| 06C.2 | Canonical low-bitrate WebM/Opus mono preserved byte-identically with unchanged source; `128 kbps` canonical WebM transcoded due to 64 kbps ceiling; source path collision with `audio.webm` rejected without modification; all outputs verified as WebM/Opus mono 48 kHz with reliable duration, decode check, and single `audio.webm` artifact. |
| 06C.3 | Waveform returned in memory with 320 peaks and duration for all five families; tiny `MaxWaveformPcmBytes` causes waveform fallback (`null`) while valid output still succeeds; canceled token for waveform generation throws `OperationCanceledException`. |
| 06C.4 | Size and duration limits rejected; immediate deadline returns `ProcessingTimeout`; caller cancellation throws and cleans partial temp files; workspace cap returns `WorkspaceLimitExceeded`; sentinels and source files preserved; concurrency gate serializes calls. |

## Commands and results

| Command | Result |
|---|---|
| `dotnet build CrmCommunity.sln --configuration Release --no-restore` | Succeeded, 0 warnings, 0 errors. |
| `$env:RUN_AUDIO_TOOL_TESTS='1'; dotnet test tests/CrmCommunity.Tests/CrmCommunity.Tests.csproj --configuration Release --filter "FullyQualifiedName~AudioProcessorTests" --logger "console;verbosity=normal"` | 10 passed, 0 failed (5 pure + 5 FFmpeg tests). |
| `git diff --check` | Exit 0. |

Only targeted `AudioProcessorTests` were run; no full regression, browser, SQL/S3, or benchmark suites were run.

## Unresolved limitations / notes

- `PreserveMaxAverageBitrateKbps = 64` is a configurable trial assumption and is separate from the enforceable production-safe input/deadline defaults.
- Standalone processor is not registered in application DI or wired into upload/delivery pipelines (out of scope for 06C).
- Duration measurement is bounded by `-t (MaxDurationSeconds + 1)`, subprocess log cap, and timeout; progress output must remain within the configured subprocess log bound.
- Waveform is generated from the verified canonical temp artifact immediately before atomic publication; failure falls back to no waveform.
- No commit or push performed; stopping at 06C checkpoint.
