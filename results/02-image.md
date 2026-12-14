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
| `2C-I2` | Scope & Profile Isolation | **PASS** | `UploadAsync_DifferentScopeOrProfile_CreatesIndependentResourcesAndObjects_2C_I2`: cùng byte ảnh cho `scopeA/v1`, `scopeB/v1`, `scopeA/v2` → `3` `ResourceId` độc lập, `9` S3 `PUT` |
| `2C-I3` | Concurrent upload cùng file + scope + profile | **PASS** | `UploadAsync_ConcurrentSameFileScopeProfile_CreatesSingleResourceNoDuplicatePut_2C_I3`: 2 luồng `Barrier(2)` → `1 PublishedNew` + `1 AlreadyPending/ReusedReady` cùng `ResourceId`, tổng S3 `PUT = 3`, SQL có đúng `1` row `Resources` |
| `2C-I4` | Security Gate (spoof, corrupt, EICAR) trước S3 | **PASS** | `UploadAsync_SecurityGate_BlocksSpoofedCorruptAndEicarBeforeS3_2C_I4`: spoof text/MZ → `RejectedIngest`; corrupt JPEG → `RejectedInvalidImage` (`Resource.Status=Failed`, `0` attachment); EICAR → `RejectedIngest` + đưa vào `quarantine/`; `0` S3 `PUT`, `uploads/` & `processing/` sạch |
| — | Default suite sau 2C | **PASS** | `dotnet test CrmCommunity.sln`: `73/73 Passed` (`Failed: 0, Skipped: 0`, `0` warnings) |

---

## Pending Steps (`NOT RUN`)

| ID | Nhóm | Trạng thái |
|---|---|---|
| `2D-I1`..`2D-I3` | Authenticated Delivery, Responsive UI & Cache/Presigned | **NOT RUN** |
| `2E-B1`..`2E-B3` | Storage Benchmark, Resource Benchmark & Visual Quality | **NOT RUN** |
