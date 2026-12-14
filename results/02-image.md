# Slice 02 – Image | Results & Evidence

- Cập nhật: 14/12/2026
- Baseline: `ResourceLab-Implementation-Handoff-v1.0.md`

## Candidate WebP Profile (`Proposed` — chưa phải production policy)

- **Profile:** `ProfileId = "image-webp-v1"`, `ProfileVersion = "1"`
- **Engine:** `SkiaSharp 4.159.0` (`SKEncodedImageFormat.Webp`)
- **Guards:** `MaxPixels = 40_000_000`, `MaxDimension = 12_000` (kiểm tra trước khi cấp phát pixel buffer)
- **Variants (`IsRequired = true`, không upscale):**
  - `thumbnail` (`thumbnail.webp`): max width `320px`, `Q75`
  - `feed` (`feed.webp`): max width `960px`, `Q80`
  - `full` (`full.webp`): max width `2560px`, `Q90`

---

## Step 2A: Image Structural Validation & SkiaSharp WebP Processor (`PASS`)

### 1. Components Implemented in `CrmCommunity.Web`
- Package `SkiaSharp 4.159.0` (`SkiaSharp.NativeAssets.Win32 4.159.0`).
- `Options/ImageProcessingOptions.cs` + section `ImageProcessing` trong `appsettings.json`.
- `Services/Processing/IImageProcessor.cs` + `SkiaImageProcessor.cs` (guard pixel/dimension từ `SKCodec`, reject `SKCodecResult != Success`, auto-orient theo EXIF `EncodedOrigin`, giữ alpha, sinh 3 variants WebP trực tiếp từ bitmap đã chuẩn hóa, không upscale, strip EXIF).
- Đăng ký `ImageProcessingOptions` và `IImageProcessor` trong `Program.cs`.

### 2. Verification Matrix

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `2A-U1` | Large valid image → 3 WebP variants | **PASS** | `SkiaImageProcessorTests.ProcessAsync_LargeJpeg_ProducesThreeScaledWebpVariants_2A_U1`: `3000x2000` → `320x213`, `960x640`, `2560x1707`, valid WebP + SHA-256 match |
| `2A-U2` | Small image no-upscale | **PASS** | `SkiaImageProcessorTests.ProcessAsync_SmallImage_DoesNotUpscaleAnyVariant_2A_U2`: `200x150` → cả 3 variants giữ nguyên `200x150` |
| `2A-U3` | Alpha preservation & EXIF auto-orient | **PASS** | `ProcessAsync_AlphaPng_PreservesTransparency_2A_U3` (giữ alpha `0` và `255`); `ProcessAsync_ExifRotatedJpeg_AutoOrientsAndStripsExif_2A_U3` (`RightTop` `400x200` → `200x400`, output `TopLeft`) |
| `2A-U4` | Corrupt/truncated & pixel/dimension guards | **PASS** | `ProcessAsync_CorruptOrTruncatedImage_FailsCleanlyWithoutOutputs_2A_U4` & `ProcessAsync_ExceedingDimensionOrPixelGuard_RejectsBeforeDecode_2A_U4` (`65/65 Passed`, `0` warnings) |

---

## Step 2B: End-to-End Image Upload Pipeline (`PASS`)

### 1. Components Implemented in `CrmCommunity.Web`
- `Services/Registry/ResourceRegistryService.cs`: thêm `MarkObjectStoredAsync`, `MarkObjectVerifiedAsync`, và invariant trong `MarkReadyAsync` chặn commit `Ready` nếu có `ResourceObject` `IsRequired` chưa `Verified`.
- `Services/Processing/ImageUploadPipelineService.cs` + đăng ký `Scoped` trong `Program.cs`: nối `UploadIngestService` → `ResourceRegistryService.ReserveOrReuseAsync` → `SkiaImageProcessor` → `RecordExpectedObjectsAsync` (trước khi `PUT`) → `S3ObjectStorageAdapter.PutObjectAsync` → `MarkObjectStoredAsync` → `HeadObjectAsync` verify `ContentLength` → `MarkObjectVerifiedAsync` → `MarkReadyAsync` → best-effort workspace cleanup (`uploads/` & `processing/`).

### 2. Verification Matrix

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `2B-I1` | Real E2E upload (`CrmCommunity.Web` → SQL Server + VNPT S3 `poc_lab/`) | **PASS** | `RUN_SQL_TESTS=1` + `RUN_S3_E2E_TESTS=1` (`ImageUploadPipelineTests.UploadAsync_RealVnptS3_EndToEnd_VerifiesSha256AndCleansUp_2B_I1`): upload JPEG `1600x1200` → `PublishedNew`, `PUT` 3 objects vào `poc_lab/mxh/{scope}/images/{id}/`, `HEAD` + `OpenReadAsync` khớp SHA-256 cả 3 variants, SQL `Ready`, workspace sạch, cleanup xóa sạch 3 objects (`HEAD` = `null`). Đồng thời verify `1B-I1`. |
| `2B-I2` | Partial S3 failure recovery & safety | **PASS** | `UploadAsync_PartialS3Failure_MarksFailed_DoesNotCommitReady_PreservesInventory_CleansWorkspace_2B_I2`: lỗi `PUT` ở variant 2 → `FailedStorageOrPublish`, SQL `Resource.Status == Failed`, `0` attachment, `ResourceObjects` (`1 Verified`, `2 Expected`), workspace sạch. |
| — | Default unit suite + SQL pipeline suite | **PASS** | `dotnet test CrmCommunity.sln`: `69/69 Passed` (`0` warnings); SQL/S3 filtered run (`ImageUploadPipelineTests \| ResourceRegistrySqlServerTests`): `7/7 Passed`. |

---

## Step 2C: Scoped Dedup, Concurrency & Security Gate (`PASS`)

### 1. Verification Matrix (`ImageDedupConcurrencySecurityTests`, `RUN_SQL_TESTS=1`)

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `2C-I1` | Scoped Dedup (đổi tên file, cùng scope & profile) | **PASS** | `UploadAsync_SameHashScopeProfile_RenamedFile_ReusesReadyWithoutReencodeOrS3Put_2C_I1`: lần 2 trả `ReusedReady`, cùng `ResourceId`, `AttachmentId` mới; `SkiaImageProcessor` chỉ chạy 1 lần, S3 `PUT` giữ nguyên `3`, SQL có `1 Resource` + `2 Attachments` |
| `2C-I2` | Scope & Profile Isolation | **PASS** | `UploadAsync_DifferentScopeOrProfile_CreatesIndependentResourcesAndObjects_2C_I2`: cùng byte ảnh cho `scopeA/v1`, `scopeB/v1`, `scopeA/v2` → `3` `ResourceId` độc lập, `9` S3 `PUT`. *(Lưu ý phạm vi: `ProfileVersionOverride` hiện chứng minh tách identity SQL/S3; chưa thay đổi tham số thuật toán encode giữa `v1` và `v2`)* |
| `2C-I3` | Concurrent upload cùng file + scope + profile | **PASS** | `UploadAsync_ConcurrentSameFileScopeProfile_CreatesSingleResourceNoDuplicatePut_2C_I3`: 2 luồng `Barrier(2)` → `1 PublishedNew` + `1 AlreadyPending/ReusedReady` cùng `ResourceId`, tổng S3 `PUT = 3`, SQL có đúng `1` row `Resources` |
| `2C-I4` | Security Gate (spoof, corrupt, EICAR) trước S3 | **PASS** | `UploadAsync_SecurityGate_BlocksSpoofedCorruptAndEicarBeforeS3_2C_I4`: spoof text/MZ → `RejectedIngest`; corrupt JPEG → `RejectedInvalidImage` (`Resource.Status=Failed`, `0` attachment); EICAR → `RejectedIngest` + đưa vào `quarantine/`; `0` S3 `PUT`, `uploads/` & `processing/` sạch |

---

## Hardening P0 (`PASS`)

### 1. Các lỗ hổng đã đóng
- `ResourceRegistryService.MarkReadyAsync`: bắt buộc `expectedRequiredCount >= 1` và `requiredStatuses.Count == expectedRequiredCount` + tất cả đều `Verified` (chặn inventory rỗng `0` dòng hoặc thiếu).
- `ImageUploadPipelineService` + `MarkFailedIfStillPendingAsync`: bọc toàn bộ phần sau `ReservedNew` trong `try/catch`, kiểm tra trạng thái thật trong DB trước khi compensate (không ghi đè `Ready` thành `Failed`), tránh `Resource` kẹt `Pending`.
- `EnvFactAttribute`: thay early-return ở 16 integration tests bằng `Skip` tường minh khi thiếu `RUN_SQL_TESTS=1` / `RUN_S3_E2E_TESTS=1` / `RUN_CLAMAV_TESTS=1`.
- `.github/workflows/ci.yml`: sửa branch trigger từ `main` sang `master`.
- `2B-I1` cleanup: xóa S3 theo inventory SQL và dọn sạch các dòng test trong SQL để không để lại `Resource Ready` mồ côi.

### 2. Verification Matrix

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `2B-H1` | `MarkReadyAsync` chặn inventory rỗng & thiếu | **PASS** | `PipelineHardeningTests.MarkReadyAsync_RejectsEmptyOrIncompleteInventory_RequiresAllExpectedVerified_2B_H1`: throw trên `0/3` và `1/3`, chỉ cho qua khi `3/3 Verified` |
| `2B-H2` | Exception khi processing không kẹt `Pending` & không ghi đè `Ready` | **PASS** | `PipelineHardeningTests.UploadAsync_ExceptionDuringProcessing_MarksFailedNotStuckPending_AndAllowsRetry_2B_H2`: crash ở `IImageProcessor` chuyển `Resource` sang `Failed`; `MarkFailedIfStillPendingAsync` trên `Ready` trả `false` |
| `2B-H3` | Honest test reporting (`[EnvFact]`) | **PASS** | `dotnet test CrmCommunity.sln`: `61 Passed, 16 Skipped, 0 Failed (Total: 77)` |

---

## Step 2D: Authenticated Delivery & Minimum UI (`PASS`)

### 1. Components Implemented in `CrmCommunity.Web`
- `Services/Delivery/IResourceAccessPolicy.cs` + `PoCResourceAccessPolicy.cs` (server-side unit access: `owner`/`member` vào `LAB00001` & `LAB00002`, `outsider` chỉ vào `LAB00002`).
- `Services/Delivery/ImageDeliveryService.cs` (`GetAttachmentMetadataAsync`, `OpenVariantAsync`, `GetPresignedVariantUrlAsync`, `ListAccessibleAttachmentsAsync`).
- `Features/ResourceLab/ResourceLabController.cs` + `Views/ResourceLab/Index.cshtml` + link trên `Views/Shared/_Layout.cshtml` (`/ResourceLab`, `POST /resourcelab/images/upload`, `GET /resourcelab/attachments/{id}/meta`, `GET /resourcelab/attachments/{id}/variants/{role}`).

### 2. Verification Matrix (`ImageDeliveryAndUiTests`, `RUN_SQL_TESTS=1`)

| ID | Capability | Status | Evidence (Observed) |
|---|---|---|---|
| `2D-I1` | Server-side Auth Delivery (allow vs `403`, không lộ metadata) | **PASS** | `member@demo.local` nhận `200` trên `/meta` và `/variants/feed`; `outsider@demo.local` bị `403 Forbidden` và body không chứa `secret-board.webp` hay `ResourceId` |
| `2D-I2` | Minimum UI responsive `srcset`/`sizes` + Full View | **PASS** | `GET /ResourceLab` trả `200` HTML chứa `srcset=`, `320w`, `960w`, `2560w`, `sizes=`, `loading="lazy"` và link `/variants/full` |
| `2D-I3` | Backend proxy `Cache-Control`/`ETag` & Presigned GET | **PASS** | Proxy trả `Cache-Control: max-age=300, private` và `ETag`; `?mode=presigned` trả URL JSON; UI JS xử lý cả HTTP `403` và `500` cho presigned hết hạn |

---

## Pending Steps (`NOT RUN`)

| ID | Nhóm | Trạng thái |
|---|---|---|
| `2E-B1`..`2E-B3` | Storage Benchmark, Resource Benchmark & Visual Quality | **NOT RUN** |
