# ResourceLab PoC Progress

- **Current Slice:** `01 – Foundation` (**COMPLETE – Verified**)
- **Current Step:** `1D – SQL Registry & Atomic Reservation` (**DONE – Verified**)
- **Next Step:** `Slice 02 – Image (Validation, SkiaSharp WebP Variants, End-to-End Upload & Delivery)`
- **Baseline:** `(not) legacy docs/ResourceLab-Implementation-Handoff-v1.0.md`

## Completed
- `1A Storage Smoke Test`: Dựng `tools/ResourceLab.StorageSmoke`, unit tests `StorageBoundaryGuardTests`, và xác minh thực tế `LIST` / `PUT` / `HEAD` / `GET` (SHA-256) / `Presigned GET` + expiry / `DELETE` + `HEAD 404` trên VNPT S3 (`results/01-foundation.md`).
- `1B Storage Adapter & Boundary Guard`: Đưa `ObjectStorageOptions`, `ObjectStorageBoundaryGuard`, `ObjectKeyBuilder`, `IObjectStorageAdapter`, `S3ObjectStorageAdapter` vào `CrmCommunity.Web` (`1B-U1`, `1B-U2` PASS; `1B-I1` NOT RUN).
- `1C Streaming Workspace, Security & SHA-256`: Đưa `LocalWorkspaceManager`, `FileSignatureInspector`, `ClamAvMalwareScanner`, `UploadIngestService` vào `CrmCommunity.Web`, pass unit tests (`1C-U1`..`1C-U4` PASS) và verify `1C-R1` với container `clamav/clamav:stable` (`2/2 Passed`).
- `1D SQL Registry & Atomic Reservation`: Tạo `ResourceLabDbContext` (`resourcelab` schema, 4 bảng, filtered unique index `UX_Resources_ActiveIdentity`), `ResourceRegistryService`, migration `InitialResourceLab`, pass `1D-U1` và `1D-R1` trên SQL Server Docker `localhost,14333` (`3/3 Passed`, tổng suite `59/59 Passed`).

## Accepted for PoC (Local Decisions)
- `BasePrefix = poc_lab/` được chốt làm prefix cô lập cho PoC trên bucket `dofa`; thời hạn demo để mở (chưa đặt lịch).

## Pending / Open Blockers
- Không còn blocker ở Slice 01. `1B-I1` (S3Adapter thật qua `CrmCommunity.Web`) sẽ được verify trực tiếp ở luồng end-to-end đầu tiên của Slice 02.
