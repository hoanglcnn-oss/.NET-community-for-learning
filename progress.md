# ResourceLab PoC Progress

- **Current Slice:** `01 – Foundation`
- **Current Step:** `1C – Streaming Workspace, Security & SHA-256 Hash Foundation` (**DONE – Verified incl. 1C-R1**)
- **Next Step:** `1D – SQL Registry & Atomic Reservation`
- **Baseline:** `(not) legacy docs/ResourceLab-Implementation-Handoff-v1.0.md`

## Completed
- `1A Storage Smoke Test`: Dựng `tools/ResourceLab.StorageSmoke`, unit tests `StorageBoundaryGuardTests`, và xác minh thực tế `LIST` / `PUT` / `HEAD` / `GET` (SHA-256) / `Presigned GET` + expiry / `DELETE` + `HEAD 404` trên VNPT S3 (`results/01-foundation.md`).
- `1B Storage Adapter & Boundary Guard`: Đưa `ObjectStorageOptions`, `ObjectStorageBoundaryGuard`, `ObjectKeyBuilder`, `IObjectStorageAdapter`, `S3ObjectStorageAdapter` vào `CrmCommunity.Web` (`1B-U1`, `1B-U2` PASS; `1B-I1` NOT RUN).
- `1C Streaming Workspace, Security & SHA-256`: Đưa `LocalWorkspaceManager`, `FileSignatureInspector`, `ClamAvMalwareScanner`, `UploadIngestService` vào `CrmCommunity.Web`, pass `55/55` tests (`1C-U1`..`1C-U4` PASS) và verify `1C-R1` với container `clamav/clamav:stable` (`2/2 Passed`).

## Accepted for PoC (Local Decisions)
- `BasePrefix = poc_lab/` được chốt làm prefix cô lập cho PoC trên bucket `dofa`; thời hạn demo để mở (chưa đặt lịch).

## Pending / Open Blockers
- Chưa kiểm chứng kết nối SQL Server local cho `ResourceLabDb` / bảng registry mới (thuộc `1D`).
