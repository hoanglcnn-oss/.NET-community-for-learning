import argparse
import difflib
import hashlib
import html
import json
import math
import os
import subprocess
from pathlib import Path

import numpy as np
from PIL import Image
from pypdf import PdfReader
from pyhanko.pdf_utils.reader import PdfFileReader
from pyhanko.sign.validation import validate_pdf_signature


GS_PATH = os.environ.get("GS_PATH", r"C:\Program Files\gs\gs10.08.1\bin\gswin64c.exe")

FILES = [
    ("doc01.pdf", [1, 13]),
    ("doc02.pdf", [1, 5, 10, 20]),
    ("doc03-valid.pdf", [1, 3]),
    ("doc04.pdf", [1, 8]),
    ("doc05.pdf", [1]),
    ("ex-01.pdf", [1]),
]

POLICIES = ["preserve", "lossless", "balanced"]


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def count_outline_items(outline) -> int:
    total = 0
    for item in outline:
        if isinstance(item, list):
            total += count_outline_items(item)
        else:
            total += 1
    return total


def extract_pdf_stats(path: Path) -> dict:
    reader = PdfReader(str(path))
    pages_geom = []
    texts = []
    link_count = 0
    uri_links = 0
    internal_links = 0

    for idx, page in enumerate(reader.pages, start=1):
        mb = [round(float(x), 2) for x in page.mediabox]
        cb = [round(float(x), 2) for x in page.cropbox]
        rot = int(page.get("/Rotate", 0) or 0) % 360
        pages_geom.append({"page": idx, "mediabox": mb, "cropbox": cb, "rotation": rot})
        texts.append(page.extract_text() or "")

        annots = page.get("/Annots")
        if annots:
            for a_ref in annots:
                a_obj = a_ref.get_object()
                if a_obj.get("/Subtype") == "/Link":
                    link_count += 1
                    action = a_obj.get("/A")
                    if action:
                        a_dict = action.get_object()
                        if "/URI" in a_dict:
                            uri_links += 1
                        else:
                            internal_links += 1
                    elif "/Dest" in a_obj:
                        internal_links += 1

    outline_count = 0
    try:
        outline_count = count_outline_items(reader.outline)
    except Exception:
        outline_count = 0

    fields = {}
    try:
        fields = reader.get_fields() or {}
    except Exception:
        fields = {}

    full_text = "\n".join(texts)
    return {
        "page_count": len(reader.pages),
        "geometries": pages_geom,
        "text": full_text,
        "text_chars": len(full_text.strip()),
        "link_annotations": link_count,
        "uri_links": uri_links,
        "internal_links": internal_links,
        "outline_items": outline_count,
        "acroform_fields": len(fields),
    }


def verify_pyhanko_signature(path: Path) -> dict:
    try:
        with path.open("rb") as f:
            r = PdfFileReader(f)
            sigs = r.embedded_signatures
            if not sigs:
                return {"has_signature": False, "intact": False, "count": 0}
            status = validate_pdf_signature(sigs[0])
            return {
                "has_signature": True,
                "count": len(sigs),
                "intact": bool(status.intact),
                "valid_modification_level": str(status.modification_level),
            }
    except Exception as ex:
        return {"has_signature": False, "intact": False, "error": str(ex)}


def render_page_png(pdf_path: Path, page_num: int, out_png: Path, dpi: int = 150) -> None:
    out_png.parent.mkdir(parents=True, exist_ok=True)
    cmd = [
        GS_PATH,
        "-dSAFER",
        "-dBATCH",
        "-dNOPAUSE",
        "-sDEVICE=png16m",
        f"-r{dpi}",
        f"-dFirstPage={page_num}",
        f"-dLastPage={page_num}",
        f"-sOutputFile={out_png}",
        str(pdf_path),
    ]
    subprocess.run(cmd, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def gaussian_kernel_2d(size: int = 11, sigma: float = 1.5) -> np.ndarray:
    coords = np.arange(size) - size // 2
    g = np.exp(-(coords ** 2) / (2.0 * sigma ** 2))
    g /= g.sum()
    kernel = np.outer(g, g)
    return kernel / kernel.sum()


def conv2d_same_reflect(img: np.ndarray, kernel: np.ndarray) -> np.ndarray:
    k = kernel.shape[0]
    pad = k // 2
    g1d = np.sqrt(np.diag(kernel))
    g1d /= g1d.sum()
    padded_x = np.pad(img, ((0, 0), (pad, pad)), mode="reflect")
    temp = np.zeros_like(img, dtype=np.float64)
    for i in range(k):
        temp += g1d[i] * padded_x[:, i : i + img.shape[1]]
    padded_y = np.pad(temp, ((pad, pad), (0, 0)), mode="reflect")
    out = np.zeros_like(img, dtype=np.float64)
    for i in range(k):
        out += g1d[i] * padded_y[i : i + img.shape[0], :]
    return out


def compute_psnr_ssim(src_png: Path, cand_png: Path) -> tuple[float, float]:
    im1 = Image.open(src_png).convert("RGB")
    im2 = Image.open(cand_png).convert("RGB")
    if im1.size != im2.size:
        im2 = im2.resize(im1.size, Image.Resampling.LANCZOS)

    a1 = np.asarray(im1, dtype=np.float64)
    a2 = np.asarray(im2, dtype=np.float64)
    mse = float(np.mean((a1 - a2) ** 2))
    psnr = 99.99 if mse == 0.0 else round(10.0 * math.log10((255.0 ** 2) / mse), 2)

    if mse == 0.0:
        return psnr, 1.0

    # Supplementary Wang et al. (2004) NumPy SSIM (not cross-validated with scikit-image)
    c1 = (0.01 * 255.0) ** 2
    c2 = (0.03 * 255.0) ** 2
    kernel = gaussian_kernel_2d(11, 1.5)
    ch_ssims = []
    for ch in range(3):
        x = a1[:, :, ch]
        y = a2[:, :, ch]
        mu1 = conv2d_same_reflect(x, kernel)
        mu2 = conv2d_same_reflect(y, kernel)
        mu1_sq, mu2_sq, mu1_mu2 = mu1 * mu1, mu2 * mu2, mu1 * mu2
        s1 = np.maximum(0.0, conv2d_same_reflect(x * x, kernel) - mu1_sq)
        s2 = np.maximum(0.0, conv2d_same_reflect(y * y, kernel) - mu2_sq)
        s12 = conv2d_same_reflect(x * y, kernel) - mu1_mu2
        num = (2.0 * mu1_mu2 + c1) * (2.0 * s12 + c2)
        den = (mu1_sq + mu2_sq + c1) * (s1 + s2 + c2)
        ch_ssims.append(float(np.mean(num / den)))
    return psnr, round(float(np.mean(ch_ssims)), 4)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dataset", required=True)
    parser.add_argument("--artifacts", required=True)
    parser.add_argument("--output", required=True)
    args = parser.parse_args()

    ds_dir = Path(args.dataset)
    art_dir = Path(args.artifacts)
    out_dir = Path(args.output)
    vis_dir = out_dir / "visual"
    vis_dir.mkdir(parents=True, exist_ok=True)

    report = {
        "methodology": {
            "text_and_structure": "pypdf 6.20.1",
            "signature_validation": "pyHanko validate_pdf_signature",
            "render_dpi": 150,
            "ssim_note": "Supplementary Wang et al. (2004) NumPy SSIM (not cross-validated against scikit-image).",
        },
        "results": [],
    }
    html_cards = []

    for fname, sample_pages in FILES:
        src_path = ds_dir / fname
        src_sha = sha256_file(src_path)
        src_stats = extract_pdf_stats(src_path)
        src_sig = verify_pyhanko_signature(src_path) if fname == "doc05.pdf" else None

        for p in sample_pages:
            render_page_png(src_path, p, vis_dir / f"{fname}.src.p{p}.png")

        for pol in POLICIES:
            cand_path = art_dir / pol / fname
            cand_sha = sha256_file(cand_path)
            cand_stats = extract_pdf_stats(cand_path)

            geom_match = src_stats["geometries"] == cand_stats["geometries"]
            if src_stats["text_chars"] > 0:
                text_sim = round(
                    difflib.SequenceMatcher(None, src_stats["text"], cand_stats["text"]).ratio(), 4
                )
            else:
                text_sim = None

            page_metrics = []
            for p in sample_pages:
                src_png = vis_dir / f"{fname}.src.p{p}.png"
                cand_png = vis_dir / f"{fname}.{pol}.p{p}.png"
                render_page_png(cand_path, p, cand_png)
                psnr, ssim = compute_psnr_ssim(src_png, cand_png)
                page_metrics.append({"page": p, "psnr_db": psnr, "ssim_supplementary": ssim})

                if pol in ("lossless", "balanced"):
                    html_cards.append(
                        f"<div class='card'><h3>{html.escape(fname)} — {pol.upper()} (Page {p})</h3>"
                        f"<p>PSNR: {psnr} dB | Supplementary SSIM: {ssim}</p>"
                        f"<div class='pair'>"
                        f"<div><small>Source</small><br><img src='{html.escape(src_png.name)}'/></div>"
                        f"<div><small>{pol}</small><br><img src='{html.escape(cand_png.name)}'/></div>"
                        f"</div></div>"
                    )

            sig_check = verify_pyhanko_signature(cand_path) if fname == "doc05.pdf" else None
            entry = {
                "file": fname,
                "policy": pol,
                "sha256_equal": src_sha == cand_sha,
                "page_count_equal": src_stats["page_count"] == cand_stats["page_count"],
                "geometry_equal": geom_match,
                "source_text_chars": src_stats["text_chars"],
                "candidate_text_chars": cand_stats["text_chars"],
                "text_similarity": text_sim,
                "source_links": src_stats["link_annotations"],
                "candidate_links": cand_stats["link_annotations"],
                "source_outlines": src_stats["outline_items"],
                "candidate_outlines": cand_stats["outline_items"],
                "source_acroform_fields": src_stats["acroform_fields"],
                "candidate_acroform_fields": cand_stats["acroform_fields"],
                "signature_check": sig_check,
                "rendered_pages": page_metrics,
            }
            report["results"].append(entry)
            print(
                f"[Integrity] {pol:8s} | {fname:15s} | shaEq={entry['sha256_equal']} | "
                f"geomEq={geom_match} | textSim={text_sim} | links={src_stats['link_annotations']}->{cand_stats['link_annotations']} | "
                f"outlines={src_stats['outline_items']}->{cand_stats['outline_items']}"
            )

    (out_dir / "integrity_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")

    compare_html = (
        "<!doctype html><html><head><meta charset='utf-8'><title>Slice 03 PDF Visual Review</title>"
        "<style>body{font-family:system-ui,sans-serif;margin:20px;background:#f7f7f9;}"
        ".card{background:#fff;border:1px solid #ddd;border-radius:8px;padding:16px;margin-bottom:20px;}"
        ".pair{display:grid;grid-template-columns:1fr 1fr;gap:12px;}"
        ".pair img{width:100%;border:1px solid #ccc;}</style></head><body>"
        "<h1>Slice 03 – PDF Before/After Visual Review (150 DPI)</h1>"
        "<p>Status: <b>PENDING HUMAN VISUAL REVIEW</b></p>"
        + "\n".join(html_cards)
        + "</body></html>"
    )
    (vis_dir / "compare.html").write_text(compare_html, encoding="utf-8")


if __name__ == "__main__":
    main()
