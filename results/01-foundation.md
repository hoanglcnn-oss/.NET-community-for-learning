# Slice 01 – Foundation | Results & Evidence

- Cập nhật: 14/12/2026
- Baseline: `ResourceLab-Implementation-Handoff-v1.0.md`

## Step 1A: Storage Smoke Test (`PASS`)

### 1. Verified Environment & SDK Config
- **Runtime / SDK:** `.NET SDK 10.0.404`, `AWSSDK.S3 4.1.4.3`
- **Endpoint:** `https://vnpt-s3.gdata.com.vn` (Ceph RGW signature quan sát qua `RequestId`)
- **Bucket:** `dofa` | **Region:** `auto` | **ForcePathStyle:** `true` | **BasePrefix (test):** `poc_lab/`
- **Credentials:** Nạp qua `.NET User Secrets` (`resourcelab-storage-smoke-1a`), không lưu trong source/git.

### 2. Capability Verification Matrix

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `1A-G1` | Boundary Guard unit tests | **PASS** | `dotnet test CrmCommunity.sln`: `32/32 Passed`, `0 Failed`, `0 Skipped` (`StorageBoundaryGuardTests`) |
| `1A-R1` | SDK Connect + Scoped `LIST` | **PASS** | HTTP `200`; `KeyCount=1`; `Prefix='poc_lab/'` |
| `1A-W1` | `PUT` sample object | **PASS** | HTTP `200`; `Key='poc_lab/smoke/20261214035001-30743610/smoke.txt'`; `ETag="2f7fadebfbd12777ef3dd0b298939223"` |
| `1A-W2` | `HEAD` created object | **PASS** | HTTP `200`; `ContentLength=88` (expected `88`); `ContentType=text/plain; charset=utf-8` |
| `1A-W3` | `GET` + SHA-256 verify | **PASS** | HTTP `200`; `SHA256Match=True`; `Actual=26f6b0d4cfde...` |
| `1A-W4` | `Presigned GET` + expiry | **PASS** *(quirk)* | Sau đồng bộ giờ NTP (`PresignedExpiry=15s`): `BeforeExpiry=200 (SHA256Match=True)`; `AfterExpiry=500` |
| `1A-D1` | `DELETE` + `HEAD` 404 verify | **PASS** | `DELETE` HTTP `204` (`DeleteMarker=none`); `HEAD` tiếp theo trả `404 NotFound` |

### 3. Key Learnings (Verified)
1. **Clock skew làm `X-Amz-Expires` âm trong `AWSSDK.S3`:** Trước khi đồng bộ giờ Windows, `LocalUtc` chậm hơn `ServerDate` ~64 giây (`03:46:59Z` vs `03:48:03Z`). `AWSSDK.S3` tự bù `X-Amz-Date` theo server (`034803Z`) nhưng `Expires` vẫn tính từ `DateTime.UtcNow` chưa bù, dẫn tới `X-Amz-Expires=-4` và bị từ chối `403 AccessDenied` ngay lập tức. Bắt buộc đảm bảo NTP sync trên host và tránh đặt presigned TTL quá ngắn.
2. **Expired Presigned URL trả HTTP `500`:** Sau khi hết hạn 15s (chờ 18s), VNPT S3 từ chối request nhưng trả HTTP `500` thay vì `403`. Code xử lý lỗi ở Delivery/Client không được giả định chỉ có `403` cho presigned URL hết hạn.
3. **Không phát sinh Delete Marker trên object test:** `DeleteObjectAsync` trả `204` với `DeleteMarker=none` và `HEAD` trả `404`. Tuy nhiên vẫn cần xác nhận chính sách versioning của bucket trước khi kết luận cho bài toán retention/GC.

---

## Step 1B: Storage Adapter & Boundary Guard (`Verified Unit Tests`)

### 1. Components Implemented in `CrmCommunity.Web`
- `Options/ObjectStorageOptions.cs` + `appsettings.json` (`ObjectStorage` section, `WriteEnabled=false`, `DeleteEnabled=false`, `BasePrefix="poc_lab/"`).
- `Services/Storage/ObjectStorageBoundaryGuard.cs` (fail-closed prefix & write/delete guard).
- `Services/Storage/ObjectKeyBuilder.cs` (canonical key `{BasePrefix}{ownerModule}/{ownerScope}/{type}/{resourceId}/{objectPath}`).
- `Services/Storage/IObjectStorageAdapter.cs` + `S3ObjectStorageAdapter.cs` (`PutObjectAsync`, `HeadObjectAsync`, `OpenReadAsync` với byte range, `GetPresignedReadUrl`, `DeleteObjectAsync`, `ListKeysAsync`).
- Đăng ký DI trong `Program.cs` (khởi tạo `IAmazonS3` lazy khi gọi thật để app/test không cần S3 secrets vẫn boot được).

### 2. Verification Matrix

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `1B-U1` | `ObjectKeyBuilder` & `ObjectStorageBoundaryGuard` unit tests | **PASS** | `dotnet test CrmCommunity.sln`: `48/48 Passed` (bao gồm `ObjectKeyAndGuardTests`) |
| `1B-U2` | `S3ObjectStorageAdapter` unit tests (mocked `IAmazonS3`) | **PASS** | `dotnet test CrmCommunity.sln`: `48/48 Passed` (bao gồm `S3ObjectStorageAdapterTests`) |
| `1B-I1` | Opt-in integration check qua `S3ObjectStorageAdapter` thật vào `poc_lab/` | **PASS** | Verified via `2B-I1` (`ImageUploadPipelineTests.UploadAsync_RealVnptS3_EndToEnd_VerifiesSha256AndCleansUp_2B_I1`, `RUN_SQL_TESTS=1` + `RUN_S3_E2E_TESTS=1`): 3 WebP objects `PUT` → `HEAD` → `OpenReadAsync` SHA-256 khớp 100% → `DELETE` → `HEAD` `null` dưới `poc_lab/` |

---

## Step 1C: Streaming Workspace, Security & SHA-256 Hash Foundation (`PASS`)

### 1. Components Implemented in `CrmCommunity.Web`
- `Options/WorkspaceOptions.cs` + `Options/MalwareScannerOptions.cs` + `appsettings.json` (`Workspace`, `MalwareScanner` với `FailClosed=true`).
- `Services/Security/LocalWorkspaceManager.cs` (3 vùng `uploads/`, `processing/`, `quarantine/` ngoài `wwwroot`, chặn path traversal).
- `Services/Security/FileSignatureInspector.cs` (magic-byte detection qua `FileSignatures` + container header WebP/MP4/MOV/WebM).
- `Services/Security/IMalwareScanner.cs` + `ClamAvMalwareScanner.cs` (giao thức TCP `zINSTREAM\0`, hỗ trợ `ScanFileAsync` & `ScanStreamAsync`, fail-closed khi lỗi/timeout).
- `Services/Security/UploadIngestService.cs` (stream trực tiếp ra đĩa, tính SHA-256 `IncrementalHash` lúc stream, check size & magic bytes, quét malware & quarantine khi infected).

### 2. Verification Matrix

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `1C-U1` | `LocalWorkspaceManager` isolation & quarantine | **PASS** | `dotnet test CrmCommunity.sln`: `55/55 Passed` (`UploadSecurityFoundationTests`) |
| `1C-U2` | `UploadIngestService` streaming SHA-256 & size guards | **PASS** | `dotnet test CrmCommunity.sln`: `55/55 Passed` (reject empty & oversized, không sót file) |
| `1C-U3` | `FileSignatureInspector` magic-byte & spoof rejection | **PASS** | `dotnet test CrmCommunity.sln`: `55/55 Passed` (PNG/WebP/PDF/MP4 pass; text/MZ spoof bị từ chối) |
| `1C-U4` | Fail-closed malware scan & `clamd` TCP `zINSTREAM` protocol | **PASS** | `dotnet test CrmCommunity.sln`: `55/55 Passed` (mock `IMalwareScanner` + loopback `TcpListener` stub) |
| `1C-R1` | `ClamAvMalwareScanner` runtime thật với `clamd` + EICAR test file | **PASS** | `RUN_CLAMAV_TESTS=1` trên `clamav/clamav:stable` (`127.0.0.1:3310`, `daily.cvd v28210`, `main.cvd v63`, `bytecode.cvd v339`): Clean PDF → `Verdict=Clean; Detail=stream: OK`; EICAR stream → `Verdict=Infected; Signature=Eicar-Test-Signature; Detail=stream: Eicar-Test-Signature FOUND` (`2/2 Passed`) |

### 3. Key Learning (`1C-R1`)
- Trên máy Windows có bật Windows Defender, ghi file EICAR ra đĩa temp bị OS chặn trước khi app mở đọc (`IOException: ... contains a virus or potentially unwanted software`). Để verify `clamd` nhận diện EICAR ổn định mà không phụ thuộc vào cấu hình loại trừ thư mục của Defender, `ClamAvRuntimeIntegrationTests` dùng `ScanStreamAsync` (stream thẳng qua `zINSTREAM` in-memory). File mẫu không bao giờ upload lên S3.

---

## Step 1D: SQL Registry & Atomic Reservation (`PASS`)

### 1. Components Implemented in `CrmCommunity.Web`
- `Data/ResourceLab/ResourceLabDbContext.cs` + `Entities/` (`Resource`, `ResourceAttachment`, `ResourceObject`, `ResourceJob`, `ResourceLabEnums.cs`) trên schema riêng `resourcelab` (`ResourceLabDb`).
- `Data/ResourceLab/Migrations/*_InitialResourceLab.cs` (migration độc lập, không chạm `AppDbContext`).
- `Services/Registry/ResourceRegistryService.cs` (`ReserveOrReuseAsync`, `RecordExpectedObjectsAsync`, `MarkReadyAsync`, `MarkFailedAsync`), xử lý race condition concurrent upload qua bắt `SqlException 2601/2627`.

### 2. Sơ đồ ERD 4 bảng (`schema: resourcelab`)

```mermaid
erDiagram
    Resources ||--o{ Attachments : "1:N (Restrict)"
    Resources ||--o{ ResourceObjects : "1:N (Restrict)"
    Resources ||--o{ ResourceJobs : "0..N (Restrict)"

    Resources {
        uniqueidentifier Id PK
        nvarchar OwnerModule "Scoped identity"
        nvarchar OwnerScope "Scoped identity"
        nvarchar ResourceType "Images|Documents|Videos"
        char SourceHash "SHA-256 (64)"
        bigint SourceSizeBytes
        nvarchar ProfileId
        nvarchar ProfileVersion
        nvarchar Status "UX_Resources_ActiveIdentity: Pending|Ready|PendingDeletion"
        datetimeoffset CreatedAtUtc
        datetimeoffset UpdatedAtUtc
    }

    Attachments {
        uniqueidentifier Id PK
        uniqueidentifier ResourceId FK
        nvarchar ContextId
        nvarchar ContextUnit
        nvarchar FileName
        nvarchar Status "Active|SoftDeleted|Released"
        datetimeoffset CreatedAtUtc
        datetimeoffset UpdatedAtUtc
    }

    ResourceObjects {
        uniqueidentifier Id PK
        uniqueidentifier ResourceId FK
        nvarchar ObjectKey "Unique per ResourceId"
        nvarchar Role "thumbnail|feed|full|canonical|poster|playlist"
        bigint SizeBytes
        nvarchar ContentType
        bit IsRequired
        nvarchar Status "Expected|Stored|Verified|DeletePending|Deleted"
        char OutputHash
        datetimeoffset CreatedAtUtc
    }

    ResourceJobs {
        uniqueidentifier Id PK
        uniqueidentifier ResourceId FK "Nullable before reserve"
        nvarchar JobType
        nvarchar Status "Queued|Running|Succeeded|Failed"
        nvarchar WorkspacePath
        int AttemptCount
        nvarchar LastError
        datetimeoffset CreatedAtUtc
        datetimeoffset UpdatedAtUtc
    }
```

### 3. Verification Matrix

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `1D-U1` | EF Core model, `Restrict` FKs & filtered unique index | **PASS** | `dotnet test CrmCommunity.sln`: `59/59 Passed` (`ResourceLabModelTests`) |
| `1D-R1` | Real SQL Server (`localhost,14333` / `ResourceLabDb`) migration, scoped dedup, concurrent race & state transitions | **PASS** | `RUN_SQL_TESTS=1` (`ResourceRegistrySqlServerTests`): `3/3 Passed` (reuse `Ready`, tách scope/profile, concurrent 2 luồng chỉ tạo 1 `Pending`, `Failed` không chặn reservation mới, `PendingDeletion` phục hồi về `Ready`) |
