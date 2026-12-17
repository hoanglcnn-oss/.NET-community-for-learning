# ResourceLab PoC Progress

- **Current Slice:** `04 – Video` (**IN PROGRESS — Step 4B Ready for Review**)
- **Current Step:** `4B Video Upload Pipeline, Durable Jobs & Job Status Endpoint`
- **Next Step:** `4B Review Gate -> Define 4C (Background Worker, Job Claim, S3 Publication & Recovery)`
- **Baseline:** `(not) legacy docs/ResourceLab-Implementation-Handoff-v1.0.md`

## Completed
- `1A Storage Smoke Test`: Dựng `tools/ResourceLab.StorageSmoke`, unit tests `StorageBoundaryGuardTests`, và xác minh thực tế `LIST` / `PUT` / `HEAD` / `GET` (SHA-256) / `Presigned GET` + expiry / `DELETE` + `HEAD 404` trên VNPT S3 (`results/01-foundation.md`).
- `1B Storage Adapter & Boundary Guard`: Đưa `ObjectStorageOptions`, `ObjectStorageBoundaryGuard`, `ObjectKeyBuilder`, `IObjectStorageAdapter`, `S3ObjectStorageAdapter` vào `CrmCommunity.Web` (`1B-U1`, `1B-U2` PASS; `1B-I1` PASS via `2B-I1`).
- `1C Streaming Workspace, Security & SHA-256`: Đưa `LocalWorkspaceManager`, `FileSignatureInspector`, `ClamAvMalwareScanner`, `UploadIngestService` vào `CrmCommunity.Web`, pass unit tests (`1C-U1`..`1C-U4` PASS) và verify `1C-R1` với container `clamav/clamav:stable` (`2/2 Passed`).
- `1D SQL Registry & Atomic Reservation`: Tạo `ResourceLabDbContext` (`resourcelab` schema, 4 bảng, filtered unique index `UX_Resources_ActiveIdentity`), `ResourceRegistryService`, migration `InitialResourceLab`, pass `1D-U1` và `1D-R1` trên SQL Server Docker `localhost,14333` (`3/3 Passed`).
- `2A Image Structural Validation & SkiaSharp WebP Processor`: Cài `SkiaSharp 4.159.0`, tạo `ImageProcessingOptions` (`image-webp-v1`), `IImageProcessor`, `SkiaImageProcessor`, pass `2A-U1`..`2A-U4`.
- `2B End-to-End Image Upload Pipeline`: Tạo `ImageUploadPipelineService`, pass `1B-I1`, `2B-I1`, `2B-I2` trên SQL Server thật + VNPT S3 thật (`results/02-image.md`).
- `2C Scoped Dedup, Concurrency & Security Gate`: Tạo `ImageDedupConcurrencySecurityTests`, pass `2C-I1`..`2C-I4` trên SQL Server thật.
- `Hardening P0 + 2D Authenticated Delivery & Minimum UI`: Đóng các finding 4.2, 4.3, 4.5, 5 (`MarkReadyAsync` exact count, `MarkFailedIfStillPendingAsync`, `[EnvFact]`, `ci.yml -> master`, `2B-I1` SQL cleanup); dựng `IResourceAccessPolicy`, `ImageDeliveryService`, `ResourceLabController`, Minimum UI `/ResourceLab` (`2B-H1..H3`, `2D-I1..I3` PASS; default suite `61 Passed, 16 Skipped, 0 Failed`).

- `2E Benchmark & Quality Evidence`: Hoàn thành benchmark định lượng `2E-B1`, `2E-B2` trên dataset `test-assets/slice02/` và VNPT S3/SQL/ClamAV thật (`results/02-image.md`, commit `82c0ebd`).
- `2F Evidence-Driven Revision`: Hoàn thành `2F-A` TopLeft fast-path (`b3048ac`), `2F-B` adaptive local experiment (`581ca38`), `2F-C` Feed/Full delivery separation (`9dafdf6`, verified Playwright `390×844` & `1440×900` @ `DPR=1,2`), và `2F-D` comparative + objective quality (`results/02-image-revision.md`, `6d305dc`).
- `2G Adaptive Pipeline Integration & Final Validation`: Hoàn thành `2G-A` migration `AddResourceObjectImageRoleCoverageAndDimensions` + `ImageProcessingStrategy` (`c89fadd`), `2G-B` `ConservativePreserveInspector` + Adaptive `SkiaImageProcessor` (`806bff1`), `2G-C` `ResourceRegistryService` role-coverage `MarkReadyAsync` + `ImageUploadPipelineService` (`493954c`), `2G-D` role-coverage delivery + intrinsic `srcset` (`081b3fd`), và `2G-E` full regression (`87/87 Passed`) + unified comparative + Playwright Full + cleanup (`results/02-image-integration.md`).
- `3A PDF Structural Validation & Processor`: Hoàn thành `DocumentProcessingOptions` (`Lossless` default `50 MiB`, `500` pages, `30s/60s` timeout, `2` concurrent, `150 MiB` workspace), `IDocumentProcessor`, `PdfDocumentProcessor` (qpdf 12.4.3 + Ghostscript 10.08.1, Mandatory Preserve cho Signed/Form/EmptySig, geometry check, structural security traversal, bounded output + early-kill) (`d38f64b`, `f6bfa01`).
- `3B Document Upload Pipeline & 51 MiB Endpoint`: Hoàn thành `DocumentUploadPipelineService`, `POST /resourcelab/documents/upload` (51 MiB HTTP limit), `REV-3B-01..05` (`MaxPages` trước dedup, cross-scope isolation, partial failure, cancellation, unsafe action/embedded file), verified real SQL/ClamAV/VNPT S3 + Kestrel (`7b275eb`, `18dbfa2`).
- `3C Document Delivery & HTTP Range`: Hoàn thành `HttpByteRangeParser`, `DocumentDeliveryService`, `/resourcelab/documents/{id}/meta` và `GET`/`HEAD /content` (`206`/`416`/`If-Range` fallback, `nosniff`, sanitized `Content-Disposition`, canonical SHA-256 ETag, storage length guard, tab Documents trên `/ResourceLab`), verified real VNPT S3 `3C-I4` (`fd59a03`, `3cc72cc`).
- `3D Document Benchmark & Integrity Evidence`: Dựng `tools/ResourceLab.DocumentBenchmark` + `document_integrity.py`, chạy Phase A (6 files × 3 policies × 3 runs + 5 rejection fixtures), Phase B (real SQL/ClamAV/VNPT S3 + dedup + Range smoke + exact cleanup) và integrity/render comparison (`results/03-document.md`).
- `4A Video Inspection & Standalone FFmpeg HLS Processor`: Cài FFmpeg 9.1, chạy FFprobe inventory 6 fixtures `test-assets/slice04/`, dựng `VideoProcessingOptions` (`video-hls-h264-v1`), `FfprobeVideoInspector`, `FfmpegHlsVideoProcessor` (strict no-upscale, FPS normalization, rotation handling, `-xerror -err_detect explode`, bounded kill + cleanup, strict HLS validator), pass 12/12 `VideoProcessorTests` (`085de3b`, `e17d429`).
- `4B Video Upload Pipeline & Durable Job Creation`: Đồng bộ video limit `100 MiB` (`101 MiB` HTTP), migration additive `AddResourceJobDurableContext` trên `resourcelab.ResourceJobs`, `LocalWorkspaceManager.StageUploadForProcessing`, `ResourceRegistryService.ReserveVideoOrReuseAsync`, `VideoUploadPipelineService`, `VideoJobStatusService` (requester vs same-unit minimal status masking), endpoints `/resourcelab/videos/upload` & `/resourcelab/videos/jobs/{jobId}`, pass 8/8 `VideoUploadPipelineTests` trên SQL/ClamAV/FFprobe/Kestrel thật.

## Accepted for PoC (Local Decisions)
- `BasePrefix = poc_lab/` được chốt làm prefix cô lập cho PoC trên bucket `dofa`; thời hạn demo để mở (chưa đặt lịch).
- `DG-01A..F`, `DG-02`, `DG-03` đã tích hợp hoàn chỉnh; **Default PoC Profile (Slice 02) = `Adaptive` (`image-adaptive-v1`, v1)**, giữ nguyên `Fixed` (`image-webp-v1`) để tương thích, đối chiếu và rollback.
- **Slice 03 – Document (CLOSED — Accepted for PoC):** **Default PoC Profile = `Lossless` (`doc-pdf-lossless-v1`)**, Alternative = `Preserve` (`doc-pdf-preserve-v1`), Opt-in Experimental = `Balanced` (`doc-pdf-balanced-v1`, visually acceptable trên visual spot-check nhưng ghi nhận text extraction diffs và Ghostscript AGPLv3/Commercial licensing). Human Visual Review: `PASS` (subjective visual spot-check trên các trang đại diện trong `compare.html`).

## Pending / Deferred (Post-Technical Closure)
- **Contextual Human Review:** `DEFERRED TO DEMO` (đánh giá theo ngữ cảnh Thumbnail / Feed / Full View trên 3 case đại diện `IMG-01`, `IMG-05`, `IMG-06`).
- **Business Quality Acceptance:** `PENDING` | **Production Readiness:** `NOT ASSESSED`.
- **Future Optimization (không phải blocker):** Benefit-driven Variant Generation, Direct Preserve zero-encoding (Slice 02); tái sử dụng `PdfStructuralInspection` giữa pre-reserve inspect và `ProcessAsync` (Slice 03).
