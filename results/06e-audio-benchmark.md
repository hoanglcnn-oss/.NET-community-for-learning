# 06E — Audio Benchmark & Evidence

- **Baseline:** `d7926802a5b1dd91c5d3c878acbaa169c8153a2f`
- **Run:** Local Phase A, 2026-12-29; 20 independent synthetic audio inputs × 3 policies × 3 repeated runs = 180 measurements, plus 3 video inputs × 3 extraction runs.
- **Profile:** `audio-webm-opus-mono`, `ProfileVersion="1"`, WebM/Opus mono, 48 kHz, 48 kbps VBR target; adaptive preserve ceiling 64 kbps (existing configurable setting, unchanged).
- **Integration:** NOT VERIFIED. The local phase performed no SQL, S3, ClamAV, browser delivery, or owner-database operations.

## Dataset and limits

The repository had no reusable audio/video media fixtures. The benchmark therefore generated 20 small, local technical fixtures across WebM/Opus (including microphone-shaped and already-optimized cases), WAV/PCM (16/24-bit, mono/stereo, several rates), MP3, M4A/AAC and Ogg/Opus. Durations were 2, 30/60 and 285 seconds. Three synthetic MP4 video/audio inputs (2, 60 and 285 seconds) were measured separately for extraction. Input SHA-256, probe metadata, sizes, rates and rejection state are in the dataset manifest CSV and JSON.

**There are no human speech recordings.** Fixtures contain tones, generated noise and silence, not speech; they provide technical/storage/integrity evidence only and are not speech or perceptual-quality evidence. No copyrighted/private recordings were downloaded. Owner-provided files and optional transcript references can be supplied through `dataset-manifest.json`; no transcript is inferred or generated.

## Ordinary audio storage results

The 20 valid inputs totaled **51,933,035 B**. Figures below aggregate one output per independent input; the three repeats are measurement repetitions, not additional samples.

| Policy | Output bytes | Saved vs original | Median processor time | Worst observed | Larger output cases |
|---|---:|---:|---:|---:|---:|
| Original | 51,933,035 | 0 B (0%) | No processing | No processing | 0 |
| Always Transcode | 14,218,797 | 37,714,238 B (72.62%) | 686.8 ms | 2,595.7 ms | 2 |
| Adaptive | 14,214,589 | 37,718,446 B (72.63%) | 566.4 ms | 2,684.4 ms | 1 |

Adaptive reported **Preserve for 2/20 samples and Transcode for 18/20**. It retained byte-identical outputs for preserved samples (SHA-256 equality checked). Across this synthetic mix, Adaptive saved only **4,208 B** more than Always Transcode, while median processing was about **120 ms lower** because two inputs were preserved. This small storage difference is dataset-specific; the technical sample mix is not representative evidence for live speech uploads.

Both processing policies increased output size in some cases; see per-run CSV for exact rows. No failures or rejected inputs occurred in this generated run. Format/category storage totals and output/input ratios are available in `benchmark-output/06e-audio/benchmark-summary.json`; exact three-repeat timings, decision, output bitrate, bytes/minute, duration delta, channel/rate change, sampled signal diagnostics and integrity outcome are in `per-run.csv`.

### Grouped observations

- PCM WAV categories compressed the most in these generated fixtures, roughly **74–97%** depending on sample. These are storage results for synthetic signals, not evidence that downmixing or lossy encoding is acceptable for speech.
- Generated MP3 categories saved roughly **37–85%**; generated M4A/AAC categories roughly **50–60%**.
- Generated Ogg/Opus categories saved roughly **12%**. The already-optimized low-rate WebM/Opus fixture was preserved by Adaptive; the deliberately high-rate WebM/Opus fixture was transcoded.
- Full grouped values are in the machine summary. Most categories have one independent sample; category averages are descriptive only.

## Processing, integrity and quality

- Inspection and production `ProcessAsync` wall times are recorded per run; total wall time is their sum. Processing time includes production inspection, preserve/copy or encoding, output verification/decode and waveform work. The processor does not expose a waveform-only timer, so waveform-generation time is **NOT ISOLATED**.
- Child FFmpeg CPU time and peak working set are sampled by process name while the benchmark is active; workspace peak is sampled from the per-run directory. These are sampled observations, not complete OS accounting. They are not global host CPU/RAM measurements and may miss short-lived processes between samples; see CSV fields prefixed `Sampled`.
- Independent output probing and the production strict-decode verification passed for all successful outputs. Output duration, channels and sample rate are recorded. Production returned a valid bounded waveform for processed outputs in this run.
- Input/output clipping and near-silence percentages are measured after mono 8 kHz PCM decode as technical diagnostics. They are not perceptual metrics. Objective similarity was not calculated: there are no aligned human-speech pairs and successful decoding, bitrate or waveform metadata cannot establish perceptual equivalence.
- Representative original/processed fixtures are under the ignored `benchmark-output/06e-audio/representative-pairs/` directory. They are generated technical fixtures for tool-path/listening workflow checks, not speech-quality pairs.

## Video-to-audio extraction (separate)

Three synthetic MP4 samples all extracted successfully (3 runs each). The 2-second sample produced 15,591 B from 19,032 B input (81.9%); 60 seconds produced 524,727 B from 510,835 B (102.7%); 285 seconds produced 2,507,985 B from 2,418,818 B (103.7%). Median production processing times were about 222.2 ms, 623.4 ms and 2,053.9 ms respectively. Extraction output/input ratios are **not included** in ordinary audio-compression totals.

## Storage projections

Using this synthetic dataset's mean net savings per independent input, the simple projections are:

| Policy | 1,000 uploads | 10,000 uploads |
|---|---:|---:|
| Original | 0 B | 0 B |
| Always Transcode | 1,885,711,000 B (~1.76 GiB) | 18,857,110,000 B (~17.56 GiB) |
| Adaptive | 1,885,922,000 B (~1.76 GiB) | 18,859,220,000 B (~17.56 GiB) |

These are **projections, not measured future storage**. They assume the synthetic mix and sizes repeat exactly and omit S3 object overhead, replication, lifecycle, metadata, deduplication and workload mix changes.

## Storage and delivery integration

S3 canonical object sizes/counts, PUT/HEAD/GET latency, full playback bytes, Range correctness/bytes, time-to-first-byte, browser playback/seeking, waveform metadata payload/download behavior, and scoped deduplication were **NOT VERIFIED**. No equivalent authorized original-versus-canonical delivery paths or isolated integration scope/credentials were supplied. Smaller local canonical files do not imply lower S3 latency. The benchmark's default Phase A is local/non-destructive; no integration gate was enabled and no production delivery path was changed.

## Recommendation

**Retain Adaptive provisionally; do not change production policy from this run.** It reuses the production decision, preserved eligible low-bitrate canonical bytes exactly, and had lower median processing time than Always Transcode in this technical run, with essentially identical aggregate output size. Always Transcode also reduced storage substantially for the generated mix, but sometimes enlarged outputs and did extra work on inputs that Adaptive preserved. Original avoids processing cost but stores substantially more for the generated PCM and high-bitrate cases.

This recommendation is weak outside storage/technical mechanics: no real speech quality evidence exists. Owner-provided, consented speech samples across browser devices, noise conditions and representative durations are required before a perceptual/business-quality conclusion. Delivery and S3 evidence also needs a separately authorized, isolated integration run.

## Artifacts and reproducibility

- Tool: `tools/ResourceLab.AudioBenchmark`
- Template: `tools/ResourceLab.AudioBenchmark/dataset-manifest.template.json`
- Generated dataset manifest/inputs and machine artifacts: ignored `benchmark-output/06e-audio/`
- Outputs: `dataset-manifest.csv`, `per-run.csv`, `video-extraction.csv`, `summary.json`, `benchmark-summary.json`, representative pairs.
- Run:
  - `dotnet run --project tools/ResourceLab.AudioBenchmark -c Release -- --prepare-synthetic`
  - `dotnet run --project tools/ResourceLab.AudioBenchmark -c Release -- --phase A`
- Integration phase was not run. The tool fails closed if an integration gate is requested because authorized, isolated S3/SQL configuration and a verified safe delivery comparison were not available in this checkpoint.

## Verification

- Audio benchmark self-tests: passed.
- Focused existing `AudioProcessorTests` with FFmpeg enabled: **14 passed, 0 failed**.
- Local Phase A: 180/180 ordinary policy runs succeeded; 9/9 extraction runs succeeded; 20/20 input samples valid.
- Release web build and benchmark build: passed, 0 warnings/errors.
- `git diff --check`: passed (Git emitted only LF-to-CRLF normalization notices).

