# Slice 04 – Video Resource Processing | Benchmark & Verification Report

- **Ngày thực hiện:** 18/12/2026
- **Trạng thái:** **CLOSED — Accepted for PoC** (chốt trên commit `2076ae1`)
- **Profile mặc định:** `video-hls-h264-v1` (version `1`) — `libx264` (`-preset veryfast -crf 23 -pix_fmt yuv420p`) + `aac` (`48 kHz`) + HLS VOD (`4s` MPEG-TS segments, `independent_segments`, relative URIs) + `poster.webp` (`libwebp` Q80), strict no-upscale theo cạnh ngắn, giới hạn upload `100 MiB` (`101 MiB` HTTP), `600s` duration, `3840x2160` orientation-independent, `MaxConcurrentJobs = 1`.
- **Môi trường đo:** Intel Core i5-13500HX (`20` logical processors), Windows 11 (`Microsoft Windows NT 10.0.26200.0`), `Gyan.FFmpeg 9.1-full_build`, SQL Server 2022 Docker (`localhost,14333`), ClamAV 1.5.5 Docker (`127.0.0.1:3310`), VNPT S3 (`https://vnpt-s3.gdata.com.vn`, bucket `dofa`, prefix `poc_lab/`), Chromium Playwright + CDP.

---

## 1. Phase A — Processing & Storage Benchmark (`tools/ResourceLab.VideoBenchmark`)

Đo độc lập tách riêng **App Host (.NET)** và **Child Process (`ffmpeg.exe`)** trên 5 fixture hợp lệ + kiểm tra từ chối `vid05.mp4` (`1.74 GiB`):

| Fixture | Source | Dur | Target FPS | Wall Time (RT Factor) | Child FFmpeg CPU / Peak RAM (100ms sampled) | Host CPU / Peak RAM (100ms sampled RAM) | Est. Temp Disk (Src + Final Out) | Total HLS (Ratio) | Rungs & Measured Avg Bitrate |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| `vid01.mp4` | `3.95 MiB` AV1 `1920x1080` (No Audio) | `69.44s` | `23.976` | `5,641 ms` (`12.23x`) | `64.98s` / `467.5 MB` | `2.14s` / `36.5 MB` | `11.04 MiB` | `7.09 MiB` (**`1.80x`**) | `720p` (`626.6 kbps`, 18 segs), `360p` (`228.5 kbps`, 18 segs) |
| `vid02.mp4` | `32.62 MiB` H.264 `1920x1080` (AAC) | `63.20s` | `29.97` | `9,321 ms` (`6.78x`) | `112.80s` / `520.4 MB` | `2.61s` / `42.5 MB` | `59.50 MiB` | `26.89 MiB` (**`0.82x`**) | `720p` (`2,607.0 kbps`, 16 segs), `360p` (`950.7 kbps`, 16 segs) |
| `vid03.mp4` | `11.19 MiB` H.264 `1920x1032` (VFR `12.24` fps, AAC) | `75.17s` | `12` | `3,048 ms` (`24.62x`) | `27.95s` / `505.9 MB` | `0.95s` / `43.2 MB` | `16.19 MiB` | `5.00 MiB` (**`0.45x`**) | `720p` (`364.3 kbps`, 19 segs), `360p` (`188.1 kbps`, 19 segs) |
| `vid04.mp4` | `24.11 MiB` AV1 `854x480` (AAC) | `577.25s` | `30` | `29,683 ms` (`19.43x`) | `351.41s` / `239.5 MB` | `9.25s` / `49.7 MB` | `117.73 MiB` | `93.62 MiB` (**`3.88x`**) | `480p` (`803.9 kbps`, 145 segs), `360p` (`556.5 kbps`, 145 segs) — **no 720p upscale** |
| `vid06.mp4` | `10.76 MiB` VP9 `1080x1920` (Portrait `60` fps, AAC) | `15.72s` | `30` | `2,851 ms` (`5.51x`) | `20.50s` / `651.6 MB` | `0.94s` / `51.3 MB` | `14.35 MiB` | `3.59 MiB` (**`0.33x`**) | `720p` (`720x1280`, `1,384.6 kbps`, 4 segs), `360p` (`360x640`, `511.2 kbps`, 4 segs) |
| `vid05.mp4` | `1,779.49 MiB` AV1 4K | `605.62s` | — | **`0 ms`** | — | — | `0` | Rejected | **`FileTooLarge`** (chặn trước `ffprobe`/`ffmpeg`) |

**Ghi chú phương pháp đo (Measurement Methodology):**
- **Exact metrics:** `Source`, `Dur`, `Wall Time`, `Total HLS`, và `Host CPU` (đo trực tiếp từ `TotalProcessorTime` delta của .NET host).
- **Sampled metrics (`100 ms` polling):** `Child FFmpeg CPU`, `Child FFmpeg Peak RAM`, và `Host Peak RAM` được lấy mẫu định kỳ mỗi `100 ms` trên `WorkingSet64`/`TotalProcessorTime` (không phải OS job-object peak hay tổng CPU chính xác tại thời điểm process exit).
- **Estimated metrics:** `Est. Temp Disk` = `SourceBytes + Final TotalOutputBytes` (ước tính từ input + output cuối cùng, không đo trực tiếp live filesystem peak trong lúc transcode).

### Storage & Resource Trade-offs
1. **AV1/Low-bitrate source vs Multi-rendition H.264 HLS:** Các file bitrate cao (`vid02` `0.82x`, `vid03` `0.45x`, `vid06` `0.33x`) giảm dung lượng rõ rệt. Ngược lại, các file nén AV1 bitrate siêu thấp (`vid01` `325 kbps` → `1.80x`, `vid04` `298 kbps` → `3.88x`) tăng tổng dung lượng do phải chuyển sang H.264 và lưu song song 2 bậc (`720p`/`480p` + `360p`). Đây là trade-off có chủ đích để đổi lấy khả năng phát HLS ABR tương thích rộng và khởi phát nhanh.
2. **Guard calibration:** `vid04.mp4` (~9.6 phút) chạy hết `29.68s` và ước tính temp disk (source + final output) `117.73 MiB` — xác nhận `FfmpegTimeoutSeconds = 300` và `MaxTempWorkspaceBytes = 500 MiB` đủ biên độ an toàn cho PoC.
3. **Child vs Host separation:** Overhead của .NET app host rất nhẹ (`36–51 MB` 100ms-sampled RAM, `< 10s` CPU), tải nặng nằm ở child `ffmpeg.exe` (`240–652 MB` 100ms-sampled RAM, đa luồng CPU) — hợp lý khi chốt `MaxConcurrentJobs = 1` cho PoC.

---

## 2. Phase B — Real Browser Playback, Audio, Seek & Automatic ABR Evidence

Chạy trên Chromium (Playwright + CDP) kết nối Kestrel thật (`VideoProcessing__WorkerEnabled=true`), SQL Server, ClamAV và VNPT S3 thật (`poc_lab/`):

1. **Upload → Background Worker → S3 Publish:**
   - `vid02.mp4`: `QueuedNew` → `Succeeded` trong `10.76s` (`12.23s` ở run trước).
   - `vid06.mp4`: `QueuedNew` → `Succeeded` trong `4.55s`.
   - `vid01.mp4`: `QueuedNew` → `Succeeded` trong `6.08s`.
2. **Poster, Video Playback, Separate Audio, Seek & Manual Quality Switch:**
   - **Posters:** Cả 3 `poster.webp` tải thành công (`complete=true`, `naturalWidth` = `1280`, `1080`, `1280`).
   - **Video + Audio (`vid02.mp4`):** Startup `695 ms`, `readyState = 4`, `1280x720`, **`webkitAudioDecodedByteCount = 49,739`** (`mp4a.40.2`), seek tới `20s` → `21.47s` mượt.
   - **Portrait + Manual Switch + Audio (`vid06.mp4`):** Startup `577 ms`, `720x1280`, **`webkitAudioDecodedByteCount = 42,728`** (`mp4a.40.2`), dropdown hiển thị đúng short-side labels `360p (360x640)` và `720p (720x1280)` (`REV-4D-02`). Chuyển tay `360p` (`360x640`, `currentLevel=0`) → `720p` (`currentLevel=1`) hoạt động bình thường.
   - **No-Audio AV1 (`vid01.mp4`):** Startup `423 ms`, `readyState = 4`, `1280x720`, **`webkitAudioDecodedByteCount = 0`** (`audioCodec = null`), không phát sinh lỗi.
3. **Automatic ABR Switching dưới Network Throttling (`vid02.mp4`, giữ `Auto` suốt quá trình):**
   - Ngưỡng throttle được hiệu chỉnh từ Phase A (`360p` ~`951 kbps` < **`1,400 kbps`** < `720p` ~`2,607 kbps`), `100 ms` latency.
   - **Fast Phase (`20 Mbps`):** Khởi đầu `Auto`, `currentLevel = 1` (`720p`, `1280x720`).
   - **Throttled Phase (`1,400 kbps`, seek `24s` qua buffer cũ):** Ghi nhận buffering `8,134 ms` trên segment 720p đang tải dở → sự kiện `LEVEL_SWITCHED` tự động hạ xuống **`level 0` (`640x360`, `autoEnabled=true`)** tại `t=30,567ms`, phát mượt với micro-buffer `265 ms`, tải **5 segments `360p`**.
   - **Unthrottled Phase (`20 Mbps`, seek `48s`):** Sự kiện `LEVEL_SWITCHED` tự động nâng lại **`level 1` (`1280x720`, `autoEnabled=true`)** tại `t=43,781ms`, tải tiếp segments `720p` (tổng `8 segments 720p`, `5 segments 360p`, `16` HLS requests, tổng `Content-Length` của các response HLS là `12,824,973` bytes — ước lượng từ response header, không phải actual wire-transferred bytes, `Cache-Control: private, no-store`).
4. **Exact Test-Run Cleanup (`REV-4E-01` hardened):**
   - Đã xóa **88/88 S3 objects** của 3 resource test run trên VNPT S3 (xác nhận `HEAD == null` cho mọi key) và **3 SQL resources** tương ứng, bảo toàn nguyên vẹn toàn bộ dữ liệu demo/slice trước.
   - `PhaseBCleanupService` + `browser_abr_verify.py` đã được khóa an toàn: cô lập mặc định ở `ownerScope = LAB00002`, ghi manifest ngay sau khi reserve (trước khi polling), chỉ xóa resource khi `createdByBenchmark == true && outcome == "QueuedNew"`, khớp `OwnerScope`/`ContextId` của job và không tồn tại attachment ngoài phạm vi; không bao giờ xóa resource reused hoặc pre-existing.

---

## 3. Licensing & Production Readiness Notes

- **FFmpeg (`Gyan.FFmpeg 9.1-full_build`):** Build với `--enable-gpl --enable-version3 --enable-static` (chứa `libx264` GPL). Trước khi đưa vào thương mại/production, cần cân nhắc: (a) mua commercial license `x264` hoặc chuyển sang encoder LGPL/BSD (ví dụ `OpenH264` / hardware encoder qua LGPL FFmpeg build tách process), và (b) rà soát nghĩa vụ bằng sáng chế (patent licensing) cho H.264/AAC nếu phân phối thương mại.
- **`hls.js@1.5.20`:** Vendored tại `wwwroot/lib/hls/hls.min.js` kèm `LICENSE` **Apache License 2.0** — tương thích tốt với thương mại.

---

## 4. Closure Status (`Accepted for PoC @ 2076ae1`)

- **Quyết định:** **Accepted for PoC** dựa trên commit `2076ae1`. Bảo toàn toàn bộ kết quả benchmark hiện hữu và giữ `video-hls-h264-v1` làm profile mặc định cho PoC (không phải production policy).
- Toàn bộ 5 bước `4A → 4B → 4C → 4D → 4E` hoàn thành, pass đầy đủ pure unit tests và env-gated SQL/ClamAV/FFmpeg/VNPT S3/Playwright tests.
- **Ràng buộc vận hành cho Benchmark Cleanup:** `PhaseBCleanupService` / `tools/ResourceLab.VideoBenchmark` cleanup là **công cụ bảo trì offline (offline maintenance tool)** và **tuyệt đối không được chạy đồng thời** với luồng upload của ứng dụng hoặc video worker đang hoạt động.
- **Limitation còn lại (không phải blocker PoC):** `VideoProcessing:WorkerEnabled` mặc định là `false` để tránh tự động claim job trong test/CI; khi demo cần bật `VideoProcessing__WorkerEnabled=true` và `ObjectStorage__WriteEnabled=true`.
