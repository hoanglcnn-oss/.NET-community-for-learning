# Slice 06D — Audio Resource Integration | Results & Evidence

## Scope completed

- Added `Audios` resource typing and canonical `audios/{resourceId}/audio.webm` object identity.
- Added nullable duration and typed JSON audio metadata to `ResourceObjects` through additive migration `20261228120000_AddAudioResourceMetadata`.
- Added candidate container detection for the audio ingest route. FFprobe remains authoritative for actual audio streams, codecs, duration and real-video rejection. Existing ClamAV scanning remains fail-closed and runs before FFprobe/media processing.
- Added synchronous `AudioUploadPipelineService`: validates canonical profile identity (`audio-webm-opus-mono`, version `1`), inspects before reservation/dedup, reuses the prepared inspection only after source-size and SHA-256 checks, persists expected inventory before storage PUT, verifies object length with HEAD, persists validated metadata before `Ready`, and preserves partial-write inventory if publication fails.
- Added authorized proxy-only delivery with metadata, GET/HEAD, single-byte-range semantics (`206` / `416`), `ETag`, safe content disposition, and storage-length mismatch `502`. Audio presigned URLs are not supported.
- Integrated server upload, saved-audio list, native player fallback, optional stored waveform peaks, and list/tab refresh into ResourceLab.
- Added audio metadata clearing on terminal GC finalization and `audios` mapping for orphan discovery.
- Scoped storage dedup remains distinct from request/attachment idempotency: concurrent `AlreadyPending` does not promise an attachment for this request; no new idempotency subsystem was added.

## Verification

| Check | Result |
|---|---|
| `dotnet build src/CrmCommunity.Web/CrmCommunity.Web.csproj --no-restore -v q` | Passed, 0 warnings / 0 errors |
| `node --check src/CrmCommunity.Web/wwwroot/js/resourcelab-audio.js` | Passed |
| Focused `AudioResourceSliceTests` | 8 passed, 0 failed |
| Full `CrmCommunity.Tests` suite | 115 passed, 103 skipped, 0 failed |
| `git diff --check` | Passed (Git emitted only LF/CRLF normalization notices) |

The skipped tests are gated environment tests for SQL Server, FFmpeg media fixtures, ClamAV or real S3. No migration was applied to the owner database. Browser end-to-end and real storage/media integration evidence remain pending.
