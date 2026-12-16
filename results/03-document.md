# Slice 03 – Document Benchmark, Integrity & Decision Report

- **Date:** 2026-12-16
- **Baseline Commit:** `3cc72cc` (Step 3C Review Gate Closure, pushed to `origin/master`)
- **Tooling:** `tools/ResourceLab.DocumentBenchmark` + `tools/ResourceLab.DocumentBenchmark/scripts/document_integrity.py`
- **Status:** **ACCEPTED FOR POC — SLICE 03 CLOSED** (Human Visual Review: `PASS — Visual Spot-Check on Representative Pages`)

---

## 1. Environment, Methodology & Measurement Limitations

### 1.1 Environment (Observed)
- **OS:** Windows (`net10.0`, `.NET SDK 10.0.404`)
- **CPU / RAM:** `13th Gen Intel(R) Core(TM) i5-13500HX` | `31.73 GB` RAM
- **PDF Toolchain:** `qpdf 12.4.3` (`C:\Program Files\qpdf\bin\qpdf.exe`), `Ghostscript 10.08.1` (`C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe`)
- **Offline Integrity Tools:** `pypdf 6.20.1`, `pyHanko` (signature validation), `Pillow 12.1.1`, `NumPy 2.4.2`
- **Services (Phase B):** SQL Server 2022 (`localhost,14333`, `ResourceLabDb`), ClamAV (`127.0.0.1:3310`), VNPT S3 (`https://vnpt-s3.gdata.com.vn`, bucket `dofa`, prefix `poc_lab/mxh/DOC-3D-b4e467d2/`)

### 1.2 Methodology
- **Phase A (Processing-only, offline):** Chạy tuần tự 6 PDF hợp lệ qua cả 3 policies (`Preserve`, `Lossless`, `Balanced`): 1 warm-up (không ghi nhận) + 3 measured runs/file/policy (54 measured runs). Đo tách biệt `InspectAsync` (`InspectElapsedMs`) và `ProcessAsync` (`ProcessElapsedMs`), CPU delta của host process, sampled child process (`qpdf`/`gswin64c`) WorkingSet mỗi 25 ms, và sampled temp workspace bytes mỗi 25 ms.
- **Expected Rejections:** Chạy 5 fixture từ chối (`doc03.pdf` exit code 3, corrupt, encrypted, unsafe action `/Launch` trong `/Next`, embedded file) qua `InspectAsync`.
- **Phase B (Real E2E):** Chạy profile mặc định hiện tại (`doc-pdf-lossless-v1`) qua `DocumentUploadPipelineService` với SQL Server thật, ClamAV thật và VNPT S3 thật trên `doc01.pdf`, `doc02.pdf`, `doc05.pdf`, duplicate `doc01-dup.pdf`, kèm 1 Range smoke test trên `doc02.pdf` và exact inventory cleanup.

### 1.3 Measurement Limitations
- **Không suy diễn `ProcessMs - InspectMs` thành optimization time thuần:** `ProcessAsync` bao gồm cả bước inspect lại nội bộ (theo contract 3A hiện tại), I/O copy/hash, và validation hậu tối ưu (`qpdf --check`/`--json` + page geometry).
- **Sampled RAM & Temp Disk:** `SampledChildPeakWorkingSetMiB` và `SampledPeakTempBytes` được lấy mẫu ở chu kỳ 25 ms, không phải OS job-object hard limit; các spike ngắn hơn 25 ms có thể không bị bắt.
- **Tỷ trọng `doc02.pdf`:** `doc02.pdf` (scanned 20.57 MB) chiếm **91.75%** tổng dung lượng nguồn dataset (`21,567,574 / 23,507,052 B`). **Không suy rộng** % tiết kiệm dung lượng của dataset này thành tiết kiệm cho production workload thực tế.
- **SSIM/PSNR:** Chỉ là supplementary metric dùng Wang et al. (2004) NumPy SSIM (chưa cross-validate với `scikit-image`).

---

## 2. Phase A – Storage Efficiency & Policy Outcomes

### 2.1 Per-File & Requested vs Actual Outcome (Measured)

| File | Category | Pages | Source (B) | Policy | Actual Outcome | Canonical (B) | Delta (B) | Saving % | Subprocess? |
|---|---|---:|---:|---|---|---:|---:|---:|---|
| `doc01.pdf` | Ordinary | 13 | 411,725 | Preserve | `ExplicitPreserve` | 411,725 | 0 | 0.00% | No |
| `doc01.pdf` | Ordinary | 13 | 411,725 | Lossless | `Optimized` | 379,781 | -31,944 | **7.76%** | Yes |
| `doc01.pdf` | Ordinary | 13 | 411,725 | Balanced | `Optimized` | 185,393 | -226,332 | **54.97%** | Yes |
| `doc02.pdf` | Scanned | 20 | 21,567,574 | Preserve | `ExplicitPreserve` | 21,567,574 | 0 | 0.00% | No |
| `doc02.pdf` | Scanned | 20 | 21,567,574 | Lossless | `Optimized` | 21,544,658 | -22,916 | **0.11%** | Yes |
| `doc02.pdf` | Scanned | 20 | 21,567,574 | Balanced | `Optimized` | 12,454,399 | -9,113,175 | **42.25%** | Yes |
| `doc03-valid.pdf` | Mixed | 3 | 148,058 | Preserve | `ExplicitPreserve` | 148,058 | 0 | 0.00% | No |
| `doc03-valid.pdf` | Mixed | 3 | 148,058 | Lossless | `Optimized` | 147,472 | -586 | **0.40%** | Yes |
| `doc03-valid.pdf` | Mixed | 3 | 148,058 | Balanced | `FallbackToPreserve` | 148,058 | 0 | **0.00%** | Yes |
| `doc04.pdf` | Ordinary | 8 | 700,799 | Preserve | `ExplicitPreserve` | 700,799 | 0 | 0.00% | No |
| `doc04.pdf` | Ordinary | 8 | 700,799 | Lossless | `Optimized` | 637,145 | -63,654 | **9.08%** | Yes |
| `doc04.pdf` | Ordinary | 8 | 700,799 | Balanced | `Optimized` | 462,273 | -238,526 | **34.04%** | Yes |
| `doc05.pdf` | Signed | 13 | 488,143 | Preserve | `ExplicitPreserve` | 488,143 | 0 | 0.00% | No |
| `doc05.pdf` | Signed | 13 | 488,143 | Lossless | `MandatoryPreserve` | 488,143 | 0 | 0.00% | No |
| `doc05.pdf` | Signed | 13 | 488,143 | Balanced | `MandatoryPreserve` | 488,143 | 0 | 0.00% | No |
| `ex-01.pdf` | Form | 6 | 190,753 | Preserve | `ExplicitPreserve` | 190,753 | 0 | 0.00% | No |
| `ex-01.pdf` | Form | 6 | 190,753 | Lossless | `MandatoryPreserve` | 190,753 | 0 | 0.00% | No |
| `ex-01.pdf` | Form | 6 | 190,753 | Balanced | `MandatoryPreserve` | 190,753 | 0 | 0.00% | No |

*Ghi chú `doc03-valid.pdf` (Balanced):* Ghostscript tạo candidate `149,987 B` lớn hơn nguồn (`148,058 B`), nên processor tự động kích hoạt `FallbackToPreserve` và giữ nguyên file nguồn.

### 2.2 Category & Dataset Totals (Measured — Không suy rộng production)

| Scope | Source (B) | Preserve (B) | Lossless (B / Saving) | Balanced (B / Saving) |
|---|---:|---:|---:|---:|
| Ordinary (`doc01`, `doc04`) | 1,112,524 | 1,112,524 (0.00%) | 1,016,926 (**8.59%**) | 647,666 (**41.78%**) |
| Scanned (`doc02`) | 21,567,574 | 21,567,574 (0.00%) | 21,544,658 (**0.11%**) | 12,454,399 (**42.25%**) |
| Mixed (`doc03-valid`) | 148,058 | 148,058 (0.00%) | 147,472 (**0.40%**) | 148,058 (**0.00%** fallback) |
| Protected (`doc05`, `ex-01`) | 678,896 | 678,896 (0.00%) | 678,896 (**0.00%** mandatory) | 678,896 (**0.00%** mandatory) |
| **Toàn Dataset (6 files)** | **23,507,052** | **23,507,052 (0.00%)** | **23,387,952 (0.51%)** | **13,929,019 (40.75%)** |

### 2.3 Expected Rejection Fixtures (Measured via `InspectAsync`)

| Case | IsValid | Classification | qpdf Exit Code | Result |
|---|---|---|---:|---|
| `doc03.pdf` (original) | `false` | `InvalidOrCorrupt` | 3 | Rejected (structural warnings/recovery) |
| `corrupt.pdf` | `false` | `InvalidOrCorrupt` | 2 | Rejected (damaged / no startxref) |
| `encrypted.pdf` | `false` | `Encrypted` | 2 | Rejected (encrypted policy) |
| `unsafe-action.pdf` | `false` | `UnsafeActionOrEmbeddedFile` | 0 | Rejected (`/Launch` inside `/Next` chain) |
| `embedded-file.pdf` | `false` | `UnsafeActionOrEmbeddedFile` | 0 | Rejected (`/EmbeddedFile` stream) |

---

## 3. Phase A – Processing Resource Measurements (Median & Min–Max, 3 Measured Runs)

| File | Policy | Inspect Median (Min–Max) ms | Process Median (Min–Max) ms | Host CPU Median (ms) | Sampled Child Peak WS (MiB) | Peak Temp (B) |
|---|---|---:|---:|---:|---:|---:|
| `doc01.pdf` | Preserve | 156.84 (149.89–210.02) | 166.93 (137.31–199.23) | 203.12 | 11.48 | 411,725 |
| `doc01.pdf` | Lossless | 112.34 (99.89–119.29) | 277.70 (274.02–294.91) | 281.25 | 10.64 | 379,781 |
| `doc01.pdf` | Balanced | 107.30 (106.32–114.27) | 671.05 (656.03–671.69) | 406.25 | 27.20 | 185,393 |
| `doc02.pdf` | Preserve | 1680.15 (1455.49–1831.39) | 1663.90 (1494.62–1795.07) | 1625.00 | 52.56 | 21,567,574 |
| `doc02.pdf` | Lossless | 1639.71 (1344.24–1686.29) | 3541.04 (3127.07–3738.05) | 2718.75 | 51.68 | 21,544,658 |
| `doc02.pdf` | Balanced | 1638.08 (1614.12–1881.03) | 3555.92 (3441.25–3718.82) | 2609.38 | 54.63 | 12,454,399 |
| `doc03-valid.pdf` | Preserve | 84.35 (79.36–89.92) | 95.67 (71.90–102.43) | 109.38 | 9.86 | 148,058 |
| `doc03-valid.pdf` | Lossless | 94.04 (75.95–101.37) | 256.64 (212.33–282.56) | 187.50 | 8.63 | 147,472 |
| `doc03-valid.pdf` | Balanced | 69.74 (63.61–82.23) | 275.12 (272.14–291.99) | 203.12 | 14.12 | 148,058 |
| `doc04.pdf` | Preserve | 140.12 (107.55–164.85) | 147.73 (138.21–159.67) | 171.88 | 9.18 | 700,799 |
| `doc04.pdf` | Lossless | 152.37 (146.05–165.23) | 380.36 (348.31–390.20) | 328.12 | 10.64 | 637,145 |
| `doc04.pdf` | Balanced | 95.41 (95.07–127.72) | 1089.85 (1033.93–1100.60) | 593.75 | 26.47 | 462,273 |
| `doc05.pdf` | Preserve | 169.20 (167.77–207.05) | 189.73 (174.92–214.68) | 203.12 | 13.83 | 488,143 |
| `doc05.pdf` | Lossless | 163.89 (156.49–175.26) | 189.94 (162.96–398.57) | 250.00 | 13.66 | 488,143 |
| `doc05.pdf` | Balanced | 153.68 (138.41–158.30) | 161.07 (152.77–164.84) | 171.88 | 12.34 | 488,143 |
| `ex-01.pdf` | Preserve | 96.28 (78.77–149.75) | 89.57 (86.53–105.20) | 140.62 | 8.02 | 190,753 |
| `ex-01.pdf` | Lossless | 85.20 (84.07–89.35) | 100.23 (81.38–104.17) | 140.62 | 8.27 | 190,753 |
| `ex-01.pdf` | Balanced | 87.69 (79.54–90.42) | 83.33 (81.45–92.56) | 109.38 | 8.90 | 190,753 |

- **Repeated Inspection Overhead:** Trên nhánh `New Resource`, `InspectAsync` chạy trước `ReserveOrReuseAsync` (~70–1680 ms tùy file) và `ProcessAsync` chạy lại `InspectCoreAsync` (~1640 ms với `doc02.pdf`). Tổng thời gian lặp lại này chiếm đáng kể tổng latency trên file lớn; nếu muốn tối ưu sau PoC, có thể tái sử dụng kết quả `PdfStructuralInspection` ở cùng request.

---

## 4. Phase B – Real SQL + ClamAV + VNPT S3 E2E, Dedup & Range Smoke

- **Scope:** `poc_lab/mxh/DOC-3D-b4e467d2/` | **Profile:** `doc-pdf-lossless-v1` (default)
- **Uploads (Measured):**
  - `doc01.pdf`: `PublishedNew` | `411,725 -> 379,781 B` | E2E `2,514.03 ms`
  - `doc02.pdf`: `PublishedNew` | `21,567,574 -> 21,544,658 B` | E2E `13,740.75 ms`
  - `doc05.pdf`: `PublishedNew` (Mandatory Preserve) | `488,143 -> 488,143 B` | E2E `639.92 ms`
  - `doc01-dup.pdf`: `ReusedReady` | `ResourceId` trùng `doc01` | E2E `218.87 ms` (0 optimization subprocess, 0 extra S3 PUT)
- **Dedup Totals:** `ResourceCount = 3`, `AttachmentCount = 4`, `PutCount = 3`, **`DedupSavedBytes = 379,781 B`**.
- **Range Smoke (`doc02.pdf` trên VNPT S3 thật):** `BoundedRangeMatched (bytes=0-4095) = true`, `SuffixRangeMatched (bytes=-1024) = true`.
- **Cleanup Verification:** `ExactS3CleanupVerified = true` (đã `DELETE` và `HEAD == null` cho cả 3 keys), `SqlCleanupVerified = true` (0 rows còn lại).

---

## 5. Content Integrity & Visual Review Status

| File | Policy | SHA-256 Eq | Geometry Eq | Text Sim (`pypdf`) | Links | Outlines | Form Fields | Render PSNR (dB) / Supp. SSIM |
|---|---|---:|---:|---:|---:|---:|---:|---|
| `doc01.pdf` | Lossless | No | Yes | `1.0` (16,970 ch) | 0→0 | 2→2 | 0→0 | p1: `99.99 / 1.0`, p13: `99.99 / 1.0` |
| `doc01.pdf` | Balanced | No | Yes | `0.9997` | 0→0 | 2→2 | 0→0 | p1: `99.99 / 1.0`, p13: `49.41 / 0.9999` |
| `doc02.pdf` | Lossless | No | Yes | `N/A` (scanned) | 0→0 | 0→0 | 0→0 | p1,5,10,20: `99.99 / 1.0` |
| `doc02.pdf` | Balanced | No | Yes | `N/A` (scanned) | 0→0 | 0→0 | 0→0 | p1,5,10,20: `99.99 / 1.0` |
| `doc03-valid.pdf` | Lossless | No | Yes | `1.0` (438 ch) | 0→0 | 0→0 | 0→0 | p1,3: `99.99 / 1.0` |
| `doc03-valid.pdf` | Balanced | **Yes** | Yes | `1.0` | 0→0 | 0→0 | 0→0 | p1,3: `99.99 / 1.0` (Fallback) |
| `doc04.pdf` | Lossless | No | Yes | `1.0` (16,564 ch) | 16→16 | 0→0 | 0→0 | p1,8: `99.99 / 1.0` |
| `doc04.pdf` | Balanced | No | Yes | `0.9998` (16,561 ch) | 16→16 | 0→0 | 0→0 | p1: `22.31 / 0.9595`, p8: `26.39 / 0.9761` |
| `doc05.pdf` | Lossless & Balanced | **Yes** | Yes | `1.0` (16,970 ch) | 0→0 | 2→2 | 1→1 | p1: `99.99 / 1.0` (`pyHanko intact=True`, `NONE`) |
| `ex-01.pdf` | Lossless & Balanced | **Yes** | Yes | `1.0` (2,048 ch) | 0→0 | 0→0 | 17→17 | p1: `99.99 / 1.0` |

- **Lưu ý `doc04.pdf` (Balanced):** Ghostscript re-downsample ảnh nhúng xuống 150 DPI làm PSNR giảm xuống `22.31–26.39 dB` (SSIM bổ trợ `0.9595–0.9761`) và làm `text_chars` thay đổi nhẹ (`16,564 -> 16,561`, `0.9998`).
- **Human Visual Review:** **`PASS` (Visual Spot-Check on Representative Pages)** — Project owner đã kiểm tra before-after 150 DPI PNGs trong `benchmark-output/3d/visual/compare.html` (gồm các trang đại diện của `doc02.pdf` và `doc04.pdf`) và không nhận thấy hiện tượng mờ chữ hoặc khác biệt hình ảnh đáng kể giữa `Balanced` và source. *(Lưu ý: Đây là đánh giá chủ quan — subjective visual assessment — ở điều kiện render 150 DPI hiện tại, không phải chứng minh pixel equivalence hay integrity tuyệt đối.)*

---

## 6. Profile Comparison, Ghostscript Licensing & Slice 03 Decision Gate

| Tiêu chí | `Preserve` (`doc-pdf-preserve-v1`) | `Lossless` (`doc-pdf-lossless-v1`) — **Current Default** | `Balanced` (`doc-pdf-balanced-v1`) — **Experimental** |
|---|---|---|---|
| Cơ chế | Giữ nguyên bytes nguồn | `qpdf` nén stream/object không mất dữ liệu | Ghostscript `/ebook` (~150 DPI) + fallback |
| Dataset Saving | `0.00%` | `0.51%` toàn bộ (`7.76–9.08%` trên Ordinary PDF) | `40.75%` toàn bộ (`42.25%` trên `doc02` scanned) |
| Integrity / Visual | Bảo toàn 100% | Bảo toàn 100% text, links, outlines, render (`99.99 dB`) | Có lossy recompression ảnh (`doc04` PSNR `22.31 dB`), `doc03-valid` fallback |
| Signed / Form | Explicit Preserve | Mandatory Preserve (`SHA-256` giữ nguyên) | Mandatory Preserve (`SHA-256` giữ nguyên) |
| License | Không phụ thuộc optimizer | `qpdf` (**Apache-2.0**) | **Ghostscript (AGPLv3 / Artifex Commercial License)** |

- **Ghostscript Licensing Note:** Nếu tích hợp `Balanced` vào dịch vụ SaaS/mạng nội bộ phân phối rộng hoặc production, cần đánh giá nghĩa vụ copyleft của **AGPLv3** hoặc mua **Artifex Commercial License**; `qpdf` (Apache-2.0) không có ràng buộc này.
- **Confirmed Closure Decisions (Accepted for PoC):**
  - **Default PoC Profile:** Giữ **`Lossless` (`doc-pdf-lossless-v1`)** — giữ nguyên text, links, outlines và render trong phạm vi dataset đã kiểm chứng, có lợi ích rõ trên Ordinary PDF, tự động `MandatoryPreserve` cho Signed/Form, và sử dụng `qpdf` (Apache-2.0).
  - **Alternative Profile:** Giữ **`Preserve` (`doc-pdf-preserve-v1`)** làm profile thay thế khi cần giữ nguyên bytes nguồn.
  - **Opt-in Experimental Profile:** Giữ **`Balanced` (`doc-pdf-balanced-v1`)** ở trạng thái opt-in experimental — cho kết quả storage saving tích cực và visually acceptable trong visual spot-check trên dataset hiện tại, nhưng vẫn ghi nhận sự khác biệt nhỏ khi trích xuất text (`doc04.pdf`: `16,564 -> 16,561` ký tự) và ràng buộc license Ghostscript (**AGPLv3 / Artifex Commercial License**).
  - **Slice 03 Final Status:** **CLOSED — `ACCEPTED FOR POC`** (Production Readiness: `NOT ASSESSED`).
