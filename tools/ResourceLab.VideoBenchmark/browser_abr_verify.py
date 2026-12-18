import argparse
import json
import os
import time
from pathlib import Path
from playwright.sync_api import sync_playwright


def upload_and_wait_job(
    page,
    base_url: str,
    file_path: Path,
    owner_scope: str,
    context_id: str,
    uploaded: list,
    persist_report,
) -> dict:
    # Use browser context API request (shares auth cookies)
    with open(file_path, "rb") as f:
        data_bytes = f.read()

    resp = page.request.post(
        f"{base_url}/resourcelab/videos/upload",
        multipart={
            "ownerScope": owner_scope,
            "contextId": context_id,
            "file": {
                "name": file_path.name,
                "mimeType": "video/mp4",
                "buffer": data_bytes,
            },
        },
        timeout=120_000,
    )
    assert resp.status in (200, 202), f"Upload {file_path.name} failed: HTTP {resp.status} {resp.text()}"
    body = resp.json()
    outcome = body["outcome"]
    resource_id = body["resourceId"]

    entry = {
        "file": file_path.name,
        "outcome": outcome,
        "createdByBenchmark": outcome == "QueuedNew",
        "ownerScope": owner_scope,
        "contextId": context_id,
        "resourceId": resource_id,
        "attachmentId": body.get("attachmentId"),
        "jobId": body.get("jobId"),
        "status": "Ready" if outcome in ("ReusedReady", "RestoredFromPendingDeletion") else "Reserved",
        "jobElapsedSec": 0.0,
    }
    uploaded.append(entry)
    # Persist immediately after reservation, before job polling, so interrupted runs remain cleanable.
    persist_report()

    if outcome in ("ReusedReady", "RestoredFromPendingDeletion"):
        return entry

    if outcome == "AlreadyPending":
        entry["status"] = "AlreadyPending"
        persist_report()
        raise RuntimeError(f"Upload {file_path.name} returned AlreadyPending (resourceId={resource_id}); refusing to wait/claim.")

    job_id = body["jobId"]
    t0 = time.time()
    while time.time() - t0 < 180:
        jr = page.request.get(f"{base_url}/resourcelab/videos/jobs/{job_id}")
        assert jr.status == 200, f"Job poll failed: HTTP {jr.status}"
        jb = jr.json()
        if jb["status"] == "Succeeded":
            entry["attachmentId"] = jb["attachmentId"]
            entry["status"] = "Succeeded"
            entry["jobElapsedSec"] = round(time.time() - t0, 2)
            persist_report()
            return entry
        if jb["status"] == "Failed":
            entry["status"] = "Failed"
            entry["jobElapsedSec"] = round(time.time() - t0, 2)
            persist_report()
            raise RuntimeError(f"Job {job_id} for {file_path.name} failed: {jb.get('errorSummary')}")
        time.sleep(1.5)

    entry["status"] = "TimedOut"
    entry["jobElapsedSec"] = round(time.time() - t0, 2)
    persist_report()
    raise TimeoutError(f"Timed out waiting for job {job_id} ({file_path.name})")


def install_player_hooks(page):
    page.evaluate("""() => {
        if (window.__benchHooksInstalled) return;
        window.__benchHooksInstalled = true;
        window.__benchEvents = [];
        window.__benchBuffering = [];
        let waitStart = null;
        const v = document.getElementById('hlsVideoElement');
        v.muted = true; // allow headless autoplay reliably while still decoding audio
        v.addEventListener('waiting', () => { waitStart = performance.now(); });
        v.addEventListener('playing', () => {
            if (waitStart !== null) {
                window.__benchBuffering.push(Math.round(performance.now() - waitStart));
                waitStart = null;
            }
        });
    }""")


def play_and_probe(page, attachment_id: str, label: str, play_seconds: float = 3.0) -> dict:
    page.evaluate("""() => {
        window.__benchBuffering = [];
        window.__benchLevels = [];
    }""")
    t_start = time.time()
    page.locator(f'[data-video-attachment-id="{attachment_id}"] button:has-text("Play HLS")').click()

    # Wait until activeHls has parsed manifest and video has played a bit
    page.wait_for_function("""() => {
        const v = document.getElementById('hlsVideoElement');
        return window.activeHls && activeHls.levels && activeHls.levels.length > 0 && v.readyState >= 3 && v.currentTime > 0.3;
    }""", timeout=20_000)
    startup_ms = round((time.time() - t_start) * 1000)

    time.sleep(play_seconds)
    info = page.evaluate("""() => {
        const v = document.getElementById('hlsVideoElement');
        const opts = Array.from(document.getElementById('hlsQualitySelect').options).map(o => o.textContent);
        const lvlIdx = activeHls.currentLevel;
        const lvlObj = lvlIdx >= 0 ? activeHls.levels[lvlIdx] : null;
        return {
            currentTime: Math.round(v.currentTime * 100) / 100,
            readyState: v.readyState,
            videoWidth: v.videoWidth,
            videoHeight: v.videoHeight,
            audioDecodedBytes: v.webkitAudioDecodedByteCount || 0,
            audioCodec: lvlObj ? (lvlObj.audioCodec || null) : (activeHls.levels[0]?.audioCodec || null),
            qualityOptions: opts,
            badgeText: document.getElementById('hlsLevelBadge').textContent,
            bufferingMs: window.__benchBuffering
        };
    }""")
    info["label"] = label
    info["startupMs"] = startup_ms
    return info


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", required=True)
    parser.add_argument("--assets-dir", required=True)
    parser.add_argument("--out-json", required=True)
    parser.add_argument("--owner-scope", default="LAB00002")
    args = parser.parse_args()

    base_url = args.base_url.rstrip("/")
    assets_dir = Path(args.assets_dir)
    owner_scope = args.owner_scope.strip()
    run_id = str(int(time.time()))
    context_id = f"bench-4e-{run_id}"

    hls_requests = []
    uploaded = []
    report = {
        "runId": run_id,
        "ownerScope": owner_scope,
        "contextId": context_id,
        "uploadedResources": uploaded,
    }

    def persist_report():
        Path(args.out_json).parent.mkdir(parents=True, exist_ok=True)
        Path(args.out_json).write_text(json.dumps(report, indent=2), encoding="utf-8")

    try:
        with sync_playwright() as p:
            browser = p.chromium.launch(headless=True)
            context = browser.new_context(viewport={"width": 1280, "height": 900})
            page = context.new_page()
            cdp = context.new_cdp_session(page)
            cdp.send("Network.enable")

            def on_response(resp):
                url = resp.url
                if "/resourcelab/videos/" in url and ("/hls/" in url or "/poster" in url):
                    cl = resp.headers.get("content-length")
                    hls_requests.append({
                        "url": url.replace(base_url, ""),
                        "status": resp.status,
                        "contentLengthBytes": int(cl) if cl and cl.isdigit() else 0,
                        "cacheControl": resp.headers.get("cache-control", ""),
                    })

            page.on("response", on_response)

            # 1. Login as owner@demo.local
            page.goto(f"{base_url}/Auth/Login", wait_until="networkidle")
            page.fill('input[name="Email"]', "owner@demo.local")
            page.fill('input[name="Password"]', "DemoUser!2026")
            page.click('button[type="submit"]')
            page.wait_for_url(f"{base_url}/**", timeout=15_000)

            # 2. Upload & wait for 4C worker on vid02, vid06, vid01
            for fname in ["vid02.mp4", "vid06.mp4", "vid01.mp4"]:
                u = upload_and_wait_job(
                    page,
                    base_url,
                    assets_dir / fname,
                    owner_scope,
                    context_id,
                    uploaded,
                    persist_report,
                )
                print(f"Uploaded & processed {fname}: outcome={u['outcome']}, att={u['attachmentId']}, jobElapsed={u['jobElapsedSec']}s")

            att_vid02 = uploaded[0]["attachmentId"]
            att_vid06 = uploaded[1]["attachmentId"]
            att_vid01 = uploaded[2]["attachmentId"]

            # 3. Open /ResourceLab -> Videos tab
            page.goto(f"{base_url}/ResourceLab", wait_until="networkidle")
            page.click('#videos-tab')
            page.wait_for_selector(f'[data-video-attachment-id="{att_vid02}"]', timeout=10_000)
            install_player_hooks(page)

            # Verify posters loaded (scroll/wait for lazy images)
            page.evaluate("() => document.querySelectorAll('#videos-pane img').forEach(img => img.scrollIntoView())")
            page.wait_for_function("""(ids) => ids.every(id => {
                const img = document.querySelector(`[data-video-attachment-id="${id}"] img`);
                return img && img.complete && img.naturalWidth > 0;
            })""", arg=[att_vid02, att_vid06, att_vid01], timeout=10_000)
            poster_ok = page.evaluate("""(ids) => ids.map(id => {
                const img = document.querySelector(`[data-video-attachment-id="${id}"] img`);
                return { id, complete: !!img?.complete, naturalWidth: img?.naturalWidth || 0 };
            })""", [att_vid02, att_vid06, att_vid01])

            # 4. Playback + Separate Audio + Seek on vid02.mp4
            vid02_play = play_and_probe(page, att_vid02, "vid02.mp4", play_seconds=2.5)
            page.evaluate("""() => {
                const v = document.getElementById('hlsVideoElement');
                v.currentTime = 20.0;
            }""")
            page.wait_for_function("() => document.getElementById('hlsVideoElement').currentTime >= 20.0 && document.getElementById('hlsVideoElement').readyState >= 3", timeout=15_000)
            time.sleep(1.5)
            vid02_seek_time = page.evaluate("() => Math.round(document.getElementById('hlsVideoElement').currentTime * 100) / 100")

            # 5. Portrait + Manual Quality Switch + Separate Audio on vid06.mp4
            vid06_play = play_and_probe(page, att_vid06, "vid06.mp4", play_seconds=2.0)
            vid06_indices = page.evaluate("""() => {
                const lvls = activeHls.levels.map((l, i) => ({ i, shortSide: Math.min(l.width, l.height) }));
                return {
                    low: lvls.find(x => x.shortSide === 360)?.i ?? 0,
                    high: lvls.find(x => x.shortSide === 720)?.i ?? 1
                };
            }""")
            page.select_option("#hlsQualitySelect", str(vid06_indices["low"]))
            time.sleep(2.0)
            vid06_manual_360 = page.evaluate("""() => ({
                badge: document.getElementById('hlsLevelBadge').textContent,
                currentLevel: activeHls.currentLevel,
                videoWidth: document.getElementById('hlsVideoElement').videoWidth,
                videoHeight: document.getElementById('hlsVideoElement').videoHeight
            })""")
            page.select_option("#hlsQualitySelect", str(vid06_indices["high"]))
            time.sleep(2.0)
            vid06_manual_720 = page.evaluate("""() => ({
                badge: document.getElementById('hlsLevelBadge').textContent,
                currentLevel: activeHls.currentLevel,
                videoWidth: document.getElementById('hlsVideoElement').videoWidth,
                videoHeight: document.getElementById('hlsVideoElement').videoHeight
            })""")

            # 6. No-Audio AV1 playback on vid01.mp4
            vid01_play = play_and_probe(page, att_vid01, "vid01.mp4", play_seconds=2.0)

            # 7. Automatic ABR switching under network throttling on vid02.mp4 (kept in Auto throughout!)
            hls_requests.clear()

            # Start fast (20 Mbps)
            cdp.send("Network.emulateNetworkConditions", {
                "offline": False,
                "latency": 20,
                "downloadThroughput": 2_500_000,
                "uploadThroughput": 1_000_000,
            })

            page.locator(f'[data-video-attachment-id="{att_vid02}"] button:has-text("Play HLS")').click()
            page.wait_for_function("() => window.activeHls && activeHls.levels && activeHls.levels.length === 2 && document.getElementById('hlsVideoElement').readyState >= 3", timeout=20_000)

            level_map = page.evaluate("""() => {
                const lvls = activeHls.levels.map((l, i) => ({ i, shortSide: Math.min(l.width, l.height) }));
                return {
                    low: lvls.find(x => x.shortSide === 360)?.i ?? 0,
                    high: lvls.find(x => x.shortSide === 720)?.i ?? 1
                };
            }""")
            low_idx = level_map["low"]
            high_idx = level_map["high"]

            page.evaluate("""() => {
                window.__abrSwitches = [];
                window.__abrBuffering = [];
                let waitAt = null;
                const v = document.getElementById('hlsVideoElement');
                v.muted = true;
                v.addEventListener('waiting', () => { waitAt = performance.now(); });
                v.addEventListener('playing', () => {
                    if (waitAt !== null) {
                        window.__abrBuffering.push({ tMs: Math.round(performance.now()), durMs: Math.round(performance.now() - waitAt) });
                        waitAt = null;
                    }
                });
                activeHls.on(Hls.Events.LEVEL_SWITCHED, (_, data) => {
                    const lvl = activeHls.levels[data.level];
                    window.__abrSwitches.push({
                        tMs: Math.round(performance.now()),
                        level: data.level,
                        autoEnabled: activeHls.autoLevelEnabled,
                        res: lvl ? `${lvl.width}x${lvl.height}` : ''
                    });
                });
            }""")

            time.sleep(2.5)
            fast_phase_level = page.evaluate("() => ({ auto: activeHls.autoLevelEnabled, currentLevel: activeHls.currentLevel, loadLevel: activeHls.loadLevel })")

            # Throttle to 1,400 kbps (175,000 B/s) with 100ms latency (between 360p ~951kbps and 720p ~2607kbps)
            # Seek to 24s to bypass initial fast buffer
            cdp.send("Network.emulateNetworkConditions", {
                "offline": False,
                "latency": 100,
                "downloadThroughput": 175_000,
                "uploadThroughput": 100_000,
            })
            page.evaluate("() => { document.getElementById('hlsVideoElement').currentTime = 24.0; }")

            downshifted = False
            for _ in range(20):
                time.sleep(1.0)
                st = page.evaluate("() => ({ currentLevel: activeHls.currentLevel, loadLevel: activeHls.loadLevel })")
                if st["currentLevel"] == low_idx and st["loadLevel"] == low_idx:
                    downshifted = True
                    break

            throttled_state = page.evaluate("() => ({ auto: activeHls.autoLevelEnabled, currentLevel: activeHls.currentLevel, loadLevel: activeHls.loadLevel, t: document.getElementById('hlsVideoElement').currentTime })")

            # Unthrottle back to 20 Mbps and seek to 48s
            cdp.send("Network.emulateNetworkConditions", {
                "offline": False,
                "latency": 20,
                "downloadThroughput": 2_500_000,
                "uploadThroughput": 1_000_000,
            })
            page.evaluate("() => { document.getElementById('hlsVideoElement').currentTime = 48.0; }")

            upshifted = False
            for _ in range(15):
                time.sleep(1.0)
                st = page.evaluate("() => ({ currentLevel: activeHls.currentLevel, loadLevel: activeHls.loadLevel })")
                if st["currentLevel"] == high_idx and st["loadLevel"] == high_idx:
                    upshifted = True
                    break

            abr_summary = page.evaluate("() => ({ switches: window.__abrSwitches, buffering: window.__abrBuffering, autoStillEnabled: activeHls.autoLevelEnabled })")

            browser.close()

        seg_720_reqs = [r for r in hls_requests if "/720p/seg" in r["url"]]
        seg_360_reqs = [r for r in hls_requests if "/360p/seg" in r["url"]]

        report = {
            "runId": run_id,
            "ownerScope": owner_scope,
            "contextId": context_id,
            "uploadedResources": uploaded,
            "posterChecks": poster_ok,
            "playbackChecks": {
                "vid02": vid02_play,
                "vid02SeekTime": vid02_seek_time,
                "vid06": vid06_play,
                "vid06Manual360": vid06_manual_360,
                "vid06Manual720": vid06_manual_720,
                "vid01NoAudio": vid01_play,
            },
            "abrThrottling": {
                "calibratedThrottleKbps": 1400,
                "fastPhaseInitial": fast_phase_level,
                "downshiftedTo360p": downshifted,
                "throttledState": throttled_state,
                "upshiftedTo720p": upshifted,
                "events": abr_summary,
                "totalHlsRequests": len(hls_requests),
                "sumContentLengthBytes": sum(r["contentLengthBytes"] for r in hls_requests),
                "transferMetricNote": "Sum of HTTP Content-Length response headers across observed HLS responses, not actual wire-transferred bytes.",
                "seg720Count": len(seg_720_reqs),
                "seg360Count": len(seg_360_reqs),
            },
        }
    finally:
        persist_report()
        print(f"Saved Phase B JSON: {args.out_json}")


if __name__ == "__main__":
    main()
