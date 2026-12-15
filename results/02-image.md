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

## Step 2E: Quantitative Benchmark, Delivery Evidence & Decision Gate

- **Trạng thái tổng thể:** Quantitative Benchmark (`2E-B1`, `2E-B2` processing/E2E) đã chạy; Delivery Browser Benchmark hoàn thành phần quan sát network/DOM (`PARTIAL_OBSERVED_WITH_NOT_RUN`); Visual Quality **`PENDING REVIEW`**; **Slice 02 chưa đóng** (chờ Human Visual Review & Decision Gate).
- **Standalone Runner:** `tools/ResourceLab.ImageBenchmark/` (tái sử dụng trực tiếp `SkiaImageProcessor`, `ImageUploadPipelineService`, `UploadIngestService`, `ClamAvMalwareScanner`, `ResourceRegistryService`, `S3ObjectStorageAdapter`, `ObjectStorageBoundaryGuard`).
- **Raw Artifacts (gitignored):** `crm-community/benchmark-output/` (`dataset-metadata.json`, `storage-metrics.json/.csv`, `processing-runs.json/.csv`, `dedup-and-e2e.json`, `delivery-evidence.json`, `cleanup-verification.json`, `before-after/compare.html`).

> **Phân loại bằng chứng trong mục này:**
> - **Measured:** số liệu đo trực tiếp trên phần cứng/mạng lab.
> - **Correctness:** hành vi đúng/sai theo invariant (dedup, corrupt gate, boundary guard, cleanup).
> - **Proposal / Hypothesis:** nhận định kỹ thuật và phương án đề xuất ở Decision Gate (chưa áp dụng).

### 1. Environment & Methodology

- **OS & Hardware:** `Microsoft Windows 10.0.26200` (Windows 11 Pro 64-bit), CPU `Intel Core i5-13500HX` (14 cores / 20 logical processors), `31.73 GB` RAM.
- **Runtime & Engine:** `.NET 10.0.15` (`.NET SDK 10.0.404`), `SkiaSharp 4.159.0`, build `--configuration Release`.
- **Services (Phase B):** SQL Server 2022 Docker (`localhost,14333`, `ResourceLabDb`), ClamAV Docker (`clamav/clamav:stable`, `127.0.0.1:3310`, `FailClosed=true`), VNPT S3 (`https://vnpt-s3.gdata.com.vn`, bucket `dofa`, prefix `poc_lab/mxh/BENCH-20261215015847-d04f/`).
- **Dataset & Giới hạn đã ghi nhận (Measured metadata):**
  - `IMG-01` (`img01.jpg`, `8,878,846 B`, `3470×2150`, JPEG Adobe APP14 `FF D8 FF EE`, `TopLeft`): qua `FileSignatureInspector` (`image/jpeg`) không lỗi.
  - `IMG-02` (`img02.jpg`, `704,781 B`, `1184×2560`, JPEG JFIF, `TopLeft`): **không có EXIF orientation tag** — chỉ kiểm chứng ảnh dọc (`W < 2560`), **KHÔNG tính là real-image EXIF rotation validation**.
  - `IMG-03` (`img03.jpg`, `513,545 B`, `1367×1042`, JPEG JFIF): **format thực tế là JPEG lossy thay vì PNG** — kết quả text readability & compression chịu ảnh hưởng từ JPEG artifacts có sẵn ở nguồn.
  - `IMG-04` (`img04.png`, `224,566 B`, `800×600`, PNG RGBA): có alpha (`323,179` pixel `A=0`, `139,560` pixel bán trong suốt).
  - `IMG-05` (`img05.png`, `989 B`, `72×72`, PNG RGBA): ảnh rất nhỏ, có alpha (`1,472` pixel `A=0`).
  - `IMG-06` (`img06.webp`, `220,834 B`, `1280×793`, WebP lossy `VP8 `): ảnh đã nén WebP sẵn.
  - `IMG-07` (`8,878,846 B`): bản copy giống hệt từng byte của `IMG-01` (SHA-256 `d30164640938ea34...`), đổi tên, tạo tại `benchmark-output/derived-inputs/`.
  - `IMG-08` (`2,959,615 B`): bản cắt 1/3 đầu của `IMG-01` (qua magic bytes `image/jpeg`, lỗi decode `IncompleteInput`), tạo tại `benchmark-output/derived-inputs/`.
- **Phương pháp đo & Giới hạn phép đo:**
  - **Tách pha:** Phase A chạy offline thuần `SkiaImageProcessor.ProcessAsync` (1 warm-up `IMG-01` loại khỏi thống kê, sau đó `3` measured runs tuần tự/ảnh, gọi `GC.Collect` + `WaitForPendingFinalizers` trước mỗi run). Phase B chạy riêng qua `ImageUploadPipelineService` (ClamAV + SQL + VNPT S3).
  - **WorkingSet sampling:** Thread nền poll `Process.WorkingSet64` mỗi **`10 ms`** trên toàn bộ process .NET (`2–32` samples/run tùy thời gian xử lý). **Giới hạn:** phản ánh tổng RAM cấp cho cả process (CLR + Skia native heap), không phải RAM riêng của một bitmap, và xung ngắn < 10 ms có thể bị lọt giữa 2 nhịp sample. `GC.GetTotalAllocatedBytes(precise: true)` chỉ đo managed heap allocation (supplemental), không phản ánh native memory của `libSkiaSharp`.

### 2. Storage Results per Image (`2E-B1`, Measured — Current Profile `image-webp-v1`)

| ID | Source Format & Dim | Source Bytes | `thumbnail` (320/Q75) | `feed` (960/Q80) | `full` (2560/Q90) | TotalStoredBytes | DeltaBytes | Saving (%) |
|---|---|---:|---|---|---|---:|---:|---:|
| `IMG-01` | JPEG `3470×2150` | 8,878,846 | `320×198` · 13,794 B | `960×595` · 134,332 B | `2560×1586` · 1,368,332 B | 1,516,458 | -7,362,388 | **+82.92%** |
| `IMG-02` | JPEG `1184×2560` | 704,781 | `320×692` · 43,092 B | `960×2076` · 215,900 B | `1184×2560` · 439,186 B | 698,178 | -6,603 | **+0.94%** |
| `IMG-03` | JPEG `1367×1042` | 513,545 | `320×244` · 15,702 B | `960×732` · 116,976 B | `1367×1042` · 288,254 B | 420,932 | -92,613 | **+18.03%** |
| `IMG-04` | PNG `800×600` (Alpha) | 224,566 | `320×240` · 18,958 B | `800×600` · 69,188 B | `800×600` · 78,616 B | 166,762 | -57,804 | **+25.74%** |
| `IMG-05` | PNG `72×72` (Alpha) | 989 | `72×72` · 1,298 B | `72×72` · 1,440 B | `72×72` · 1,812 B | 4,550 | +3,561 | **-360.06%** |
| `IMG-06` | WebP `1280×793` | 220,834 | `320×198` · 15,710 B | `960×595` · 136,786 B | `1280×793` · 286,006 B | 438,502 | +217,668 | **-98.57%** |
| **Tổng 6 ảnh** | — | **10,543,561** | — | — | — | **3,245,382** | **-7,298,179** | **+69.22%** |

- **Baseline A (Original-only):** `10,543,561 B` (6 objects). **Baseline B (`image-webp-v1`):** `3,245,382 B` (18 objects). Lợi ích tiết kiệm tập trung chủ yếu ở `IMG-01` (ảnh gốc 8.88 MB). Ngược lại, `IMG-05` (`72×72`) và `IMG-06` (WebP tối ưu sẵn, `full.webp` Q90 phình lên `286,006 B > 220,834 B` nguồn) đều có `StorageSavingPercent` âm.

### 3. Deduplication & Corrupt Gate Results (`2E-B1`, Measured + Correctness, Scope `BENCH-20261215015847-d04f`)

| Metric | Upload lần 1 (`IMG-01`) | Upload trùng (`IMG-07`, đổi tên, cùng scope/profile) |
|---|---|---|
| Outcome | `PublishedNew` | `ReusedReady` |
| SQL `Resources` count (identity) | `1` | `1` (không tạo row mới) |
| SQL `Attachments` count | `1` | `2` (thêm 1 attachment mới trỏ cùng `ResourceId`) |
| SQL `ResourceObjects` count | `3` | `3` |
| Additional stored bytes | `1,516,458 B` | **`0 B`** |
| Additional `IImageProcessor` calls | `1` | **`0`** |
| Additional S3 `PUT` operations | `3` | **`0`** |
| `EndToEndElapsedMs` (ClamAV + SQL + S3) | `3,331.964 ms` | **`116.087 ms`** |
| **DedupSavedBytes** *(tách riêng, không cộng trùng compression)* | — | **`1,516,458 B`** (so với tạo bộ variants độc lập thứ 2) |

- **Corrupt Gate (`IMG-08`):** `Outcome = RejectedInvalidImage` (`Corrupt or truncated image payload (IncompleteInput)`), SQL `Resource.Status = Failed`, `0` attachments, `0` S3 `PUT`, workspace `uploads/` và `processing/` sạch hoàn toàn.
- **Exact-Inventory Cleanup (`cleanup-verification.json`):** Xóa đúng `18/18` S3 keys dưới `poc_lab/mxh/BENCH-20261215015847-d04f/`, verify `18/18` `HEAD == null`, xóa sạch SQL còn `0` `Resources` / `Attachments` / `ResourceObjects` / `ResourceJobs`.

### 4. Processing Resource Measurements (`2E-B2`, Measured)

#### Phase A: Processing-only (`SkiaImageProcessor.ProcessAsync`, 3 runs/ảnh, 10 ms sampling)

| ID | Raw Runs `ProcessingElapsedMs` (R1 / R2 / R3) | Median Elapsed (ms) | Median CPU Delta (ms) | Baseline WS (MB) | Max Observed Peak WS (MB) | Median Peak WS Delta (MB) | Peak Temp Disk (MB) | Median GC Alloc (KB, supplemental) |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| `IMG-01` | `781.86` / `729.98` / `945.65` | **781.86** | 1,171.88 | 49.98–50.98 | **170.07** | +117.89 | 9.91 | 1,606.99 |
| `IMG-02` | `618.58` / `611.57` / `622.10` | **618.58** | 953.13 | 44.59–51.25 | **92.24** | +46.57 | 1.34 | 774.05 |
| `IMG-03` | `292.50` / `293.49` / `293.30` | **293.30** | 484.38 | 42.67–44.45 | **66.26** | +23.26 | 0.89 | 466.83 |
| `IMG-04` | `216.95` / `204.51` / `209.74` | **209.74** | 343.75 | 42.24–42.70 | **57.98** | +14.30 | 0.37 | 213.95 |
| `IMG-05` | `9.48` / `8.90` / `10.34` | **9.48** | 62.50 | 42.79–42.97 | **44.22** | +1.25 | 0.005 | 40.97 |
| `IMG-06` | `390.61` / `386.81` / `275.22` | **386.81** | 593.75 | 42.98–44.05 | **62.71** | +18.69 | 0.63 | 493.13 |

#### Phase B: End-to-End Pipeline (`EndToEndElapsedMs` = Ingest + ClamAV thật + SQL + Skia + 3× S3 PUT + 3× S3 HEAD)

- `IMG-01`: `3,331.96 ms` | `IMG-02`: `974.38 ms` | `IMG-03`: `772.30 ms` | `IMG-04`: `530.23 ms` | `IMG-05`: `243.38 ms` | `IMG-06`: `662.50 ms` | `IMG-07` (Dedup): `116.09 ms`.

### 5. Delivery Evidence (`2E-B2` — Minimum UI `/ResourceLab`)

- **Observed from live browser (`http://localhost:5200/ResourceLab`):**
  - **Mobile viewport (`390×844`):** `sizes="(max-width: 768px) 320px, 960px"` → trình duyệt thực tế gửi request **`/variants/feed` (`960w`)** (6/7 request `HTTP 200`, 1 request lazy cuối đang `status 0` lúc snapshot) thay vì `thumbnail` (`320w`), cho thấy `devicePixelRatio > 1` đã khiến browser chọn `960w`.
  - **Desktop viewport (`1440×900` & default `862×818`):** ở Feed View, trình duyệt thực tế gửi request **`/variants/full` (`2560w`)** thay vì `feed` (`960w`) vì `960px * DPR > 960w`! Hệ quả: đối với `IMG-01`, Feed View trên Desktop vẫn tải `full.webp` (`1,368,332 B`) thay vì `feed.webp` (`134,332 B`), chỉ còn giảm `84.6%` so với source (`8,878,846 B`) thay vì `98.5%` nếu chọn đúng `feed`.
  - **Warm reload (`1440×900`):** `0` network request mới tới `/resourcelab/attachments/...` nhờ `Cache-Control: private, max-age=300`.
  - **Full View (`1440×900`):** `IMG-01` mở `/variants/full` trả `200`, title `full (2560×1586)`; `IMG-04` trả `200`, title `full (800×600)`.
- **NOT RUN (hạn chế kỹ thuật của webview tool):**
  - `webview_browser` không hỗ trợ `page.evaluate()` và không có API xóa HTTP cache giữa các lần tải. Do đó các chỉ số sau ở trạng thái **`NOT RUN`**: `window.devicePixelRatio` chính xác, `img.currentSrc` / `naturalWidth` qua DOM JS, `PerformanceResourceTiming` (`transferSize`, `encodedBodySize`, `durationMs`), và phép đo **Cold-cache isolated** ở `1440×900`.
  - **Hướng dẫn DevTools ngắn cho project owner để hoàn tất phần `NOT RUN`:** Mở Chrome/Edge DevTools (`F12`) → tab **Network** (tích `Disable cache` cho Cold run, bỏ tích cho Warm run) + filter `variants/` → mở `/ResourceLab` ở `390×844` và `1440×900` → ghi lại cột `Size` (`transferred`) & `Resource` và chạy `$x('#delivery-pane img').map(i => ({alt: i.alt, src: i.currentSrc, w: i.naturalWidth, dpr: devicePixelRatio}))` trong Console.

### 6. Visual Quality Review Status (`2E-B3`)

- **Trạng thái:** **`PENDING REVIEW`** *(chưa kiểm tra bằng mắt bởi project owner; không tự đánh dấu PASS)*.
- **Artifacts đã xuất:** `crm-community/benchmark-output/before-after/IMG-01..IMG-06/` (`source.*`, `thumbnail.webp`, `feed.webp`, `full.webp`) và trang đối chiếu trực quan `crm-community/benchmark-output/before-after/compare.html` (có nút `1:1 Native Pixels` và `Toggle Checkerboard Alpha`).

### 7. Findings, Limitations & Decision Gate Proposals

- **Điểm mạnh đã kiểm chứng:**
  - Giảm mạnh dung lượng ảnh chụp độ phân giải cao (`IMG-01`: `-82.92%`).
  - Dedup theo `OwnerModule + OwnerScope + SourceHash + ProfileId/Version` hoạt động chính xác (`0 B` lưu thêm, `0` re-encode, `0` S3 PUT, latency E2E giảm từ `3.33 s` xuống `116 ms`).
  - Corrupt gate & fail-closed ClamAV chặn sạch file lỗi trước khi chạm S3.
- **Điểm yếu & Giới hạn phát hiện từ số liệu:**
  1. **Storage phình ở ảnh nhỏ & ảnh đã tối ưu sẵn:** `IMG-05` (`72×72`) phình `+360.06%` (`989 B` → `4,550 B`) do sinh 3 bản trùng kích thước; `IMG-06` (WebP `1280×793`) phình `+98.57%` vì re-encode `full.webp` ở `Q90` lớn hơn nguồn (`286 KB` vs `221 KB`) và tạo thêm `feed` + `thumbnail`.
  2. **Delivery `srcset`/`sizes` trên màn hình HiDPI (DPR > 1):** `sizes="(max-width: 768px) 320px, 960px"` khiến Desktop DPR > 1 chọn `full.webp` (`2560w`) ngay trong Feed View thay vì `feed.webp` (`960w`), lãng phí ~10× băng thông ở `IMG-01` (`1.37 MB` vs `134 KB`).
  3. **Memory overhead ở `SkiaImageProcessor.ApplyOrientation` (Code inspection + WorkingSet observed):** `IMG-01` (`3470×2150`, ~7.46 MP) làm WorkingSet nhảy `+117.89 MB` (peak `170.07 MB`). Kiểm tra code cho thấy `ApplyOrientation` luôn cấp phát thêm một `SKBitmap` full-size thứ hai kể cả khi `origin == TopLeft` (trường hợp phổ biến nhất), chưa tính buffer encode.
  4. **Giới hạn dataset 2E:** Chưa có ảnh thật mang EXIF orientation != `TopLeft` (`IMG-02` không có tag) và chưa có screenshot text PNG thuần (`IMG-03` là JPEG).

#### Đề xuất cho Decision Gate (chưa áp dụng)

| Phương án | Problem (từ evidence) | Proposed Strategy | Expected Benefit | Trade-off |
|---|---|---|---|---|
| **P1: Smart Variant Gating** | `IMG-05` (+360%) và `IMG-06` (+98.6%) bị phình vì luôn sinh đủ 3 variants & re-encode `full` Q90 bất kể kích thước/dung lượng nguồn. | Nếu `sourceWidth <= FeedMaxWidth`, bỏ qua hoặc alias logic về ít variant hơn (không sinh bản trùng kích thước ở mọi tier); chỉ giữ `full.webp` khi nhỏ hơn nguồn hoặc cân nhắc hạ `FullQuality` từ `90` xuống `82–85`. | Triệt tiêu phình dung lượng ở icon/ảnh nhỏ (`IMG-05`) và giảm overhead `IMG-06`; giảm số S3 PUT/HEAD. | Tăng độ phức tạp ở delivery fallback (UI/API phải map role `full`/`feed` khi variant vật lý được gộp) và cần kiểm tra mắt chất lượng ở Q82–85. |
| **P2: Fix `ApplyOrientation` Fast-Path** | `IMG-01` tăng WorkingSet `+117.89 MB`; `ApplyOrientation` copy toàn bộ bitmap ngay cả khi `EncodedOrigin == TopLeft`. | Khi `origin == SKEncodedOrigin.TopLeft`, bỏ qua `ApplyOrientation`, encode trực tiếp từ `rawBitmap` (hoặc `SKCodec` scaled decode cho `thumbnail`/`feed`). | Giảm đáng kể peak native memory & CPU time trên phần lớn ảnh không xoay. | Không giải quyết peak memory cho ảnh thực sự cần xoay EXIF (`RightTop`, `BottomRight`, v.v.); vẫn cần benchmark lại sau khi sửa. |
| **P3: Tune Responsive `sizes` (hoặc thêm tier `1280w`/`1600w`)** | Trên Desktop DPR > 1, `sizes="960px"` khiến browser bỏ qua `960w` để tải `2560w` (`full.webp`) trong Feed View. | Điều chỉnh `sizes` theo kích thước card thực tế (ví dụ `420px` trên grid desktop 3 cột) hoặc bổ sung descriptor `1280w` / tách `full` khỏi `srcset` của Feed card (chỉ mở `full` ở Lightbox/Full View). | Feed View Desktop chỉ tải `feed.webp` (~134 KB thay vì 1.37 MB cho `IMG-01`). | Nếu grid card hiển thị lớn hơn hoặc zoom trên màn hình 2x–3x, ảnh `feed` `960w` có thể hơi mềm hơn `2560w`. |

---

## Pending Steps (`NOT RUN` / `PENDING`)

| ID | Nhóm | Trạng thái |
|---|---|---|
| `2E-B2` (DevTools subset) | `devicePixelRatio`, `PerformanceResourceTiming` `transferSize`, Cold-cache Desktop | **NOT RUN** *(chờ kiểm chứng bằng DevTools)* |
| `2E-B3` | Human Visual Quality Review (`before-after/compare.html`) | **PENDING REVIEW** |
| `2E-Gate` | Decision Gate chốt profile & đóng Slice 02 | **PENDING** *(chờ sau Visual Review)* |
