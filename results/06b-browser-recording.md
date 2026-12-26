# Slice 06B — Browser Recording | Results & Evidence

- **Date** December 26, 2026
- **Baseline** `ResourceLab_06-07_Handoff_v0.1.md`
- **Environment** Windows desktop, .NET SDK 10.0.404, Node.js 24.13.0, Playwright 1.62.0, and Selenium 4.41.0. Browser tests used an authenticated session on the local Kestrel `/ResourceLab` route, generated audio fixtures, and browser-provided fake microphone streams.

## Verification matrix

| Step | Check | Observed result |
|---|---|---|
| 06B.1 | Choose, play, pause, seek, replace, and discard a file | WAV/PCM, MP3, Ogg/Opus, WebM/Opus, M4A/AAC, and raw AAC fixtures played in Chrome, Edge, and Firefox. Empty, corrupt, unsupported, video, 301-second, and larger-than-25-MiB inputs were rejected in the Playwright runs. |
| 06B.2 | Record, stop, preview, and record again | Chrome 159.0.8154.113, Edge 159.0.4402.78, and Firefox 153.0 (Playwright) returned `audio/webm;codecs=opus`. Installed Firefox 162.0.2 also recorded and played WebM/Opus. |
| 06B.3 | Waveform and native playback | Waveform displayed for file and recording drafts. Clicking the midpoint of a two-second fixture sought the same native player. Chrome played a file with the WaveSurfer asset blocked. Installed Firefox played, paused, and sought a recorded draft both with and without WaveSurfer. |
| 06B.4 | Recover from errors and clean up | Playwright exercised simulated permission denial, missing and delayed devices, ignored permission with a shortened timeout, cancellation, repeat recording, tab exit, draft replacement, and navigation cleanup. Chrome and Edge also exercised a synthetic track-ended event. Chrome with WebM/Opus support disabled kept file preview available. |
| 06B.4 | Enforce recording limits | With a shortened 1.5-second limit, auto-stop produced playable drafts across Chrome, Edge, and Playwright Firefox. The displayed durations were 1.3, 1.3, and 1.4 seconds respectively. With a 1,024-byte limit, all three stopped and rejected the oversized recording and released the microphone tracks. |
| 06B.4 | Confirm Send stays local and adjacent tabs still open | Send displayed its local ready status. Audio-only interactions produced zero HTTP requests in the recorded runs. The existing Upload, Delivery, Documents, Videos, and Lifecycle panes opened. |

## Build and test results

| Command | Result |
|---|---|
| `dotnet restore` | Succeeded. All projects were up to date. |
| `dotnet build --no-restore --configuration Release` | Succeeded. 0 warnings, 0 errors. |
| `dotnet test --no-build --configuration Release` | 101 passed, 94 skipped by environment prerequisites, 0 failed. |
| `node --check src/CrmCommunity.Web/wwwroot/js/resourcelab-audio.js` | Exit 0. |
| `git diff --check` | Exit 0. |

## Decisions exercised

- `DEC-06-01`–`DEC-06-05`, `DEC-06-07`–`DEC-06-09` and the 06B Send rule cover the local recording and file workflows, desktop targets, native microphone APIs, WebM/Opus runtime checks, and shared Blob/File drafts.
- `DEC-06-06` and the browser portion of `DEC-06-15` cover client peaks, one native playback element, and waveform fallback. WaveSurfer 8.1.6 is vendored under its BSD-3-Clause license.
- `DEC-06-12` and `DEC-06-16` cover client file screening and the configurable five-minute and 25 MiB limits. Browser screening uses file type and extension hints, native playback and duration, and a metadata check for video-capable containers. Authoritative codec and content inspection belongs to 06C.
- In Firefox, the recorder produced WebM with an infinite native duration and seeking returned to the start. `fix-webm-duration` 1.0.6 (MIT) uses the locally decoded duration to make a playback copy for WebM with missing duration. The shared draft retains the original recording bytes and MIME type.
- Auto-stop reserves up to 150 ms within the configured maximum for the recorder's final frames. The finished audio is still checked against the full duration limit.

## Remaining owner checks

1. Open `/ResourceLab` → **Audio** in desktop Chrome, Edge, and Firefox. Test browser Allow and Block prompts and read the resulting status. Record a few seconds of speech, then Stop, Play, Pause, seek, and Send. Confirm the microphone indicator clears and the network panel shows no upload.
2. Repeat with Cancel during capture, a physically disconnected device, and leaving the tab or page mid-recording. The synthetic track-ended assertion did not reproduce in Playwright Firefox, so verify disconnect recovery on installed Firefox in particular. Check headset and built-in microphone playback quality by ear.
3. Run a full five-minute capture and verify cutoff and recovery with normal browser settings, including a background tab or suspended machine. Mobile acceptance and environment-gated integration suites were outside this verification run.
