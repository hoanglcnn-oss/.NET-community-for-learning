# 06D-X — Video-to-Audio Extraction

Baseline: `36e3e8eb3de4d8b94643808f3d37af0ee771b245`.

## Implementation

- Added an explicit `AudioInputMode.VideoExtraction`; ordinary Audio remains the default and still rejects real video streams.
- Extraction accepts signature-checked MP4/MOV and WebM candidates, then validates the actual container, video streams, selected audio stream and durations with FFprobe after the existing SHA-256 ingest and fail-closed malware scan.
- Selects the default valid audio stream, or first valid audio stream when no default is set. FFmpeg maps that stream index explicitly, disables video/subtitle/data output, and always transcodes to the canonical audio profile. No duration cap is passed to FFmpeg, so the source is rejected rather than silently clipped; canonical output duration is checked before publication.
- Reuses the existing processor semaphore/deadline, waveform behavior, audio resource registry, scoped dedup, metadata and canonical `audios/.../audio.webm` object layout. Source hash/size remain those of the original video. No schema or migration change.
- ResourceLab retains Audio/Microphone mode and adds Video Extraction, local native video preview, mode-specific input validation/limits, preserved Send busy-state/draft protections, extraction status, and aligned File/OwnerScope/ContextId controls. The browser submits the original `File`; it does not read/copy the full video into JS memory.
- Request cap is 101 MiB including multipart allowance; configured input/workspace/processor cap is 100 MiB. Audio-only upload remains 25 MiB. Video and selected audio duration caps are 300 seconds; media processing retains the shared 60-second deadline and existing concurrency limit of 2.
- Existing Video/HLS processor and upload behavior were not changed.

## Verification

- `AudioProcessorTests`, `AudioIntegrationHardeningTests` and audio candidate detection focused run with `RUN_AUDIO_TOOL_TESTS=1` and `RUN_SQL_TESTS=1`: **22 passed, 0 failed**. Includes real FFmpeg-generated MP4 with two audio streams (default stream selected), MOV and WebM extraction, no-audio/corrupt/over-limit rejection, ordinary audio-mode rejection of real video, strict audio-only canonical output and waveform checks.
- Isolated SQL + fake-storage extraction test: **passed**. One MP4 source produced exactly one canonical Opus audio object; same-scope repeat reused the resource without another PUT; cross-scope repeat created a distinct resource/object. Cancellation/cleanup and successful workspace cleanup were checked. No owner DB or real S3 used.
- SQL fixture sizes: original MP4 video **41,969 B**; canonical audio **24,851 B**; extraction output/input ratio **59.21%**. This is video-to-audio extraction ratio for this fixture, **not** the ordinary audio compression ratio.
- Chromium local harness loaded the actual audio JS and `withButtonBusy` implementation. Selecting Video Extraction, previewing a synthetic MP4, and clicking Extract & upload yielded exactly one POST in that run (HTTP 200), with `inputMode=VideoExtraction`, original filename `video-extract.mp4`, and antiforgery header. Success status displayed and Send/input/mode controls returned to idle. Endpoint was mocked; no real storage call.
- Node browser tests: **5/5 passed**, including original-file/no-browser-copy, explicit mode, single request, R2 failure/success/cancel and saved-player cleanup regressions.
- Existing video/HLS compatibility: focused synthetic rotated-video HLS processor test **passed**. Broader video test class check: **8 passed, 15 environment-gated skips**; no 06E benchmark was run.
- `dotnet build src/CrmCommunity.Web/CrmCommunity.Web.csproj --no-restore -c Release -v minimal`: passed, 0 warnings/errors.
- `node --check` passed for the audio module and both browser test/harness files; `node --test tests/browser/resourcelab-audio-r1.test.mjs`: **5 passed**.
- `git diff --check`: passed; Git emitted only existing LF-to-CRLF normalization notices.

## Limits and owner review

- App-side limits line up at 100 MiB input (`Workspace.MaxUploadSizeBytes`, `Workspace.MaxVideoSizeBytes`, extraction option and endpoint); the ordinary audio limit stays at 25 MiB. `ClamAvMalwareScanner` is fail-closed and scans before FFprobe, but the deployed ClamAV daemon's `StreamMaxLength`/`MaxScanSize` and throughput for 100 MiB were not inspectable in this environment. If daemon caps are lower, extraction safely rejects as scanner-unavailable; owner/operations must confirm/configure daemon limits before treating 100 MiB as available in deployment.
- Native video preview depends on browser decoder support; server FFmpeg support may exceed preview support. The UI currently requires browser metadata to establish a local duration before enabling Send.
- The focused browser check used a local harness/mock endpoint, not an authenticated MVC request. SQL tests used isolated generated DBs and fake storage. No real S3 writes/deletes, owner DB migration, STT/subtitles, existing HLS-resource extraction, benchmark, commit or push.
- Repeated successful reuse can create another attachment under existing registry semantics; no attachment/request idempotency claim is made.
