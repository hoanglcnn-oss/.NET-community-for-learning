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

### 4. Pending / Out-of-Scope tại 1A
- Chưa có xác nhận governance chính thức từ người phụ trách bucket `dofa` về prefix lab lâu dài (`poc_lab/` hay `_resource_lab/`) và thời hạn demo.
- Chưa test `Range` requests (`Accept-Ranges` / `206 Partial Content`) — chuyển sang bước Storage Adapter / Slice 03.
