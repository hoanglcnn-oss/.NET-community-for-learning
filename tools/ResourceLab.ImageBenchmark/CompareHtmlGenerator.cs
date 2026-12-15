using System.Net;
using System.Text;

namespace ResourceLab.ImageBenchmark;

public static class CompareHtmlGenerator
{
    public static string Generate(IReadOnlyList<ImageStorageResult> results)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>ResourceLab Slice 02 – Visual Quality Before/After Review</title>
<style>
  :root { color-scheme: light dark; font-family: system-ui, -apple-system, Segoe UI, sans-serif; }
  body { margin: 24px; background: #0f1115; color: #e6e8ec; }
  h1, h2 { margin: 0 0 8px; }
  .note { color: #9aa4b2; font-size: 14px; margin-bottom: 20px; }
  .toolbar { display: flex; gap: 12px; align-items: center; margin-bottom: 20px; flex-wrap: wrap; }
  button { padding: 8px 12px; border-radius: 6px; border: 1px solid #3a4252; background: #1d222b; color: #fff; cursor: pointer; }
  button.active { background: #2563eb; border-color: #3b82f6; }
  .case { border: 1px solid #262c38; border-radius: 10px; padding: 16px; margin-bottom: 24px; background: #161a22; }
  .case-header { display: flex; justify-content: space-between; align-items: baseline; flex-wrap: wrap; gap: 8px; margin-bottom: 12px; }
  .meta { font-size: 13px; color: #9aa4b2; }
  .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(260px, 1fr)); gap: 12px; }
  .card { border: 1px solid #2a3140; border-radius: 8px; padding: 10px; background: #11141b; }
  .card h3 { font-size: 14px; margin: 0 0 6px; }
  .img-wrap { overflow: auto; max-height: 520px; border-radius: 6px; border: 1px solid #262c38; display: flex; align-items: center; justify-content: center; background: #0b0d12; padding: 6px; }
  .img-wrap.checker {
    background-image: linear-gradient(45deg, #2a2f3a 25%, transparent 25%), linear-gradient(-45deg, #2a2f3a 25%, transparent 25%), linear-gradient(45deg, transparent 75%, #2a2f3a 75%), linear-gradient(-45deg, transparent 75%, #2a2f3a 75%);
    background-size: 16px 16px;
    background-position: 0 0, 0 8px, 8px -8px, -8px 0;
    background-color: #1a1e26;
  }
  img { display: block; max-width: 100%; height: auto; }
  body.zoom-1to1 img { max-width: none; }
  .neg { color: #f87171; }
  .pos { color: #4ade80; }
</style>
</head>
<body>
  <h1>Slice 02 – Visual Quality Before/After Review (PENDING REVIEW)</h1>
  <div class="note">
    So sánh trực tiếp Source gốc với 3 WebP variants (<code>thumbnail 320/Q75</code>, <code>feed 960/Q80</code>, <code>full 2560/Q90</code>).
    Kiểm tra: detail/artifacts (IMG-01), aspect/orientation (IMG-02), text readability (IMG-03), alpha/edges (IMG-04), no-upscale (IMG-05), re-encode overhead (IMG-06).
  </div>
  <div class="toolbar">
    <button id="btnFit" class="active" onclick="setZoom(false)">Fit to Card</button>
    <button id="btn1to1" onclick="setZoom(true)">1:1 Native Pixels (Scrollable)</button>
    <button id="btnChecker" onclick="toggleChecker()">Toggle Checkerboard Alpha</button>
  </div>
""");

        foreach (var r in results)
        {
            var savingClass = r.StorageSavingPercent >= 0 ? "pos" : "neg";
            var srcRel = $"{WebUtility.HtmlEncode(r.Id)}/source{WebUtility.HtmlEncode(Path.GetExtension(r.FileName))}";
            sb.AppendLine($"""
  <section class="case" id="{WebUtility.HtmlEncode(r.Id)}">
    <div class="case-header">
      <h2>{WebUtility.HtmlEncode(r.Id)} — {WebUtility.HtmlEncode(r.FileName)}</h2>
      <div class="meta">
        Source: {WebUtility.HtmlEncode(r.ActualSourceFormat)} | {r.OrientedWidth}×{r.OrientedHeight} | {FormatBytes(r.SourceBytes)} | Alpha={r.HasAlpha} |
        Total Variants: {FormatBytes(r.TotalStoredBytes)} (<span class="{savingClass}">{r.StorageSavingPercent:+0.00;-0.00;0.00}%</span>)
      </div>
    </div>
    <div class="grid">
      <div class="card">
        <h3>Source ({WebUtility.HtmlEncode(r.ActualSourceFormat)})</h3>
        <div class="meta">{r.OrientedWidth}×{r.OrientedHeight} | {FormatBytes(r.SourceBytes)}</div>
        <div class="img-wrap {(r.HasAlpha ? "checker" : "")}">
          <img src="{srcRel}" alt="{WebUtility.HtmlEncode(r.Id)} source" />
        </div>
      </div>
""");

            foreach (var v in r.Variants.OrderByDescending(x => x.Width))
            {
                var vRel = $"{WebUtility.HtmlEncode(r.Id)}/{WebUtility.HtmlEncode(v.ObjectPath)}";
                var pct = (1.0 - (double)v.SizeBytes / r.SourceBytes) * 100.0;
                sb.AppendLine($"""
      <div class="card">
        <h3>{WebUtility.HtmlEncode(v.Role)} (WebP Q{v.Quality})</h3>
        <div class="meta">{v.Width}×{v.Height} | {FormatBytes(v.SizeBytes)} ({pct:+0.0;-0.0;0.0}% vs src)</div>
        <div class="img-wrap {(r.HasAlpha ? "checker" : "")}">
          <img src="{vRel}" alt="{WebUtility.HtmlEncode(r.Id)} {WebUtility.HtmlEncode(v.Role)}" />
        </div>
      </div>
""");
            }

            sb.AppendLine("    </div>\n  </section>");
        }

        sb.AppendLine("""
<script>
  function setZoom(oneToOne) {
    document.body.classList.toggle('zoom-1to1', oneToOne);
    document.getElementById('btnFit').classList.toggle('active', !oneToOne);
    document.getElementById('btn1to1').classList.toggle('active', oneToOne);
  }
  function toggleChecker() {
    document.querySelectorAll('.img-wrap').forEach(el => el.classList.toggle('checker'));
  }
</script>
</body>
</html>
""");
        return sb.ToString();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F2} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
