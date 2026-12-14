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
| `1B-I1` | Opt-in integration check qua `S3ObjectStorageAdapter` thật vào `poc_lab/` | **NOT RUN** | Chưa chạy riêng; sẽ kiểm chứng cùng luồng upload ở bước sau khi có cấu hình User Secrets cho `CrmCommunity.Web` |
