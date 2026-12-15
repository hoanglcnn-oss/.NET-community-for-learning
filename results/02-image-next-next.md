# Slice 02 – Step 2G: Adaptive Pipeline Integration & Final Validation

- **Cập nhật:** 15/12/2026
- **Baseline:** Step `2E` (`82c0ebd`), Step `2F` (`6d305dc`, artifacts tại `benchmark-output/` được bảo toàn)
- **Trạng thái tổng thể:** **Slice 02 Technical Implementation: `COMPLETED`** | **Default PoC Profile: `Adaptive` (`image-adaptive-v1`)** | **Contextual Human Review: `DEFERRED TO DEMO`** | **Business Quality Acceptance: `PENDING`**.

> **Phân loại bằng chứng:**
> - **Implemented:** thay đổi source code, migration, tests và benchmark tooling đã commit.
> - **Measured:** số liệu đo trực tiếp trên SQL Server, ClamAV, VNPT S3, Playwright browser và offline processor/quality script.
> - **Estimated:** hạng mục suy diễn từ phép đo gián tiếp (nếu có).
> - **Limitations / NOT RUN:** các giới hạn phép đo hoặc hạng mục chờ (Human Visual Review).
> - **Pending approval:** quyết định Final Decision Gate chờ project owner.

---

## 1. Những thay đổi đã triển khai (`Implemented`)

| Nhóm | Commit | Thay đổi chính |
|---|---|---|
| `2G-A` Persistence & Profile Identity | `c89fadd` | Thêm `ImageRoleFlags` (`None=0, Thumbnail=1, Feed=2, Full=4`) trong `src/CrmCommunity.Web/Data/ResourceLab/Entities/ResourceLabEnums.cs`; thêm 3 cột nullable `ImageRoles`, `Width`, `Height` vào `ResourceObject` và 1 migration giới hạn `AddResourceObjectImageRoleCoverageAndDimensions` trên `ResourceLabDbContext` (giữ nguyên mô hình 4 bảng); thêm `ImageProcessingStrategy` (`Fixed` = `image-webp-v1` mặc định, `Adaptive` = `image-adaptive-v1`) trong `src/CrmCommunity.Web/Options/ImageProcessingOptions.cs`. |
| `2G-B` Integrated Adaptive Processor | `806bff1` | Tạo `src/CrmCommunity.Web/Services/Processing/ConservativePreserveInspector.cs` (kiểm tra strict chunk allowlist, IEEE CRC-32 cho PNG, RIFF/VP8X flags cho WebP, 0 trailing bytes, single-frame; JPEG luôn conservative transform); mở rộng `IImageProcessor.cs` và `SkiaImageProcessor.cs` với `BuildPlan`, reuse `TopLeft` fast-path + fix disposal `ownedOrientedBitmap` quanh `Directory.CreateDirectory`, encode comparison giữ nguyên source khi đủ điều kiện và WebP không nhỏ hơn. |
| `2G-C` Registry & Upload Pipeline | `493954c` | Mở rộng `ResourceRegistryService.cs` lưu `ImageRoles`, `Width`, `Height` và siết `MarkReadyAsync` kiểm tra disjoint partition `Thumbnail\|Feed\|Full`, không trùng/thiếu/invalid flags, `Width > 0 && Height > 0` (giữ legacy Fixed fallback); `ImageUploadPipelineService.cs` resolve strategy theo `ProfileId`, ghi exact physical expected inventory trước S3 `PUT`, upload mỗi physical object đúng 1 lần. |
| `2G-D` Responsive Delivery & Browser Script | `081b3fd` | `ImageDeliveryService.cs` resolve logical role theo `ImageRoles` (hoặc legacy `Role` cho Fixed cũ, không fallback suy đoán cho Adaptive); `ResourceLabController.cs` hỗ trợ optional `profileId` form field; `Views/ResourceLab/Index.cshtml` dựng Feed `srcset` chỉ từ `Thumbnail` & `Feed` với intrinsic `Width` thật, loại bỏ duplicate physical objects & duplicate descriptors, tuyệt đối không đưa `Full`-only vào Feed `srcset`; nâng cấp `tools/ResourceLab.ImageBenchmark/scripts/delivery_browser_bench.py` (`--mode smoke|full`, `--expected-attachments`, `domcontentloaded`, granular timing). |
| `2G-E` Final Validation & Report | *(commit báo cáo)* | Thêm `--profile fixed|adaptive` vào `tools/ResourceLab.ImageBenchmark/Program.cs`, fix `CountingImageProcessor` forward 4-param overload, thêm `--mode 2g` vào `tools/ResourceLab.ImageBenchmark/scripts/objective_quality.py`, xuất bộ đo `benchmark-output/2g-final/`. |

---

## 2. Full Regression Verification (`2G-E1`, `Measured`)

Chạy một lần sau khi hoàn tất `2G-A..2G-D` với đầy đủ services Docker (`ResourceLabDb` SQL Server 2022, `clamav/clamav:stable` `127.0.0.1:3310`) và VNPT S3 (`poc_lab/`):

```powershell
$env:RUN_SQL_TESTS='1'; $env:RUN_CLAMAV_TESTS='1'; $env:RUN_S3_E2E_TESTS='1'
dotnet test CrmCommunity.sln --configuration Release --no-build --verbosity minimal
```

- **Kết quả (`Measured`):** **`Passed: 87, Failed: 0, Skipped: 0, Total: 87`** (`0` build warnings).
- Bao gồm: `ResourceLabModelTests`, `SkiaImageProcessorTests` (11 tests gồm `2G-B`), `ImageAdaptiveIntegrationTests` (3 SQL integration tests: 1/2/3 physical slots, invalid/overlapping/incomplete coverage rejection, legacy Fixed compatibility, dedup + Fixed/Adaptive isolation + concurrency), `ImageDeliveryAndUiTests` (3 tests gồm `2G-D`), `ImageUploadPipelineTests` (bao gồm `2B-I1` real VNPT S3), `ClamAvRuntimeIntegrationTests` (2 tests real `clamd`), `PipelineHardeningTests` (2 tests), `ImageDedupConcurrencySecurityTests` (4 tests).

---

## 3. Final Comparative Benchmark: Fixed vs Integrated Adaptive (`2G-E2`, `Measured`)

Chạy thống nhất trong một session dưới `benchmark-output/2g-final/` (tách biệt Processing-only Phase A và E2E Phase B; không ghi đè artifacts `2E`/`2F`).

### A. Storage, Physical Objects & Processing-Only (`Phase A`, 3 runs/ảnh, 10 ms sampling)

| ID | Source (B) | Fixed `image-webp-v1` (Objects / Bytes / Saving) | Integrated Adaptive `image-adaptive-v1` (Objects / Bytes / Saving) | Adaptive Elapsed / Peak WS | Fixed Elapsed / Peak WS |
|---|---:|---|---|---:|---:|
| `IMG-01` (`3470×2150`) | 8,878,846 | `3` / `1,516,458 B` (`+82.92%`) | `3` / `1,516,458 B` (`+82.92%`) | `768.02 ms` / `141.50 MiB` | `790.99 ms` / `141.01 MiB` |
| `IMG-02` (`1184×2560`) | 704,781 | `3` / `698,178 B` (`+0.94%`) | `3` / `698,178 B` (`+0.94%`) | `510.40 ms` / `80.98 MiB` | `501.32 ms` / `80.82 MiB` |
| `IMG-03` (`1367×1042`) | 513,545 | `3` / `420,932 B` (`+18.03%`) | `3` / `420,932 B` (`+18.03%`) | `249.13 ms` / `60.12 MiB` | `250.08 ms` / `60.86 MiB` |
| `IMG-04` (`800×600` PNG) | 224,566 | `3` / `166,762 B` (`+25.74%`) | **`2` / `97,574 B` (`+56.55%`)** | **`111.74 ms`** / `56.46 MiB` | `192.17 ms` / `54.24 MiB` |
| `IMG-05` (`72×72` PNG) | 989 | `3` / `4,550 B` (`-360.06%`) | **`1` / `989 B` (`0.00%`, Preserved PNG)** | `6.46 ms` / `44.03 MiB` | `6.77 ms` / `44.00 MiB` |
| `IMG-06` (`1280×793` WebP) | 220,834 | `3` / `438,502 B` (`-98.57%`) | **`3` / `373,330 B` (`-69.05%`, Preserved full WebP)** | `233.39 ms` / `58.37 MiB` | `217.64 ms` / `58.33 MiB` |
| **Tổng 6 ảnh** | **10,543,561** | **`18` objects / `3,245,382 B` (`+69.22%`)** | **`15` objects / `3,107,461 B` (`+70.53%`)** | — | — |

- **Đối chiếu với `2F-B` local experiment:** Kết quả Integrated Adaptive khớp **100%** với `2F-B` local (`15` physical objects, `3,107,461 B`). Với `IMG-05` và `IMG-06`, `ConservativePreserveInspector` xác nhận container PNG/WebP sạch (không metadata/trailing/bad CRC) và thực hiện encode comparison (2 encode bị loại bỏ để giữ source gốc: `DiscardedEncodeCandidates=2`, `PreservedOutputCount=2`).

### B. E2E Pipeline (ClamAV thật + SQL Server + VNPT S3, `Measured`)

- **Fixed (`BENCH-2G-20261215-fixed`):** `18` S3 `PUT`, `18` S3 `HEAD`, tất cả `PublishedNew`. `IMG-07` dedup `ReusedReady` (`112.90 ms`, `0` PUT, tiết kiệm `1,516,458 B`). `IMG-08` corrupt `RejectedInvalidImage` (`0` PUT, SQL `Failed`).
- **Adaptive (`BENCH-2G-20261215-adaptive`):** **`15` S3 `PUT`**, **`15` S3 `HEAD`**, tất cả `PublishedNew`. Cụ thể `IMG-04` (`2` PUTs, `290.15 ms` vs `380.51 ms` Fixed), `IMG-05` (`1` PUT, `139.25 ms` vs `221.59 ms` Fixed), `IMG-01` (`3` PUTs, `2,442.85 ms` vs `2,184.11 ms` Fixed). `IMG-07` dedup `ReusedReady` (`137.05 ms`, `0` PUT, tiết kiệm `1,516,458 B`). `IMG-08` corrupt `RejectedInvalidImage` (`0` PUT, SQL `Failed`).
- **Exact Cleanup (`Measured`):** Cả `BENCH-2G-20261215-fixed` (`18/18` deleted + `HEAD == null`, `0` SQL rows) và `BENCH-2G-20261215-adaptive` (`15/15` deleted + `HEAD == null`, `0` SQL rows) đều đạt `AllVerified = true`.

---

## 4. Browser Full Mode Delivery Benchmark (`2G-E3`, `Measured`)

Chạy `delivery_browser_bench.py --mode full --expected-attachments <7-ids>` bằng `chromium-bundled` đối với 7 attachments riêng của từng scope (`IMG-01..06` + `IMG-07` dedup):

| Scenario (Viewport × DPR) | Fixed `Reqs (T/F/Full)` | Fixed Cold Transfer / Encoded (B) | Adaptive `Reqs (T/F/Full)` | Adaptive Cold Transfer / Encoded (B) | Warm Reload (`ZeroTx`) |
|---|---|---:|---|---:|---|
| Mobile `390×844` @ `DPR=1` | `0 / 7 / 0` (`feed`) | `811,054` / `808,954` | `0 / 7 / 0` (`feed`) | `820,031` / `817,931` | `7/7` (`0 B`) |
| Mobile `390×844` @ `DPR=2` | `0 / 7 / 0` (`feed`) | `811,054` / `808,954` | `0 / 7 / 0` (`feed`) | `820,031` / `817,931` | `7/7` (`0 B`) |
| Desktop `1440×900` @ `DPR=1` | `0 / 7 / 0` (`feed`) | `811,054` / `808,954` | `0 / 7 / 0` (`feed`) | `820,031` / `817,931` | `7/7` (`0 B`) |
| Desktop `1440×900` @ `DPR=2` | `0 / 7 / 0` (`feed`) | `811,054` / `808,954` | `0 / 7 / 0` (`feed`) | `820,031` / `817,931` | `7/7` (`0 B`) |

- **Đánh giá chọn variant trên Mobile `DPR=1`:** Ở `390×844`, card render thực tế `clientWidth = 367 px` (`sizes="calc(100vw - 32px)"`). Vì `367 px > 320w`, trình duyệt chủ động chọn `960w` (`feed`) thay vì upscale `320w` — đây là lựa chọn đúng chuẩn `srcset` để giữ độ nét chứ không phải lỗi.
- **Tách Feed/Full triệt để:** `0` request `/variants/full` trong Feed View trên cả 4 kịch bản (`Fixed` và `Adaptive`). Ở Adaptive, chênh lệch `+8,977 B` ở Feed so với Fixed đến từ việc `IMG-04` gộp `feed+full` dùng chung bản `Q90` (`78,616 B` vs `69,188 B` `Q80` ở Fixed) và `IMG-05` dùng `full.png` (`989 B` vs `1,440 B`).
- **Full View (`1440×900`, `DPR=1`, `Measured`):** Adaptive mở `IMG-05` trả `image/png` (`989 B` encoded / `1,289 B` transfer), `IMG-04` trả `image/webp` (`78,616 B`), `IMG-01` trả `image/webp` (`1,368,332 B`), tất cả `HTTP 200`, `Cache-Control: private, max-age=300`.
- **Timing breakdown (`delivery-full.json`):** `browserLaunchMs = 74.17–84.41 ms`, `loginMs = 229–281 ms` (lần đầu `973 ms`), `navigationMs = 47–76 ms` (lần đầu `261 ms`), `lazyLoadMs = 637–668 ms`, `fullViewMs = 1,352–1,616 ms`.

---

## 5. Objective Quality (`2G-E4`, `Measured`)

Chạy `python tools/ResourceLab.ImageBenchmark/scripts/objective_quality.py --mode 2g` vào `benchmark-output/2g-final/objective-quality/`:
- **Phương pháp:** Resize source bằng `PIL.Image.Resampling.LANCZOS`, alpha composite trên `#FFFFFF` & `#000000`, SSIM Wang et al. (2004) bằng NumPy (`numpy_wang2004_unverified_against_skimage`).
- **Kết quả:**
  - `IMG-01..03`: `Fixed_2G` và `Adaptive_2G` giống nhau hoàn toàn (`PSNR 28.06–39.63 dB`, `SSIM 0.842–0.976`).
  - `IMG-04` (`feed+full` dùng bản `Q90`): `PSNR 45.338 dB`, `SSIM 0.99151` (trắng) / `0.99431` (đen), `AlphaMAE = 0.0`.
  - `IMG-05` (`full.png` preserved): `PSNR = Exact`, `SSIM = 1.0`, `AlphaMAE = 0.0`, SHA-256 trùng 100% nguồn.
  - `IMG-06` (`full.webp` preserved): `PSNR = Exact`, `SSIM = 1.0`, SHA-256 trùng 100% nguồn.
- **Human Visual Review:** **`PENDING`** (chưa được project owner đánh giá).

---

## 6. Final Decision Gate & Technical Closure (`Implemented` / `Closed for PoC`)

| Hạng mục | Final Status |
|---|---|
| Slice 02 Technical Implementation | **COMPLETED** |
| Technical Validation | **ACCEPTED FOR POC** |
| Default PoC Profile | **Adaptive (`image-adaptive-v1`)** |
| Contextual Human Review | **DEFERRED TO DEMO** |
| Business Quality Acceptance | **PENDING** |
| Production Readiness | **NOT ASSESSED** |

### Kết luận chính của Slice 02
- **Chuyển dịch kiến trúc:** Từ Fixed Processing (`image-webp-v1`) sang Adaptive Resource Optimization (`image-adaptive-v1`), vẫn giữ nguyên `image-webp-v1` để tương thích ngược, đối chiếu và rollback.
- **Conditional variant generation & conservative preservation:** Giảm số physical objects từ **`18 → 15`** (`-16.67%`) và tăng tổng storage saving từ **`69.22% → 70.53%`** trên dataset thực nghiệm (`3,245,382 B → 3,107,461 B`).
- **Orientation fast-path (`2F-A`):** Giảm đáng kể native memory allocation không cần thiết khi `EncodedOrigin == TopLeft` (`IMG-01` Peak WS `170.07 → 139.61 MiB`, giữ nguyên 100% output hashes).
- **Logical role coverage & responsive delivery (`2G-A/C/D`):** Bổ sung `ImageRoleFlags` + `Width`/`Height` trên `ResourceObject`, tách triệt để Feed/Full (`0` Full-only requests trong Feed View) và dựng `srcset` theo intrinsic dimensions thật.
- **Trade-offs đã ghi nhận:** Encode comparison vẫn tốn compute cho canonical slot; `IMG-04` dùng chung `Q90` cho Feed tăng ~9.4 KB/Feed nhưng giảm 1 S3 object; `IMG-06` đã tối ưu sẵn vẫn phát sinh thêm `thumbnail` + `feed` để phục vụ delivery.
- **Future Optimization (không phải blocker Slice 02):** *Benefit-driven Variant Generation* và *Direct Preserve zero-encoding*.

### Demo Preparation & Contextual Human Review (`DEFERRED TO DEMO`)
- Demo Preparation cần minh họa 3 trường hợp đại diện:
  1. **`IMG-01`:** Large image optimization (`8.88 MB → 1.52 MB`, `+82.92%`).
  2. **`IMG-05`:** Small image preservation (`72×72` PNG `989 B`, `1` object, `0%` overhead).
  3. **`IMG-06`:** Already-optimized WebP — minh họa Storage vs Delivery trade-off (`full` preserved `220.8 KB`, tổng `373.3 KB`).
- Contextual Human Review sẽ đánh giá chất lượng ảnh theo mục đích sử dụng thực tế: **Thumbnail**, **Feed** và **Full View** *(không tự đánh dấu PASS trước khi thực hiện)*.

---

## 7. Reproduce Commands

- Full regression: `$env:RUN_SQL_TESTS='1'; $env:RUN_CLAMAV_TESTS='1'; $env:RUN_S3_E2E_TESTS='1'; dotnet test CrmCommunity.sln --configuration Release`
- Phase A (Fixed vs Adaptive): `dotnet run --project tools/ResourceLab.ImageBenchmark --configuration Release -- --phase a --profile adaptive --runs 3 --sampling-ms 10 --output-dir benchmark-output/2g-final/adaptive-phase-a`
- Browser Full Mode: `python tools/ResourceLab.ImageBenchmark/scripts/delivery_browser_bench.py --base-url http://localhost:5200 --mode full --expected-attachments <ids> --output benchmark-output/2g-final/adaptive-e2e/delivery-full.json`
- Objective quality: `python tools/ResourceLab.ImageBenchmark/scripts/objective_quality.py --mode 2g`
