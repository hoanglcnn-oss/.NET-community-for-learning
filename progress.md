# ResourceLab PoC Progress

- **Current Slice:** `01 – Foundation`
- **Current Step:** `1B – Storage Adapter & Boundary Guard` (Define)
- **Next Step:** `1B – Storage Adapter & Boundary Guard` (Implement & Verify)
- **Baseline:** `(not) legacy docs/ResourceLab-Implementation-Handoff-v1.0.md`

## Completed
- `1A Storage Smoke Test`: Dựng `tools/ResourceLab.StorageSmoke`, unit tests `StorageBoundaryGuardTests` (`32/32 Passed`), và xác minh thực tế `LIST` / `PUT` / `HEAD` / `GET` (SHA-256) / `Presigned GET` + expiry / `DELETE` + `HEAD 404` trên VNPT S3 (`results/01-foundation.md`).

## Accepted for PoC (Local Decisions)
- `BasePrefix = poc_lab/` được chốt làm prefix cô lập cho PoC trên bucket `dofa`; thời hạn demo để mở (chưa đặt lịch).

## Pending / Open Blockers
- Chưa kiểm chứng SQL Server local connection & ClamAV runtime (thuộc các bước tiếp theo của Slice 01).
