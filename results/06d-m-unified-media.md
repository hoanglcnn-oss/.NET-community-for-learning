# 06D-M — Unified Media Tab

Baseline: `4889c5fb2ec40f10b90b79f582fb40f54fd9efe5` (clean working tree).

## Changes

- `Views/ResourceLab/Index.cshtml`: one Media tab; shared File/OwnerScope/ContextId row and microphone controls; conditional output/intent controls; one Saved media grid using the existing type-specific cards, metadata links and players. Other tabs are unchanged.
- `wwwroot/js/resourcelab-audio.js`: composes the existing endpoints without combining backend execution. Local metadata/dimensions assist classification, including audio-only WebM/MP4 regardless of extension or MIME. Missing/failed/inconclusive metadata exposes explicit intent; FFprobe remains authoritative. No selection-time upload, source-video player for extraction, whole-video JS buffer copy or server preview draft.
- Preserved local audio preview/waveform, original-file submission, production `withButtonBusy`, antiforgery header, input/scope/output locks and cancellation/draft ownership. Added cancellation checks after response-body awaits and prevented late preview events from overwriting upload status.
- Video retains job status, bounded polling (180 checks, 2-second intervals), Resume Polling, failure retry and HLS playback/quality selection. `AlreadyPending` completion preserves the draft and requests an **explicit** retry to create this requester's attachment; polling never automatically sends another upload POST.
- Saved filters/refresh pause old players and destroy WaveSurfer/HLS instances before reinitialization. Filter selection survives refresh, including lifecycle mutations. Native audio, local preview and HLS pause competing players.
- No backend implementation changes. `AudioUploadPipelineService` already passes mode-specific `maxInputBytes` to ingest and compares `ingest.SizeBytes > maxInputBytes`; its existing above-25-MiB extraction regression passed. Ordinary Audio stays 25 MiB; Video/extraction stays 100 MiB with existing duration/security/processing limits.

## Browser evidence

Chromium loaded production Media form markup, upload module, `withButtonBusy`, refresh/sync, lifecycle POST and HLS helpers through `tests/browser/r2-browser-server.mjs`. Upload/job/lifecycle responses and saved-card data were synthetic; native DOM/File/FormData/media metadata, MediaRecorder, WaveSurfer and hls.js were real. No production busy guard was replaced or bypassed.

| Flow | POST endpoint | `inputMode` | Observed |
|---|---|---|---|
| Microphone → Audio | `/resourcelab/audios/upload` | `Audio` | Native MediaRecorder; synthetic Web Audio stream at the permission/device boundary; tracks stopped; draft cleared |
| WAV / audio-only WebM / audio-only MP4 → Audio | `/resourcelab/audios/upload` | `Audio` | Native audio preview; no output selector; WebM/MP4 deliberately supplied video MIME labels |
| MP4 video → Video | `/resourcelab/videos/upload` | omitted (existing Video contract) | Video detected even with audio MIME; queued job polled; list refreshed |
| MP4 video → Audio | `/resourcelab/audios/upload` | `VideoExtraction` | Source metadata only; no visible source player; saved audio/waveform initialized |

Each successful flow produced exactly **one POST** despite duplicate Send clicks. Shared `ownerScope=LAB00002`, context (`unified-browser` / `microphone-browser`), original filenames and the fixture antiforgery header reached the intended endpoint. Selection produced zero upload requests.

Failure and explicit cancellation restored controls and preserved the original draft. Real saved Opus playback and synthetic HLS assets verified mutual pause; filter/refresh destroyed tracked real WaveSurfer/HLS instances. The production lifecycle POST/sync path refreshed saved media on mock soft-delete and restore while retaining the filter. Browser diagnostics contained expected fixture HTTP 500/favicon 404 entries, not uncaught script errors.

Re-run with synthetic fixtures `tone.wav`, `audio.webm`, `audio.mp4`, `video.mp4`, `hls/master.m3u8` in `MEDIA_FIXTURE_DIR` (1-second test tone; 2-second solid-color H.264/AAC video and its HLS remux). Start `node tests/browser/r2-browser-server.mjs`, then in Chromium at `http://127.0.0.1:4179`:

```js
const checks = await import('/__verify.mjs');
await checks.verifyMedia();
await checks.verifyMicrophone();
```

## Automated verification

- Test-first unified-pane contract failed before composition, then passed. Additional late-body cancellation and late-preview status regressions were observed failing before their fixes.
- `node --test tests/browser/resourcelab-audio-r1.test.mjs tests/browser/resourcelab-media.test.mjs`: **22 passed**. Includes all routes, inconclusive intent, original File/no video copy, shared fields/token, duplicate/conflicting actions, failure/cancel, canceled late response, queued/failed/AlreadyPending jobs, bounded timeout/resume, replacement-draft identity and filter/player cleanup. Poll timeout tests accelerate only the timer, not busy-state guards.
- `dotnet test tests/CrmCommunity.Tests/CrmCommunity.Tests.csproj --no-restore -c Release -v minimal` with integration gates off: **120 passed, 110 environment-gated skips, 0 failed**.
- Focused filter `AudioProcessorTests|AudioIntegrationHardeningTests|AudioResourceSliceTests|LifecycleEndpointsAndUiTests|ProcessAsync_SyntheticRotation90`, with SQL/audio/video tool gates on: **33 passed, 0 skipped/failed**. Includes actual FFmpeg extraction/canonical processing, mode-specific size guard, isolated SQL/fake-storage publication/dedup/failure/Range checks, real MVC lifecycle authorization/antiforgery/rendering/mutations, and existing synthetic HLS processor regression.
- SQL audio tests use generated isolated databases; lifecycle HTTP tests use the guarded `ResourceLabDb_LifecycleTests` database. S3/ClamAV runtime gates stayed off; application auto-migrate/seed was disabled. No owner database mutation or real S3 operation.
- Release web build: **passed, 0 warnings/errors**. `node --check`: passed for the upload module, both Node test files, browser fixture server/check module and extracted Razor inline script. `git diff --check`: passed (only Git LF→CRLF notices).

## Remaining limitations / checkpoint

- Browser uploads were mocked, not an authenticated MVC-to-S3 end-to-end run. Physical microphone devices/permission prompts and cross-browser decoder differences were not tested; inconclusive metadata has an explicit server-validated fallback.
- Cancellation does not imply server rollback. Deliberate retries retain existing backend attachment/dedup semantics, not request idempotency.
- Existing ClamAV daemon 100 MiB deployment limits/throughput still need operations review; fail-closed scanning is unchanged.
- No new libraries, schema/migration/key/profile changes, real S3 writes/deletes, owner DB mutation, STT/subtitles, benchmark, commit or push. Stopped at **06D-M**; no 06E work.

## 06D-M corrective checkpoint

Baseline: `98f5ad82c3399aa2bdb17268b66be011744d7973` (clean working tree).

- Fixed output-specific browser duration handling. Audio and extraction remain 300 seconds; HLS uses its existing 600-second server limit. Both selected Video output changes and explicit intent changes recompute submit eligibility against the chosen mode without replacing/discarding the selected file. Unknown duration remains server-authoritative. A 420-second video is eligible for HLS, blocked for extraction, and eligible again after switching back.
- A Video/HLS submission is blocked while any prior `pendingJob` remains unresolved (including after cancellation, polling timeout or status connection failure). The original Resume Polling job ID remains owned and available. Audio and extraction submissions do not change `pendingJob`. Existing `AlreadyPending` success behavior remains: clear the completed pending job, preserve the source draft, and require explicit resubmission to attach.
- Added focused duration/output/intent and pending ownership regressions. They failed before the fixes; after the fixes the complete existing Media/Audio browser suite passed: **25/25**. This suite extracts and uses the production `withButtonBusy` helper; delayed-submit duplicate-click tests continue to verify its real guard and control restoration.
- Release web build passed with **0 warnings/errors**. `node --check` passed for the Media module and browser tests/fixtures. `git diff --check` passed (Git only reported existing LF→CRLF normalization notices).
- Scope stayed frontend/test/docs only: no backend, processor, schema/profile/migration/object-key, dependency, owner DB or real S3 changes; no exhaustive regression campaign, commit/push or 06E work.
