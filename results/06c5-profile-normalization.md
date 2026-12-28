# Slice 06C.5 — Processing Profile Identity Normalization | Results & Evidence

- **Date** December 28, 2026
- **Baseline** commit `59a5e92` (06C checkpoint)
- **Scope** Normalize six processing profile IDs by removing `-v1` via explicit mappings while keeping `ProfileVersion` separate; update active options/config/UI/tests; add a conflict-safe EF Core data migration and focused tests. No commit/push, no owner DB migration, no S3 transaction, no audio behavior changes, no 06D work.

## Approved mappings

| Legacy ProfileId | Normalized ProfileId |
|---|---|
| `image-webp-v1` | `image-webp` |
| `image-adaptive-v1` | `image-adaptive` |
| `doc-pdf-preserve-v1` | `doc-pdf-preserve` |
| `doc-pdf-lossless-v1` | `doc-pdf-lossless` |
| `doc-pdf-balanced-v1` | `doc-pdf-balanced` |
| `video-hls-h264-v1` | `video-hls-h264` |

`audio-webm-opus-mono` is intentionally unchanged. All profiles keep separate `ProfileVersion` values (current default `"1"`); processing behavior/encodings, authorization, dedup identity boundaries, lifecycle rules, and image role coverage are unchanged.

## Changed files

- Options/consumers:
  - `src/CrmCommunity.Web/Options/ImageProcessingOptions.cs` — fixed/adaptive IDs normalized; internal read-only `LegacyFixedProfileId` retained for delivery compatibility. `ResolveStrategy` still accepts only canonical active IDs.
  - `src/CrmCommunity.Web/Options/DocumentProcessingOptions.cs` — preserve/lossless/balanced IDs normalized; `ResolvePolicy` still accepts only canonical active IDs.
  - `src/CrmCommunity.Web/Options/VideoProcessingOptions.cs` — default ID normalized.
  - `src/CrmCommunity.Web/Services/Delivery/ImageDeliveryService.cs` — legacy Fixed role fallback accepts both canonical `image-webp` and pre-normalization `image-webp-v1` for existing Ready resources.
- Config/UI:
  - `src/CrmCommunity.Web/appsettings.json` — configured image/document/video profile IDs updated.
  - `src/CrmCommunity.Web/Views/ResourceLab/Index.cshtml` — document profile `<option>` values updated.
- Migration:
  - `src/CrmCommunity.Web/Data/ResourceLab/Migrations/20261228031351_NormalizeProcessingProfileIds.cs` (new)
  - `src/CrmCommunity.Web/Data/ResourceLab/Migrations/20261228031351_NormalizeProcessingProfileIds.Designer.cs` (new)
  - `ResourceLabDbContextModelSnapshot.cs` unchanged (data-only migration; no schema/index changes).
- Tests:
  - `tests/CrmCommunity.Tests/ProcessingProfileNormalizationTests.cs` (new focused tests: normalized IDs/resolvers, all-status migration + metadata preservation + index unchanged, active-identity collision abort, scoped registry dedup + separate `ProfileVersion`, canonical/legacy Fixed delivery).
  - `tests/CrmCommunity.Tests/VideoUploadPipelineTests.cs` — added legacy `video-hls-h264-v1` rejection check.
  - Active SQL/UI fixtures updated to normalized literals: `ResourceLifecycleSqlServerTests.cs`, `ResourceGarbageCollectionSqlServerTests.cs`, `OrphanDiscoverySqlServerTests.cs`, `LifecycleEndpointsAndUiTests.cs`, `LifecycleRealVnptS3E2ETests.cs`, `ImageDeliveryAndUiTests.cs`, `DocumentDeliveryTests.cs`, `PipelineHardeningTests.cs`, `ImageDedupConcurrencySecurityTests.cs`, `VideoBenchmarkCleanupTests.cs`.
- Documentation: `progress.md`, this file.

## Migration details

- **Migration name:** `20261228031351_NormalizeProcessingProfileIds`
- **Target:** `resourcelab.Resources.ProfileId` for resources having any of the six legacy IDs, across **all statuses** (not limited to three rows or active statuses).
- **Conflict detection:** Before any update, the migration groups resulting `(OwnerModule, OwnerScope, SourceHash, NormalizedProfileId, ProfileVersion)` over active statuses `Pending`, `Ready`, `PendingDeletion`. If any group has more than one row, it raises `THROW 51000` with a message referencing `UX_Resources_ActiveIdentity` and aborts before modifying data. It never merges or deletes resources.
- **Preserved data:** Resource IDs, `ProfileVersion`, hashes, attachments, objects, object keys, jobs, status/lifecycle metadata, and existing schema/index definitions. Only `ProfileId` values matching the six legacy mappings are changed; unrelated/audio/canonical IDs remain untouched.
- **Rollback safety:** `Down` throws `NotSupportedException`. Canonical IDs after migration cannot be blindly reversed because they may belong to resources legitimately created after normalization. Restore a pre-migration backup or perform a reviewed manual reconciliation if rollback is required.
- **Owner DB status:** Pre-implementation read-only observation showed `ResourceLabDb` contained 3 legacy rows: 1 Ready `doc-pdf-preserve-v1` (Documents), 1 Ready `image-adaptive-v1` (Images), 1 Ready `video-hls-h264-v1` (Videos). The migration was **not** applied to owner `ResourceLabDb`; when approved it will normalize those rows (and any additional legacy rows present at that time).

### Owner migration command

Run from the repository root with owner-approved SQL connection configuration (existing `ConnectionStrings__ResourceLabConnection` / local config) after taking a backup:

```powershell
dotnet ef database update 20261228031351_NormalizeProcessingProfileIds --project src/CrmCommunity.Web --startup-project src/CrmCommunity.Web --context ResourceLabDbContext --configuration Release
```

Apply migration before deploying new code that creates normalized IDs, and verify any environment/local overrides (`ImageProcessing__ProfileId`, `DocumentProcessing__ProfileId`, `VideoProcessing__ProfileId`) no longer use legacy `-v1` IDs.

## Focused verification

| Check | Result |
|---|---|
| `dotnet build CrmCommunity.sln -c Release --no-restore` | Succeeded, 0 warnings, 0 errors. |
| `$env:RUN_SQL_TESTS='1'; dotnet test tests/CrmCommunity.Tests/CrmCommunity.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~ProcessingProfileNormalizationTests" --logger "console;verbosity=normal"` | **5/5 passed** on isolated temporary SQL databases (created/dropped per test; each test uses unique `ResourceLabDb_ProfileNormTest_*` database from `master`). Covers normalized IDs/resolver rejection of legacy IDs, all six mappings across all statuses with attachment/object/job/lifecycle preservation and unchanged active index, collision pre-check abort with no updates/history entry, registry scoped identity/dedup across scopes/profiles/separate `ProfileVersion=1,2`, and delivery for canonical + legacy Fixed role fallback (with authorization check). |
| Pure focused tests: `ResourceLabModelTests`, `PdfDocumentProcessorTests.DocumentProcessingOptions_DefaultsAndPolicyResolution_3A_U1`, `AudioProcessorTests`, `VideoProcessorTests`, `VideoUploadPipelineTests.UploadAsync_PreReservationGuards...` (without tool/SQL env) | **14 passed, 13 skipped** (tool-dependent tests skipped because audio/video tool env flags were not set), 0 failed. Includes new legacy video ID rejection. |
| Existing image SQL/UI tests on isolated DB `ResourceLabDb_ProfileNormVerify_20261228` via `RESOURCELAB_SQL_CONNECTION` override (created then dropped): `ImageDeliveryAndUiTests.DeliveryEndpoints*`, `ImageAdaptiveIntegrationTests.AdaptivePipeline_ScopedDedup*`, `ImageDedupConcurrencySecurityTests.UploadAsync_DifferentScopeOrProfile*` | **4/4 passed**. Owner `ResourceLabDb` was not used/migrated. |
| `git diff --check` | Exit 0 (clean). |

Not run (per scope): full regression suite, browser/Playwright, media benchmarks, real S3/S3 delete, 06D. No automatic commit or push performed.

## Remaining legacy references and why

- `src/CrmCommunity.Web/Data/ResourceLab/Migrations/20261228031351_NormalizeProcessingProfileIds.cs`: required explicit legacy -> canonical SQL mappings and legacy `WHERE` list.
- `src/CrmCommunity.Web/Options/ImageProcessingOptions.cs` (`LegacyFixedProfileId`), `ImageDeliveryService.cs`, and compatibility tests (`ProcessingProfileNormalizationTests.cs`): intentional read-only compatibility for pre-migration Fixed delivery and legacy rejection assertions; new active uploads only accept normalized IDs.
- `tests/CrmCommunity.Tests/VideoUploadPipelineTests.cs` and `ProcessingProfileNormalizationTests.cs`: deliberate negative tests asserting legacy `-v1` IDs are rejected for new active uploads.
- Historical evidence (`results/*.md`, older `progress.md` entries, earlier benchmark docs/records): intentionally left unchanged as historical snapshots. No active code/config/UI/tool reference uses legacy IDs beyond the migration/compatibility paths above.

## Risks / questions

1. **Deployment order:** Apply the data migration before starting new code that writes canonical IDs. If new canonical rows are created while legacy rows coexist, the migration's conflict pre-check will abort by design; resolve conflicts manually before retrying.
2. **Rollback:** `Down` is fail-fast unsupported. Keep a pre-migration backup; restoring old code after migration without restoring backup could recreate legacy IDs and break normalization invariants.
3. **Configuration overrides:** Any `appsettings.Local.json` or environment overrides still using legacy `-v1` profile IDs will be rejected by active resolvers/upload pipelines after deployment; update them to normalized IDs.
4. **Owner approval:** Migration was not applied to `ResourceLabDb`. Owner should review the 3 observed legacy rows and run the command above when ready.
