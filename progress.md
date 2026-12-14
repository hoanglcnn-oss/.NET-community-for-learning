# ResourceLab PoC Progress

- **Current Slice:** `02 – Image` (**In Progress**)
- **Current Step:** `2C – Scoped Dedup, Concurrency & Security Gate` (**DONE – Verified**)
- **Next Step:** `2D – Authenticated Delivery & Minimum UI (2D-I1..I3)`
- **Baseline:** `(not) legacy docs/ResourceLab-Implementation-Handoff-v1.0.md`

## Completed
- `1A Storage Smoke Test`: Dựng `tools/ResourceLab.StorageSmoke`, unit tests `StorageBoundaryGuardTests`, và xác minh thực tế `LIST` / `PUT` / `HEAD` / `GET` (SHA-256) / `Presigned GET` + expiry / `DELETE` + `HEAD 404` trên VNPT S3 (`results/01-foundation.md`).
- `1B Storage Adapter & Boundary Guard`: Đưa `ObjectStorageOptions`, `ObjectStorageBoundaryGuard`, `ObjectKeyBuilder`, `IObjectStorageAdapter`, `S3ObjectStorageAdapter` vào `CrmCommunity.Web` (`1B-U1`, `1B-U2` PASS; `1B-I1` PASS via `2B-I1`).
- `1C Streaming Workspace, Security & SHA-256`: Đưa `LocalWorkspaceManager`, `FileSignatureInspector`, `ClamAvMalwareScanner`, `UploadIngestService` vào `CrmCommunity.Web`, pass unit tests (`1C-U1`..`1C-U4` PASS) và verify `1C-R1` với container `clamav/clamav:stable` (`2/2 Passed`).
- `1D SQL Registry & Atomic Reservation`: Tạo `ResourceLabDbContext` (`resourcelab` schema, 4 bảng, filtered unique index `UX_Resources_ActiveIdentity`), `ResourceRegistryService`, migration `InitialResourceLab`, pass `1D-U1` và `1D-R1` trên SQL Server Docker `localhost,14333` (`3/3 Passed`, tổng suite `59/59 Passed`).
- `2A Image Structural Validation & SkiaSharp WebP Processor`: Cài `SkiaSharp 4.159.0`, tạo `ImageProcessingOptions` (`image-webp-v1`, `MaxPixels = 40_000_000`, `MaxDimension = 12_000`), `IImageProcessor`, `SkiaImageProcessor` (guard trước decode, auto-orient EXIF, giữ alpha, 3 variants không upscale), pass `2A-U1`..`2A-U4` (`65/65 Passed` tại thời điểm hoàn tất 2A).
- `2B End-to-End Image Upload Pipeline`: Mở rộng `ResourceRegistryService` (`MarkObjectStoredAsync`, `MarkObjectVerifiedAsync`, guard `IsRequired && Verified` trước `MarkReadyAsync`), tạo `ImageUploadPipelineService`, pass default suite `69/69 Passed` và `7/7 Passed` trên SQL Server thật + VNPT S3 thật (`1B-I1`, `2B-I1`, `2B-I2` PASS trong `results/02-image.md`).
- `2C Scoped Dedup, Concurrency & Security Gate`: Tạo `ImageDedupConcurrencySecurityTests`, pass `4/4 Passed` trên SQL Server thật (`2C-I1`..`2C-I4` PASS) và `73/73 Passed` toàn bộ suite.

## Accepted for PoC (Local Decisions)
- `BasePrefix = poc_lab/` được chốt làm prefix cô lập cho PoC trên bucket `dofa`; thời hạn demo để mở (chưa đặt lịch).

## Pending / Open Blockers
- Không còn blocker ở Slice 01 và 2A–2C.
- Các bước `2D` (`2D-I1..I3`) và `2E` (`2E-B1..B3`) của Slice 02 vẫn ở trạng thái `NOT RUN`.
