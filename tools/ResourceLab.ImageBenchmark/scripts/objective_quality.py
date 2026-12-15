import argparse
import csv
import json
import math
import os
from pathlib import Path
import numpy as np
from PIL import Image


def gaussian_kernel_2d(size: int = 11, sigma: float = 1.5) -> np.ndarray:
    coords = np.arange(size) - size // 2
    g = np.exp(-(coords ** 2) / (2.0 * sigma ** 2))
    g /= g.sum()
    kernel = np.outer(g, g)
    return kernel / kernel.sum()


def conv2d_same_reflect(img: np.ndarray, kernel: np.ndarray) -> np.ndarray:
    # Separable 1D reflection-padded convolution for speed and memory safety
    k = kernel.shape[0]
    pad = k // 2
    g1d = np.sqrt(np.diag(kernel))
    g1d /= g1d.sum()
    padded_x = np.pad(img, ((0, 0), (pad, pad)), mode="reflect")
    temp = np.zeros_like(img, dtype=np.float64)
    for i in range(k):
        temp += g1d[i] * padded_x[:, i:i + img.shape[1]]
    padded_y = np.pad(temp, ((pad, pad), (0, 0)), mode="reflect")
    out = np.zeros_like(img, dtype=np.float64)
    for i in range(k):
        out += g1d[i] * padded_y[i:i + img.shape[0], :]
    return out


def ssim_wang2004_numpy(img1: np.ndarray, img2: np.ndarray) -> float:
    """
    Documented Wang et al. (2004) windowed Gaussian SSIM (11x11, sigma=1.5, K1=0.01, K2=0.03, L=255)
    implemented in NumPy. NOTE: Not cross-validated against scikit-image on this host.
    Expects float64 arrays of shape (H, W, 3) in [0, 255].
    """
    if img1.shape[0] < 11 or img1.shape[1] < 11:
        # Fallback to global stats if image smaller than 11x11
        return float("nan")

    C1 = (0.01 * 255.0) ** 2
    C2 = (0.03 * 255.0) ** 2
    kernel = gaussian_kernel_2d(11, 1.5)

    channel_ssims = []
    for ch in range(img1.shape[2]):
        x = img1[:, :, ch]
        y = img2[:, :, ch]
        mu1 = conv2d_same_reflect(x, kernel)
        mu2 = conv2d_same_reflect(y, kernel)
        mu1_sq = mu1 * mu1
        mu2_sq = mu2 * mu2
        mu1_mu2 = mu1 * mu2

        sigma1_sq = np.maximum(0.0, conv2d_same_reflect(x * x, kernel) - mu1_sq)
        sigma2_sq = np.maximum(0.0, conv2d_same_reflect(y * y, kernel) - mu2_sq)
        sigma12 = conv2d_same_reflect(x * y, kernel) - mu1_mu2

        num = (2.0 * mu1_mu2 + C1) * (2.0 * sigma12 + C2)
        den = (mu1_sq + mu2_sq + C1) * (sigma1_sq + sigma2_sq + C2)
        ssim_map = num / den
        channel_ssims.append(float(np.mean(ssim_map)))

    return float(np.mean(channel_ssims))


def psnr_numpy(img1: np.ndarray, img2: np.ndarray) -> float | None:
    mse = float(np.mean((img1 - img2) ** 2))
    if mse == 0.0:
        return None  # Exact match (infinite PSNR)
    return 10.0 * math.log10((255.0 ** 2) / mse)


def composite_on_bg(rgba: Image.Image, bg_rgb: tuple[int, int, int]) -> np.ndarray:
    bg = Image.new("RGBA", rgba.size, (*bg_rgb, 255))
    comp = Image.alpha_composite(bg, rgba).convert("RGB")
    return np.asarray(comp, dtype=np.float64)


def evaluate_pair(src_path: Path, cand_path: Path, diff_out_path: Path):
    with Image.open(src_path) as s_im_raw, Image.open(cand_path) as c_im_raw:
        src_w, src_h = s_im_raw.size
        cand_w, cand_h = c_im_raw.size
        has_alpha = ("A" in s_im_raw.getbands()) or ("transparency" in s_im_raw.info)

        s_rgba = s_im_raw.convert("RGBA")
        c_rgba = c_im_raw.convert("RGBA")

        if (src_w, src_h) != (cand_w, cand_h):
            s_resized = s_rgba.resize((cand_w, cand_h), Image.Resampling.LANCZOS)
        else:
            s_resized = s_rgba

        aspect_src = src_w / src_h
        aspect_cand = cand_w / cand_h
        aspect_delta = abs(aspect_src - aspect_cand)

        if has_alpha:
            s_white = composite_on_bg(s_resized, (255, 255, 255))
            c_white = composite_on_bg(c_rgba, (255, 255, 255))
            s_black = composite_on_bg(s_resized, (0, 0, 0))
            c_black = composite_on_bg(c_rgba, (0, 0, 0))

            psnr_w = psnr_numpy(s_white, c_white)
            ssim_w = ssim_wang2004_numpy(s_white, c_white)
            psnr_b = psnr_numpy(s_black, c_black)
            ssim_b = ssim_wang2004_numpy(s_black, c_black)

            s_a = np.asarray(s_resized, dtype=np.float64)[:, :, 3]
            c_a = np.asarray(c_rgba, dtype=np.float64)[:, :, 3]
            alpha_mae = float(np.mean(np.abs(s_a - c_a)))
            alpha_max = float(np.max(np.abs(s_a - c_a)))

            diff_arr = np.clip(np.abs(s_white - c_white) * 4.0, 0, 255).astype(np.uint8)
        else:
            s_rgb = np.asarray(s_resized.convert("RGB"), dtype=np.float64)
            c_rgb = np.asarray(c_rgba.convert("RGB"), dtype=np.float64)
            psnr_w = psnr_numpy(s_rgb, c_rgb)
            ssim_w = ssim_wang2004_numpy(s_rgb, c_rgb)
            psnr_b = None
            ssim_b = None
            alpha_mae = None
            alpha_max = None
            diff_arr = np.clip(np.abs(s_rgb - c_rgb) * 4.0, 0, 255).astype(np.uint8)

        diff_out_path.parent.mkdir(parents=True, exist_ok=True)
        Image.fromarray(diff_arr, mode="RGB").save(diff_out_path)

        return {
            "sourceSize": [src_w, src_h],
            "candidateSize": [cand_w, cand_h],
            "aspectRatioDelta": round(aspect_delta, 6),
            "hasAlpha": has_alpha,
            "psnrDb_WhiteOrRgb": "Exact" if psnr_w is None else round(psnr_w, 3),
            "ssim_WhiteOrRgb": round(ssim_w, 5),
            "psnrDb_BlackBg": None if not has_alpha else ("Exact" if psnr_b is None else round(psnr_b, 3)),
            "ssim_BlackBg": None if not has_alpha else round(ssim_b, 5),
            "alphaMae": None if alpha_mae is None else round(alpha_mae, 4),
            "alphaMaxDiff": None if alpha_max is None else round(alpha_max, 1),
            "diffMapPath": str(diff_out_path)
        }


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=["2f", "2g"], default="2f")
    args = parser.parse_args()

    repo_root = Path(__file__).resolve().parents[3]
    bench_out = repo_root / "benchmark-output"
    if args.mode == "2g":
        comp_dir = bench_out / "2g-final" / "objective-quality"
        candidates = [
            ("Fixed_2G", bench_out / "2g-final" / "fixed-phase-a" / "before-after", bench_out / "2g-final" / "fixed-phase-a" / "storage-metrics.json"),
            ("Adaptive_2G", bench_out / "2g-final" / "adaptive-phase-a" / "before-after", bench_out / "2g-final" / "adaptive-phase-a" / "storage-metrics.json"),
        ]
    else:
        comp_dir = bench_out / "2f-comparative"
        candidates = [
            ("Baseline_2E", bench_out / "before-after", bench_out / "storage-metrics.json"),
            ("CandidateA_2FA", bench_out / "2f-candidate-a" / "before-after", bench_out / "2f-candidate-a" / "storage-metrics.json"),
            ("CandidateB_2FB", bench_out / "2f-candidate-b" / "before-after", bench_out / "2f-candidate-b" / "storage-metrics.json"),
        ]
    comp_dir.mkdir(parents=True, exist_ok=True)

    results = []
    for cand_label, ba_dir, storage_json in candidates:
        storage_data = json.loads(storage_json.read_text(encoding="utf-8"))
        for item in storage_data:
            img_id = item["Id"]
            img_dir = ba_dir / img_id
            src_files = list(img_dir.glob("source.*"))
            if not src_files:
                continue
            src_path = src_files[0]

            seen_paths = set()
            for v in item["Variants"]:
                rel = v["ObjectPath"]
                if (img_id, rel) in seen_paths:
                    continue
                seen_paths.add((img_id, rel))
                cand_path = img_dir / rel
                diff_path = comp_dir / "diffs" / cand_label / img_id / f"diff-{rel}.png"
                metrics = evaluate_pair(src_path, cand_path, diff_path)
                results.append({
                    "candidate": cand_label,
                    "id": img_id,
                    "role": v["Role"] if cand_label not in ("CandidateB_2FB", "Adaptive_2G") else rel,
                    "fileName": rel,
                    "bytes": v["SizeBytes"],
                    **metrics
                })

    payload = {
        "methodology": {
            "resizeInterpolation": "PIL.Image.Resampling.LANCZOS",
            "ssimImplementation": "numpy_wang2004_unverified_against_skimage",
            "ssimParameters": {"window": "11x11 Gaussian", "sigma": 1.5, "K1": 0.01, "K2": 0.03, "L": 255},
            "alphaCompositing": "Consistent RGBA alpha_composite on #FFFFFF and #000000"
        },
        "results": results
    }

    (comp_dir / "objective-quality.json").write_text(json.dumps(payload, indent=2), encoding="utf-8")

    with open(comp_dir / "objective-quality.csv", "w", newline="", encoding="utf-8") as f:
        writer = csv.writer(f)
        writer.writerow(["Candidate", "Id", "FileName", "Bytes", "CandW", "CandH", "AspectDelta", "PSNR_WhiteOrRGB", "SSIM_WhiteOrRGB", "PSNR_BlackBg", "SSIM_BlackBg", "AlphaMAE", "AlphaMaxDiff"])
        for r in results:
            writer.writerow([
                r["candidate"], r["id"], r["fileName"], r["bytes"],
                r["candidateSize"][0], r["candidateSize"][1], r["aspectRatioDelta"],
                r["psnrDb_WhiteOrRgb"], r["ssim_WhiteOrRgb"],
                r["psnrDb_BlackBg"], r["ssim_BlackBg"], r["alphaMae"], r["alphaMaxDiff"]
            ])

    print(f"Objective quality metrics written to {comp_dir / 'objective-quality.json'} ({len(results)} rows)")


if __name__ == "__main__":
    main()
