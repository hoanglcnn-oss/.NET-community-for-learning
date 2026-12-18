# Slice 05 – Lifecycle & Garbage Collection | Results & Evidence

- **Cập nhật:** 18/12/2026
- **Trạng thái:** **CLOSED — Accepted for PoC** (Business Quality Acceptance: `PENDING`; Production Readiness: `NOT ASSESSED`)
- **Baseline:** `ResourceLab-Implementation-Handoff-v1.0.md`
- **Cấu hình mặc định (`LifecycleOptions`, `Proposed` — chưa phải production policy):**
  - `RecoveryPeriod = 7 days` | `OrphanGracePeriod = 24 hours` | `FailedGracePeriod = 1 hour` | `OrphanReverifyDelay = 5 seconds` | `MaxDeleteRetries = 3` | `DeleteBatchSize = 20` | `OrphanScanMaxObjects = 10,000` | `OrphanScanPageSize = 1000`
  - `PhysicalDeleteEnabled = false` và `ObjectStorage:DeleteEnabled = false` mặc định (fail-closed; GC chỉ chạy on-demand).

---

## 1. Environment & Isolation Contract

- **SQL Server:** Docker SQL Server 2022 (`localhost,14333`), cô lập cứng vào database test riêng **`ResourceLabDb_LifecycleTests`** thông qua allowlist `ValidateDedicatedDatabaseName` (reject mọi catalog khác, kể cả demo DB `ResourceLabDb`).
- **Object Storage:** VNPT S3-compatible (`https://vnpt-s3.gdata.com.vn`, bucket `dofa`, `BasePrefix = "poc_lab/"`).
- **S3 Run Isolation (`5E`):** Toàn bộ test E2E thật chạy dưới `runScope = LC5E-{runId}` (`poc_lab/mxh/LC5E-{runId}/`), bọc qua `RunScopedExactInventoryStorageDecorator` kiểm tra đồng thời **prefix của `runScope`** và **exact registered keys** ngay tại tầng thực thi `DeleteObjectAsync`, kèm kiểm tra pre-delete DB guard (`0` ứng viên GC ngoài `runScope`) trước khi bật delete gates.

---

## 2. Verification Matrix (Observed)

| Step / ID | Nội dung kiểm chứng | Môi trường | Status | Evidence (Observed) |
|---|---|---|---|---|
| `5A-I1..I6` & `REV-5A-01..03` | Additive migration `AddResourceLifecycleMetadata`, shared `UPDLOCK, ROWLOCK` + detach stale tracked state, demand-driven expiry (không cần timer), `SoftDelete`/`Restore`/`Release`/`Hold`/`Failed` grace, race `Restore`/`Reserve` vs `Deleting` | Real SQL Server (`ResourceLabDb_LifecycleTests`) | **PASS** | `ResourceLifecycleSqlServerTests`: `7/7 Passed` (gồm 2-`DbContext` `REV_5A_01`) |
| `5B-I1..I8` & `REV-5B-01..02` | Strictly read-only dry-run, fail-closed gates, atomic claim (`Deleting` + `DeletePending` trước S3 DELETE), exact inventory & boundary validation, `ActiveGcResourceTracker` 1-node lock, retry `HEAD` reconcile (`404` vs `403`/timeout), no double-count, anti-starvation batch SQL filter, `Unavailable` (`404` + row-lock recheck `Ready`) | Real SQL Server (`ResourceLabDb_LifecycleTests`) + Mock S3 | **PASS** | `ResourceGarbageCollectionSqlServerTests`: `10/10` SQL + `1/1` unit guard (`DedicatedDatabaseGuard_AllowsOnlyLifecycleTestDatabase`) |
| `5C-I1..I3` & `REV-5C-01..03` | Paginated `ListObjectsPageAsync`/`ListAllObjectsAsync` (repeated/missing token, `BasePrefix` + `subPrefix` guard), strictly read-only two-pass orphan discovery (`ObjectKey`/`SizeBytes`/`LastModifiedUtc`/`ETag`, 5 phân loại, `IsIncomplete`), `LastModified` missing / canonical key check, `OrphanScanMaxObjects` clamp, deterministic race trên cùng `ResourceId` > 24h | Real SQL Server + Mocked `IAmazonS3` / Mock S3 | **PASS** | `S3ObjectStorageAdapterTests` (4 tests mới) + `OrphanDiscoverySqlServerTests`: `5/5 Passed` |
| `5D-I1..I2` & `REV-5D-01..02` | 10 Lifecycle endpoints (`[ValidateAntiForgeryToken]`, auth `owner`/`member`/`outsider`, không lộ metadata/ref counts cross-unit, confirmation gates `400`/`409`), tab `Lifecycle` trên `/ResourceLab` (system-wide batch warning, `DRY-RUN ONLY`, UI auto-refresh sau mutation, `isOnHold` validation) | `WebApplicationFactory` + Real SQL Server + Mock S3 | **PASS** | `LifecycleEndpointsAndUiTests`: `2/2 Passed` |
| `5E-I1..I5` | **Real VNPT S3 E2E (Synthetic Storage Fixtures):** (1) Upload & bảo vệ đa loại bằng synthetic storage fixtures qua `ObjectKeyBuilder` (Image `2` WebPs, PDF `1`, Video HLS `8` objects = `11` objects; **không** chạy lại toàn bộ media processing pipeline); (2) Dry-run vs Exact GC Delete + `HEAD 404` toàn bộ `11/11`; (3) Partial failure retry `HEAD` reconcile + real `Unavailable` (`404`); (4) Two-pass Orphan Dry-Run trên VNPT S3 thật (`24h` grace bảo vệ object mới, và test-only `1s` grace với clock control nhận diện `CandidateOrphan`, `0` delete); (5) Cleanup verify `0` S3 objects + `0` SQL rows | Real SQL Server (`ResourceLabDb_LifecycleTests`) + **Real VNPT S3 (`poc_lab/mxh/LC5E-.../`)** | **PASS** | `LifecycleRealVnptS3E2ETests`: `1/1 Passed` (`10s`); `dotnet test CrmCommunity.sln` default suite: **`101/101 Passed`** (`0` warnings); Slice 05 SQL/HTTP suite (`RUN_SQL_TESTS=1`): **`25/25 Passed`** |

---

## 3. Logical vs Physical Reclaimed Bytes

- **Logical Reclaimed Bytes (Exact, Measured):**
  - Được tính **chỉ** khi `ResourceObject` có `SizeBytes > 0` và `OutputHash != null` chuyển từ `DeletePending → Deleted` bằng conditional `ExecuteUpdateAsync` (`affected == 1`), loại trừ `Expected` objects (`0` bytes) và không bao giờ cộng trùng khi retry (`REV-5B-01`, `5B-I4`, `5E-I2`, `5E-I3`).
  - Trong `5E-I2`, bài test đã assert khớp chính xác 100% trong bộ nhớ (`gcReport.TotalLogicalReclaimedBytes == expectedLogicalTotal`) cho tổng kích thước 11 synthetic fixture objects đã upload (Image 2 WebPs + PDF 1 + Video HLS 8 objects). **Lưu ý raw evidence:** bài test không xuất file log raw byte riêng cho từng object ra đĩa, nên không ghi con số byte cụ thể khi không có raw log và không chạy lại real S3 tests.
- **Physical Reclaimed Bytes (`NOT VERIFIED / NOT CLAIMED`):**
  - `ResourceGarbageCollectionService` luôn trả `PhysicalReclaimedBytes = null` và `PhysicalReclamationVerified = false`.
  - **Quy tắc bằng chứng:** Cả `HEAD 404` lẫn `DeleteMarker` rỗng từ response `DeleteObject` **đều không chứng minh dung lượng vật lý đã được thu hồi** trên object storage nếu chưa xác minh cấu hình bucket versioning và cơ chế hạch toán dung lượng của provider.

---

## 4. Ghi chú kiểm thử & Giới hạn còn lại (Limitations)

1. **Synthetic Storage Fixtures trong `5E`:** Bài test `LifecycleRealVnptS3E2ETests` sử dụng các payload nhỏ (synthetic WebP/PDF/HLS `.m3u8`/`.ts` upload trực tiếp qua `ObjectKeyBuilder`) để kiểm chứng lifecycle/GC/reconcile/orphan trên VNPT S3 thật, **không** chạy lại toàn bộ pipeline xử lý media (SkiaSharp / qpdf / FFmpeg) vốn đã được kiểm chứng ở Slices 02–04.
2. **Test-only `OrphanGracePeriod = 1s` (`5E-I4` Pass B):** Ngưỡng `1s` chỉ là cấu hình test ngắn hạn để kiểm chứng phát hiện `CandidateOrphan` end-to-end với `ListAllObjectsAsync` trên VNPT S3 thật, đi kèm kiểm soát sai lệch clock (`Max(UtcNow, S3 LastModifiedUtc + 2s)`). Cấu hình mặc định của PoC vẫn giữ `24 hours`.
2. **1-Node PoC Tracker:** `ActiveGcResourceTracker` chống concurrent GC/retry cùng `ResourceId` trong phạm vi 1 process (`ConcurrentDictionary`), phù hợp kiến trúc PoC 1-node.
3. **On-Demand GC & Delete Gates Mặc Định `false`:** Không có background timer tự động xóa vật lý hoặc tự động expire attachment; cả `Lifecycle:PhysicalDeleteEnabled` và `ObjectStorage:DeleteEnabled` mặc định đều là `false` (chỉ bật có kiểm soát khi thực nghiệm).
4. **Orphan Discovery Strictly Dry-Run:** `OrphanDiscoveryService` không bao giờ thực hiện xóa tự động; `ExistingResourceMissingInventory` và `UnparseableOrForeignKey` luôn được tách riêng để con người đối soát.
