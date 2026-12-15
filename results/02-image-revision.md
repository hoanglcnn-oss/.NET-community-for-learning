# Slice 02 – Step 2F: Evidence-Driven Image Optimization Revision

- **Cập nhật:** 15/12/2026
- **Baseline:** Step `2E` tại commit `82c0ebd` (`results/02-image.md`, artifacts bảo toàn tại `benchmark-output/`)
- **Trạng thái tổng thể:** Đã hoàn thành `2F-A`, `2F-B` (local experiment), `2F-C` (Feed/Full separation), `2F-D` (comparative & objective quality). **Dừng tại Integration Decision Gate** — chưa đóng Slice 02, Human Visual Review giữ trạng thái **`PENDING`**.

> **Quy ước phân loại trong báo cáo:**
> - **Implemented:** thay đổi code/test đã commit vào repo.
> - **Measured:** số liệu đo trực tiếp trên phần cứng, Playwright browser, SQL Server, ClamAV và VNPT S3 thật.
> - **Estimated:** số liệu suy ra từ kế hoạch thực nghiệm local (ví dụ S3 PUT/HEAD dự kiến của Candidate B, chưa chạy lên S3).
> - **Proposed / Pending approval:** các phương án thiết kế (`DG-01C`, `DG-01D`, `ResourceObject.Width`/`Height`) chờ project owner duyệt.
> - **NOT RUN:** hạng mục chưa chạy (Human Visual Review trên toàn bộ bộ ảnh).

---

## 1. Step 2F-A: Orientation Fast-Path (`Implemented` + `Measured`)

- **Commit:** `b3048ac` (`perf(slice-02): add TopLeft orientation fast-path in SkiaImageProcessor (2F-A)`)
- **Thay đổi (`Implemented`):** Trong [SkiaImageProcessor.cs](file:///d:/lifetime/mxh%20cho%20crm/crm-community/src/CrmCommunity.Web/Services/Processing/SkiaImageProcessor.cs), khi `codec.EncodedOrigin == SKEncodedOrigin.TopLeft`, pipeline tái sử dụng trực tiếp `rawBitmap` thay vì gọi `ApplyOrientation(...)` cấp phát thêm một `SKBitmap` full-size thứ hai và vẽ lại qua `SKCanvas`. Quyền sở hữu `ownedOrientedBitmap` được tách riêng và giải phóng trong `finally` khi `origin != TopLeft`.
- **Regression Tests (`Implemented`, `63/63 Passed`, `16 Skipped [EnvFact]`):** [SkiaImageProcessorTests.cs](file:///d:/lifetime/mxh%20cho%20crm/crm-community/tests/CrmCommunity.Tests/SkiaImageProcessorTests.cs) giữ nguyên toàn bộ test cũ và bổ sung `ProcessAsync_TopLeftFastPath_ProducesDeterministicOutputsAndPreservesAlpha_2F_A` + `ProcessAsync_ExifMirroringTopRight_AppliesOrientationCorrectly_2F_A` (EXIF Orientation = 2).
- **Output Determinism (`Measured`):** Toàn bộ **18/18 output SHA-256** trong `benchmark-output/2f-candidate-a/storage-metrics.json` khớp từng bit với `2E` baseline (`10,543,561 B` → `3,245,382 B`, `69.22%` saving).

### So sánh Processing Phase A: `2E Baseline` vs `Candidate A (2F-A)` (`Measured`, 3 runs/ảnh, 10 ms sampling)

| ID | Elapsed Median (ms): `2E` → `2F-A` | CPU Median (ms): `2E` → `2F-A` | Max Observed Peak WS (MiB): `2E` → `2F-A` | Median Peak WS Delta (MiB): `2E` → `2F-A` | Peak Temp Disk (MB) |
|---|---:|---:|---:|---:|---:|
| `IMG-01` (`3470×2150`) | `781.86` → **`759.77`** | `1,171.88` → `1,171.88` | `170.07` → **`139.61`** (`-30.46`) | `+117.89` → **`+89.61`** (`-28.28`) | `9.91` (không đổi) |
| `IMG-02` (`1184×2560`) | `618.58` → `631.58` | `953.13` → `921.88` | `92.24` → **`79.46`** (`-12.78`) | `+46.57` → **`+34.68`** (`-11.89`) | `1.34` (không đổi) |
| `IMG-03` (`1367×1042`) | `293.30` → `293.64` | `484.38` → `500.00` | `66.26` → **`59.88`** (`-6.38`) | `+23.26` → **`+17.45`** (`-5.81`) | `0.89` (không đổi) |
| `IMG-04` (`800×600`) | `209.74` → `220.29` | `343.75` → `281.25` | `57.98` → `55.14` (`-2.84`) | `+14.30` → `+12.50` (`-1.80`) | `0.37` (không đổi) |
| `IMG-05` (`72×72`) | `9.48` → `6.37` | `62.50` → `31.25` | `44.23` → `43.38` (`-0.85`) | `+1.25` → `+1.28` (`+0.03`) | `0.005` (không đổi) |
| `IMG-06` (`1280×793`) | `386.81` → **`269.64`** | `593.75` → `406.25` | `62.71` → **`56.84`** (`-5.87`) | `+18.69` → **`+13.85`** (`-4.84`) | `0.63` (không đổi) |

- **Lưu ý trung thực về phép đo:** `ObservedPeakWorkingSet` đo toàn bộ .NET process ở nhịp `10 ms`, không phải RAM riêng của một bitmap. Giảm `-28.28 MiB` delta trên `IMG-01` khớp với việc loại bỏ `SKBitmap` RGBA8888 thứ hai (`3470 × 2150 × 4 ≈ 28.46 MiB`).

---

## 2. Step 2F-B: Adaptive Processing Local Experiment (`Implemented` trong benchmark tool + `Measured` / `Estimated`)

- **Commit:** `581ca38` (`feat(slice-02): add local adaptive image processing experiment runner (2F-B)`)
- **Phạm vi:** Triển khai thuần local tại [AdaptiveExperiment.cs](file:///d:/lifetime/mxh%20cho%20crm/crm-community/tools/ResourceLab.ImageBenchmark/AdaptiveExperiment.cs), **không sửa** pipeline chính, không đổi `ProfileId`, không đụng schema/DB. Artifacts tại `benchmark-output/2f-candidate-b/`.
- **Giới hạn width-only policy:** `IMG-02` (`1184×2560`, portrait) có `Width <= 2560` nên `full` giữ nguyên `1184×2560` (`PortraitWidthOnlyPolicyLimited = true`); chưa áp dụng max-height policy.

### Transient Processing Plan & Kết quả từng ảnh (`Measured` local, `Estimated` S3)

| ID | Source Bytes | Planned → Actual Physical | Logical Role Coverage | Metadata / Preserve Eligibility (`Local` vs `Prod-like`) | Output Selection & Actual Bytes | Saving (%) | Est. S3 PUT / HEAD *(Estimated)* |
|---|---:|---|---|---|---:|---:|---:|
| `IMG-01` | 8,878,846 | `3 → 3` | `thumbnail`, `feed`, `full` tách biệt | `NOT_APPLICABLE` (downscale cả 3 tier) | `ResizedVariant`: 13,794 / 134,332 / 1,368,332 = **1,516,458 B** | **+82.92%** | `3 / 3` |
| `IMG-02` | 704,781 | `3 → 3` | `thumbnail`, `feed`, `full` tách biệt | `NOT_ESTABLISHED_CONSERVATIVE_TRANSFORM` (JPEG JFIF `0xFFE0`, không preserve JPEG) | `ResizedVariant` (2) + `TransformedCanonical` (1): **698,178 B** | **+0.94%** | `3 / 3` |
| `IMG-03` | 513,545 | `3 → 3` | `thumbnail`, `feed`, `full` tách biệt | `NOT_ESTABLISHED_CONSERVATIVE_TRANSFORM` (JPEG JFIF `0xFFE0`) | `ResizedVariant` (2) + `TransformedCanonical` (1): **420,932 B** | **+18.03%** | `3 / 3` |
| `IMG-04` | 224,566 | **`2 → 2`** | `thumbnail` + **`feed+full` gộp** (`800×600`, Q90) | `LOCAL_ELIGIBLE_ONLY` (PNG chỉ có `IHDR, IDAT, IEND`; `ProductionLikeEligible=false` vì Phase A không chạy ClamAV) | `thumbnail.webp` (18,958) + `full.webp` (`TransformedCanonical` Q90: 78,616 < 224,566 nguồn) = **97,574 B** | **+56.55%** | `2 / 2` |
| `IMG-05` | 989 | **`1 → 1`** | **`thumbnail+feed+full` gộp** (`72×72`, Q90) | `LOCAL_ELIGIBLE_ONLY` (PNG chỉ có `IHDR, IDAT, IEND`; `ProductionLikeEligible=false`) | `full-preserved.png` (`SourcePreserved`: **989 B** vs 1,812 B WebP Q90) | **0.00%** *(hết phình +360%)* | `1 / 1` |
| `IMG-06` | 220,834 | `3 → 3` | `thumbnail`, `feed`, `full` tách biệt | `LOCAL_ELIGIBLE_ONLY` (WebP chỉ có `VP8 ` thuần; `ProductionLikeEligible=false`) | `thumbnail.webp` (15,710) + `feed.webp` (136,786) + `full-preserved.webp` (`SourcePreserved`: **220,834 B** vs 286,006 B Q90) = **373,330 B** | **-69.05%** *(giảm từ -98.57%)* | `3 / 3` |
| **Tổng** | **10,543,561** | **`15 → 15`** | **100% (18/18 logical roles verified)** | — | **3,107,461 B** *(giảm thêm 137,921 B so với 2E/2F-A)* | **+70.53%** | **`15 / 15`** *(Estimated)* |

---

## 3. Step 2F-C: Responsive Delivery Revision trên Fixed Strategy (`Implemented` + `Measured`)

- **Commit:** `9dafdf6` (`feat(slice-02): separate Feed and Full delivery on ResourceLab UI (2F-C)`)
- **Quyết định áp dụng (Option C2-2 Adjusted):** Không thêm C2-1 range-read/`IMemoryCache`, không sửa schema. Trong [Index.cshtml](file:///d:/lifetime/mxh%20cho%20crm/crm-community/src/CrmCommunity.Web/Views/ResourceLab/Index.cshtml), Feed View bỏ `srcset`/`sizes` có width descriptor giả định và render trực tiếp `src="@feedUrl"` (`loading="lazy"`); Full View giữ nguyên trên nút `<a href="@fullUrl">Full View</a>`. Responsive `thumbnail`/`feed` selection được ghi nhận là **`PARTIAL/DEFERRED`** cho tới khi có `Width`/`Height` ở Integration Gate.
- **Regression Tests (`Implemented`):** [ImageDeliveryAndUiTests.cs](file:///d:/lifetime/mxh%20cho%20crm/crm-community/tests/CrmCommunity.Tests/ImageDeliveryAndUiTests.cs) (`2/2 Passed` với `RUN_SQL_TESTS=1`).
- **Scope lab dùng cho Playwright (`Measured`):** `BENCH-2F-20261215-c2` (`ContextUnit=LAB00002`, 7 attachments gồm `IMG-01..06` + `IMG-07` dedup). Sau khi đo xong đã cleanup exact inventory (`18/18` S3 deleted + `HEAD == null`, `0` SQL rows còn lại tại `benchmark-output/2f-candidate-c/cleanup-verification.json`).

### So sánh Playwright Browser (`chromium-bundled`): `Baseline (2F-C1)` vs `Candidate C (2F-C3)` (`Measured`)

| Scenario (Viewport × DPR) | Baseline `currentSrc` / Requests (Cold) | Baseline Cold Transfer / Encoded (B) | Candidate C `currentSrc` / Requests (Cold) | Candidate C Cold Transfer / Encoded (B) | Delta Cold Transfer | Warm Reload (`ZeroTx` / Reqs) |
|---|---|---:|---|---:|---:|---|
| Mobile `390×844` @ `DPR=1` | `7× thumbnail` (`0` full) | 124,448 / 122,348 | `7× feed` (`0` full) | 811,054 / 808,954 | `+686,606 B` *(trade-off C2-2)* | `7/7` (`0 B` transfer) |
| Mobile `390×844` @ `DPR=2` | `7× feed` (`0` full) | 811,054 / 808,954 | `7× feed` (`0` full) | 811,054 / 808,954 | `0 B` | `7/7` (`0 B` transfer) |
| Desktop `1440×900` @ `DPR=1` | `7× feed` (`0` full) | 811,054 / 808,954 | `7× feed` (`0` full) | 811,054 / 808,954 | `0 B` | `7/7` (`0 B` transfer) |
| **Desktop `1440×900` @ `DPR=2`** | **`7× full` (lỗi tải Full ở Feed)** | **3,832,638 / 3,830,538** | **`7× feed` (`0` full)** | **811,054 / 808,954** | **`-3,021,584 B (-78.84%)`** | `7/7` (`0 B` transfer) |

- **Full View Check (`1440×900`, `DPR=1`, `Measured`):** Chỉ khi chủ động mở `/variants/full` mới tải `full.webp`: `IMG-01` (`2560×1586`, `1,368,632 B` transfer), `IMG-04` (`800×600`, `78,916 B` transfer), `HTTP 200`, `Cache-Control: private, max-age=300`.
- **HiDPI & Mobile Trade-off (`Measured`):** Tách Feed/Full triệt tiêu hoàn toàn việc tải nhầm `full.webp` trên Desktop HiDPI (`-78.84%` transfer), nhưng do tạm dùng trực tiếp `feed` thay vì `srcset`, Mobile `DPR=1` tải `811 KB` thay vì `124 KB` (`thumbnail`) — vấn đề này sẽ giải quyết triệt để khi duyệt lưu `Width`/`Height` để dựng lại `srcset` không có `full`.

---

## 4. Step 2F-D: Comparative Benchmark & Objective Quality (`Measured`)

### Tổng hợp so sánh 4 cấu hình (`Measured` trừ cột S3 của Candidate B là `Estimated`)

| Metric | Baseline (`2E`) | Candidate A (`2F-A`) | Candidate B (`2F-B` local) | Candidate C (`2F-C` Delivery) |
|---|---:|---:|---:|---:|
| Total Output Bytes (6 ảnh) | `3,245,382 B` | `3,245,382 B` (SHA-256 giống 100%) | **`3,107,461 B`** (`-4.25%` vs 2E) | Giữ fixed `3,245,382 B` |
| Overall Storage Saving vs Source | `69.22%` | `69.22%` | **`70.53%`** | `69.22%` |
| Physical Outputs / Est. S3 PUTs | `18` / `18` | `18` / `18` | **`15`** / `15` *(Estimated)* | `18` / `18` |
| `IMG-01` Max Peak WS (MiB) | `170.07 MiB` | **`139.61 MiB`** | `135.13 MiB` | — |
| `IMG-01` Elapsed Median (ms) | `781.86 ms` | `759.77 ms` | `983.98 ms` *(do scan metadata + preserve check)* | — |
| Desktop `DPR=2` Feed Transfer | `3,832,638 B` (`7× full`) | — | — | **`811,054 B`** (`7× feed`, `-78.84%`) |

### Objective Quality Assessment (`benchmark-output/2f-comparative/objective-quality.csv`, `Measured`)

- **Phương pháp & Giới hạn:** Resize nguồn về đúng kích thước candidate bằng `PIL.Image.Resampling.LANCZOS`. Với ảnh alpha (`IMG-04`, `IMG-05`), composite nhất quán trên cả nền trắng (`#FFFFFF`) và nền đen (`#000000`), kèm `AlphaMAE`. **Lưu ý SSIM:** dùng cài đặt Wang et al. (2004) cửa sổ Gaussian `11×11`, `sigma=1.5`, `K1=0.01`, `K2=0.03`, `L=255` bằng NumPy (`numpy_wang2004_unverified_against_skimage`) — **không tuyên bố tương đương `scikit-image`**.

| ID | Variant (`Baseline / Cand A`) | PSNR (dB) | SSIM (NumPy Wang04) | Candidate B điểm khác biệt |
|---|---|---:|---:|---|
| `IMG-01` | `thumb` / `feed` / `full` | 28.06 / 29.97 / 32.17 | 0.842 / 0.855 / 0.896 | Giống hệt Baseline |
| `IMG-02` | `thumb` / `feed` / `full` | 28.72 / 34.73 / 39.63 | 0.913 / 0.951 / 0.976 | Giống hệt Baseline |
| `IMG-03` | `thumb` / `feed` / `full` | 27.06 / 29.99 / 35.62 | 0.901 / 0.947 / 0.975 | Giống hệt Baseline |
| `IMG-04` (Alpha) | `thumb` / `feed` / `full` | 35.99 / 42.89 / 45.34 (`AlphaMAE=0` ở feed/full) | 0.968 / 0.986 / 0.992 | Gộp `feed+full` dùng `full.webp` (`PSNR 45.34`, `SSIM 0.992`) |
| `IMG-05` (Alpha) | `thumb` / `feed` / `full` | 25.69 / 26.03 / 26.20 | 0.929 / 0.932 / 0.942 | **`full-preserved.png`: `PSNR = Exact`, `SSIM = 1.0`, `AlphaMAE = 0.0`** |
| `IMG-06` | `thumb` / `feed` / `full` | 29.42 / 32.56 / 39.33 | 0.876 / 0.924 / 0.983 | **`full-preserved.webp`: `PSNR = Exact`, `SSIM = 1.0`** |

- **Human Visual Review:** **`PENDING`** *(so sánh trực quan giữa `benchmark-output/before-after/compare.html`, `benchmark-output/2f-candidate-b/before-after/compare.html` và diff maps tại `benchmark-output/2f-comparative/diffs/`)*.

---

## 5. Integration Design Proposal — Decision Gate (`Proposed` / `Pending approval`)

Dựa trên kiểm tra [ResourceObject.cs](file:///d:/lifetime/mxh%20cho%20crm/crm-community/src/CrmCommunity.Web/Data/ResourceLab/Entities/ResourceObject.cs), [ResourceRegistryService.cs](file:///d:/lifetime/mxh%20cho%20crm/crm-community/src/CrmCommunity.Web/Services/Registry/ResourceRegistryService.cs) và [ImageDeliveryService.cs](file:///d:/lifetime/mxh%20cho%20crm/crm-community/src/CrmCommunity.Web/Services/Delivery/ImageDeliveryService.cs):

### 1) `DG-01C`: Tích hợp Role Coverage cho Adaptive Variants
- **Option C1 (Khuyến nghị — Explicit Role Coverage trong `ResourceObject`):** Thêm cột hoặc bảng mapping (`CoveredRoles` / `CanonicalRole`) hoặc giữ 1 bảng mapping `ResourceObjectRoleMappings (ResourceId, LogicalRole -> ResourceObjectId)`.
  - *Ưu điểm:* `MarkReadyAsync` kiểm tra chính xác mọi logical role (`thumbnail`, `feed`, `full`) đều có object `Verified`; Delivery `ResolveAuthorizedObjectAsync` query trực tiếp theo logical role không cần đoán fallback; Cleanup/GC theo `ResourceObjects` vẫn giữ nguyên invariant xóa sạch vật lý 1 lần.
  - *Trade-off:* Cần 1 EF Core migration cho `ResourceLabDbContext`.
- **Option C2 (Deterministic Resolver không đổi schema):** `ResourceObjects` chỉ lưu canonical physical roles (ví dụ `thumbnail`, `full`), `ImageDeliveryService.ResolveAuthorizedObjectAsync` fallback `feed -> full`, `thumbnail -> feed -> full`.
  - *Ưu điểm:* Không đổi schema.
  - *Nhược điểm:* `MarkReadyAsync(expectedRequiredCount)` trở nên yếu hơn (không phân biệt thiếu `feed` thật do lỗi upload vs chủ ý gộp `feed+full`), dễ che giấu lỗi partial upload nếu không tính đúng `expectedRequiredCount` từ plan.

### 2) Persistence cho `ResourceObject.Width` & `ResourceObject.Height` (`Pending approval`)
- **Vấn đề:** Bảng `ResourceObjects` chưa lưu `Width`/`Height`, khiến UI không thể xuất intrinsic `srcset` descriptors chuẩn xác (`PARTIAL/DEFERRED` ở `2F-C2`).
- **Đề xuất:** Thêm `int Width` và `int Height` vào `ResourceObject` (và `ExpectedResourceObject` / `MarkObjectStoredAsync`), gộp chung một migration nếu duyệt `DG-01C`. Khi đó Feed View có thể dựng lại `srcset` chỉ gồm `{thumbnail, feed}` với intrinsic width thật, bỏ `full` khỏi Feed, phục hồi tiết kiệm trên Mobile `DPR=1` (`124 KB` vs `811 KB`).

### 3) `DG-01D`: Tách `ProfileId` / `ProfileVersion` giữa Fixed và Adaptive (`Pending approval`)
- **Đề xuất:** Giữ nguyên `image-webp-v1` (v1) cho fixed strategy; gán `ProfileId = "image-adaptive-v1"`, `ProfileVersion = "1"` (hoặc `"image-webp-v2"` khi kích hoạt adaptive) trong `ImageProcessingOptions`.
- **Lý do an toàn:** Filtered unique index `UX_Resources_ActiveIdentity` khóa theo `(OwnerModule, OwnerScope, ResourceType, SourceHash, ProfileId, ProfileVersion)` — tách `ProfileId` đảm bảo tài nguyên cũ tạo bởi fixed profile không bị va chạm hoặc tái sử dụng nhầm khi chuyển sang adaptive (và ngược lại), giữ dedup cô lập hoàn toàn theo từng strategy.

---

## 6. Reproduce Commands & Commits

- **Commits (`master`):**
  - `b3048ac`: `2F-A` Orientation Fast-Path
  - `581ca38`: `2F-B` Local Adaptive Processing Experiment
  - `9dafdf6`: `2F-C` Responsive Delivery Revision (Feed/Full Separation)
  - *(Commit báo cáo `2F-D` xem `git log -n 1`)*
- **Lệnh reproduce:**
  - `dotnet test CrmCommunity.sln --configuration Release`
  - `dotnet run --project tools/ResourceLab.ImageBenchmark --configuration Release -- --phase a --runs 3 --sampling-ms 10 --output-dir benchmark-output/2f-candidate-a`
  - `dotnet run --project tools/ResourceLab.ImageBenchmark --configuration Release -- --phase 2fb --runs 3 --sampling-ms 10 --output-dir benchmark-output/2f-candidate-b`
  - `python tools/ResourceLab.ImageBenchmark/scripts/delivery_browser_bench.py --base-url http://localhost:5200 --output benchmark-output/2f-candidate-c/delivery-browser-candidate-c.json`
  - `python tools/ResourceLab.ImageBenchmark/scripts/objective_quality.py`
