# 06D-R1 — Audio Integration Hardening

Baseline reviewed: `0cc3ffdb82eb1fdf3153caebf58b1d8e3b9d1773`.

## Review findings

| Finding | Confirmed root cause / evidence | Fix | Regression test and result | Remaining limitation |
|---|---|---|---|---|
| REV-06D-01 — Range response | Confirmed: audio controller checked only `ContentLength`; it did not check storage `StatusCode` or `Content-Range`. | `ObjectReadResult` now carries optional `ContentRange`; S3 maps `GetObjectResponse.ContentRange`. Audio delivery requires status 206 + exact `bytes start-end/total` for a range, or status 200 + exact total length + no Content-Range for full reads. Rejected streams are disposed and return 502. PDF/video call sites remain source-compatible. | `AudioContentController_ValidatesStorageStatusRangeAndLength_AndDisposesRejectedStreams`: passed on isolated SQL DB; covers 200 for whole-object Range (rejected), incorrect 206 range, length mismatch, valid partial/full and 416 without storage access. | No live S3/provider response was exercised. |
| REV-06D-02 — failed publication / transaction state | Confirmed: `MarkReadyAsync` changed tracked state and added an attachment before `SaveChanges`/commit; rollback did not repair EF state. Old compensation first read status, then saved a potentially stale tracked entity. | `MarkReadyAsync` detaches the failed attachment, rolls back, and reloads/detaches the resource. Compensation is a conditional DB update from Pending to Failed only, then detaches any tracked resource. Audio persisted lengths are validated before ingest/reservation. Failure retains expected object inventory; no storage deletion is attempted. | `MarkReadyRollback_DetachesFailedAttachmentAndCompensatesOnlyDatabasePendingState` and `AudioPipeline_PublishesMetadataBeforeReady_AndCompensatesPutFailureForRetry`: passed on isolated SQL DB. `AudioReservation_DeduplicatesWithinScopeSeparatesScopesAndHandlesPendingRestore`: passed, including Ready reuse, cross-scope separation, AlreadyPending and restore. | HEAD-failure compensation and retry after a genuinely ambiguous network-level commit acknowledgment were not fault-injected. Storage dedup does not provide request/attachment idempotency; repeated successful reuse can create another attachment by the accepted contract. |
| REV-06D-03 — upload race | Confirmed: the prior busy helper owned only the Send button; other handlers could replace/discard the draft during the request, and success cleared the current draft without identity-checking it. | Explicit request state locks controls and guards handlers, associates completion with its initiating draft, and uses AbortController on tab/page lifecycle. Failed/canceled request preserves the draft and warns that browser cancellation does not guarantee server rollback. | `tests/browser/resourcelab-audio-r1.test.mjs`: delayed upload proves controls remain locked, replacement/discard cannot change the active draft, token/signal are sent, failure preserves draft; tab leave aborts while preserving the draft. **3/3 passed.** | This is a deterministic browser-API harness, not a full interactive browser or network/server race test. |
| REV-06D-04 — request security / disclosure | Confirmed: upload lacked antiforgery validation and sent unfiltered pipeline `Detail`/inspection/hash/canonical data to clients. | Added `[ValidateAntiForgeryToken]`; frontend sends `RequestVerificationToken`; owner-scope authorization remains before ingest. Upload response now contains only public outcome/IDs/sanitized detail; pre-result exceptions are logged internally and return generic text. | `UploadAudio_RequiresAntiforgeryAttributeAndSanitizesMalwareDetails`: passed; confirms antiforgery attribute, denied owner scope before scanner access, and no malware/quarantine detail in client response. | Missing/invalid antiforgery tokens and MVC serialization of a real storage exception were not exercised through a full HTTP cookie/token round-trip. |
| REV-06D-05 — deadline/concurrency | Confirmed: pipeline called `IAudioInspector` before entering `FfmpegAudioProcessor`’s semaphore/deadline. | Added processor-owned input inspection using the same semaphore; one deadline begins before gate wait/inspection and is carried into process/output validation/waveform work. Prepared inspection remains hash/size-verified. | `FfmpegAudioProcessor_InputInspectionUsesSameConcurrencyGateAndHonorsCancellation_06D_R1` and `FfmpegAudioProcessor_InspectionConsumesSharedProcessingDeadline_06D_R1`: passed. | Real FFprobe duration-measurement timeout behavior still depends on FFmpeg tooling and was not run in this checkpoint. |
| REV-06D-06 — saved player lifecycle | Confirmed: saved WaveSurfer instances/listeners were not retained for teardown, list refresh replaced DOM without destroy, and saved players were not coordinated with preview playback. | Track saved WaveSurfer/player listeners, destroy before DOM replacement and at pagehide, pause all other players on play and pause saved players on tab hide. Continue using stored peaks/duration and native media. | Browser harness passed repeated initialization/refresh teardown and playback conflict checks. | No browser-engine audio device/media playback was run. |

## Verification

- Release build: `dotnet build src/CrmCommunity.Web/CrmCommunity.Web.csproj --no-restore -c Release -v minimal` — passed, 0 warnings/errors.
- Targeted integration: `AudioIntegrationHardeningTests` — 5 SQL tests passed on isolated randomly named SQL databases plus 1 non-SQL request-security test; no owner DB migration. Tests used fake storage and synthetic audio fixtures.
- The SQL content test exercises authorized content delivery; metadata endpoint authorization is implemented through the same resolver but does not have a separate endpoint-level test in this checkpoint.
- Processor tests: the two 06D-R1 inspection gate/deadline tests — passed.
- Browser regression: `node --test tests/browser/resourcelab-audio-r1.test.mjs` — 3 passed.
- `node --check` passed for the audio module and browser regression file.
- `git diff --check` passed (line-ending normalization notices only, if emitted).
- No real VNPT S3 operations, migration to owner DB, commit or push.

---

# 06D-R2 — Browser Send Busy-State Regression

Baseline: `b04a00c26b0477831f89cc9740b919821c4da888`.

## Root cause and fix

Confirmed: the Send handler set `uploadState`, called `updateControls()`, and thereby disabled Send before invoking the shared `withButtonBusy`. That helper intentionally returns without invoking the callback when its button is already disabled. The fetch therefore never ran and the module-level request state could remain set.

The audio handler now calls `withButtonBusy` while Send is still enabled. The callback takes ownership of upload state and disables/updates the other controls only after the helper has accepted the click. Existing callers and behavior of the shared helper were not changed. Completion remains associated with the initiating draft, and controls are recalculated after success, failure or abort.

## Evidence

- Browser regression tests now evaluate the **actual `withButtonBusy` function extracted from `Views/ResourceLab/Index.cshtml`**, including its `btn.disabled` early return; no unconditional helper mock remains.
- `node --test tests/browser/resourcelab-audio-r1.test.mjs`: **4 passed**. Covers delayed failure preserving the draft and blocking duplicate Send/replacement/discard, success clearing the initiating draft and restoring controls, player cleanup, and abort-on-tab-leave preserving the draft.
- Real Chromium Send flow used the real `resourcelab-audio.js`, actual shared helper source, and a local mocked HTTP upload endpoint. A synthetic WAV File was supplied through Chromium; clicking Send produced **exactly one POST**, HTTP 200, sent `RequestVerificationToken: mock-browser-token`, showed “Audio upload succeeded (PublishedNew)”, cleared draft metadata, and restored idle controls. No S3 or owner DB was used.
- Actual upload retry after a simulated PUT failure: `AudioPipeline_PublishesMetadataBeforeReady_AndCompensatesPutFailureForRetry`, run with `RUN_SQL_TESTS=1` against a generated isolated SQL database and fake storage: **passed**. First PUT failure left a Failed resource with Expected inventory; a subsequent real pipeline invocation using a fresh DB context published successfully as Ready.
- JavaScript `node --check` passed for the audio module, browser regression and browser harness.

## Limitations

- The Chromium check used a focused local harness with a mocked upload endpoint, not the full authenticated ResourceLab MVC page.
- SQL retry test used fake storage and an isolated generated database; no owner migration or real storage operation occurred.
- A concurrent request that the server accepted before browser abort can still finish server-side; browser abort is not a rollback guarantee.
