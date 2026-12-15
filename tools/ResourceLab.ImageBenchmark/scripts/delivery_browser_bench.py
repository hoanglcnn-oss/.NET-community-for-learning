import argparse
import json
import os
import re
import time
from datetime import datetime, timezone
from playwright.sync_api import sync_playwright


def launch_browser(p):
    for channel in (None, "chrome", "msedge"):
        try:
            if channel is None:
                return p.chromium.launch(headless=True), "chromium-bundled"
            return p.chromium.launch(headless=True, channel=channel), f"chromium-{channel}"
        except Exception:
            continue
    raise RuntimeError("Could not launch Chromium, Chrome, or Edge via Playwright.")


def classify_variant(url: str) -> str:
    if "/variants/thumbnail" in url:
        return "thumbnail"
    if "/variants/feed" in url:
        return "feed"
    if "/variants/full" in url:
        return "full"
    return "other"


def extract_attachment_id(url: str) -> str | None:
    m = re.search(r"/resourcelab/attachments/([0-9a-fA-F-]{36})/", url)
    return m.group(1).lower() if m else None


def wait_for_delivery_images(page, expected_ids: list[str]):
    t0 = time.perf_counter()
    page.click("#delivery-tab")
    page.wait_for_selector("#delivery-pane.show, #delivery-pane.active", timeout=10000)
    page.evaluate("""async (expected) => {
        const cards = Array.from(document.querySelectorAll('#delivery-pane [data-attachment-id]'));
        const targets = expected.length > 0
            ? cards.filter(c => expected.includes((c.getAttribute('data-attachment-id') || '').toLowerCase()))
            : cards;
        for (const c of targets) {
            c.scrollIntoView({ behavior: 'instant', block: 'center' });
            await new Promise(r => setTimeout(r, 80));
        }
        window.scrollTo(0, 0);
    }""", expected_ids)
    page.wait_for_function("""(expected) => {
        const cards = Array.from(document.querySelectorAll('#delivery-pane [data-attachment-id]'));
        const targets = expected.length > 0
            ? cards.filter(c => expected.includes((c.getAttribute('data-attachment-id') || '').toLowerCase()))
            : cards;
        if (targets.length === 0) return false;
        return targets.every(c => {
            const i = c.querySelector('img');
            return i && i.complete && i.naturalWidth > 0;
        });
    }""", arg=expected_ids, timeout=25000)
    return round((time.perf_counter() - t0) * 1000, 2)


def collect_page_telemetry(page, expected_ids: list[str]):
    return page.evaluate("""(expected) => {
        const cards = Array.from(document.querySelectorAll('#delivery-pane [data-attachment-id]'));
        const targets = expected.length > 0
            ? cards.filter(c => expected.includes((c.getAttribute('data-attachment-id') || '').toLowerCase()))
            : cards;
        const imgs = targets.map(c => {
            const i = c.querySelector('img');
            return {
                attachmentId: (c.getAttribute('data-attachment-id') || '').toLowerCase(),
                alt: i.alt,
                srcAttr: i.getAttribute('src'),
                srcsetAttr: i.getAttribute('srcset'),
                sizesAttr: i.getAttribute('sizes'),
                currentSrc: i.currentSrc,
                naturalWidth: i.naturalWidth,
                naturalHeight: i.naturalHeight,
                clientWidth: Math.round(i.getBoundingClientRect().width),
                clientHeight: Math.round(i.getBoundingClientRect().height)
            };
        });
        const resources = performance.getEntriesByType('resource')
            .filter(e => {
                if (!e.name.includes('/resourcelab/attachments/')) return false;
                if (expected.length === 0) return true;
                return expected.some(id => e.name.toLowerCase().includes(id));
            })
            .map(e => ({
                name: e.name,
                initiatorType: e.initiatorType,
                transferSize: e.transferSize,
                encodedBodySize: e.encodedBodySize,
                decodedBodySize: e.decodedBodySize,
                durationMs: Math.round(e.duration * 100) / 100
            }));
        return {
            viewport: {
                innerWidth: window.innerWidth,
                innerHeight: window.innerHeight,
                devicePixelRatio: window.devicePixelRatio
            },
            images: imgs,
            resources: resources
        };
    }""", expected_ids)


def login(page, base_url: str) -> float:
    t0 = time.perf_counter()
    page.goto(f"{base_url}/Auth/Login", wait_until="domcontentloaded")
    page.wait_for_selector("main input[name='Email'], main #Email", timeout=10000)
    page.fill("main input[name='Email'], main #Email", "owner@demo.local")
    page.fill("main input[name='Password'], main #Password", "DemoUser!2026")
    page.locator("main button[type='submit']").first.click()
    page.wait_for_url(lambda url: "/Auth/Login" not in url, timeout=15000)
    return round((time.perf_counter() - t0) * 1000, 2)


def run_scenario(browser, base_url: str, name: str, width: int, height: int, dpr: float, expected_ids: list[str], run_warm: bool):
    context = browser.new_context(viewport={"width": width, "height": height}, device_scale_factor=dpr)
    page = context.new_page()

    cold_responses = []
    warm_responses = []
    phase = {"current": "cold"}

    def on_response(resp):
        if "/resourcelab/attachments/" in resp.url:
            att_id = extract_attachment_id(resp.url)
            if expected_ids and (att_id is None or att_id not in expected_ids):
                return
            entry = {
                "url": resp.url,
                "attachmentId": att_id,
                "variantRole": classify_variant(resp.url),
                "status": resp.status,
                "cacheControl": resp.headers.get("cache-control"),
                "contentType": resp.headers.get("content-type"),
            }
            if phase["current"] == "cold":
                cold_responses.append(entry)
            else:
                warm_responses.append(entry)

    page.on("response", on_response)

    login_ms = login(page, base_url)
    t_nav = time.perf_counter()
    page.goto(f"{base_url}/ResourceLab", wait_until="domcontentloaded")
    page.wait_for_selector("#delivery-tab", timeout=10000)
    nav_ms = round((time.perf_counter() - t_nav) * 1000, 2)

    t_cold = time.perf_counter()
    lazy_ms = wait_for_delivery_images(page, expected_ids)
    cold_telemetry = collect_page_telemetry(page, expected_ids)
    cold_ms = round((time.perf_counter() - t_cold) * 1000, 2)

    warm_block = None
    warm_ms = 0.0
    if run_warm:
        phase["current"] = "warm"
        t_warm = time.perf_counter()
        page.reload(wait_until="domcontentloaded")
        page.wait_for_selector("#delivery-tab", timeout=10000)
        wait_for_delivery_images(page, expected_ids)
        warm_telemetry = collect_page_telemetry(page, expected_ids)
        warm_ms = round((time.perf_counter() - t_warm) * 1000, 2)
        warm_block = {
            "telemetry": warm_telemetry,
            "networkResponsesCount": len(warm_responses),
            "totalTransferSizeBytes": sum(r["transferSize"] for r in warm_telemetry["resources"]),
            "totalEncodedBodySizeBytes": sum(r["encodedBodySize"] for r in warm_telemetry["resources"]),
            "zeroTransferResourceCount": sum(1 for r in warm_telemetry["resources"] if r["transferSize"] == 0)
        }

    context.close()

    return {
        "scenario": name,
        "configuredViewport": {"width": width, "height": height},
        "configuredDpr": dpr,
        "timingMs": {
            "loginMs": login_ms,
            "navigationMs": nav_ms,
            "lazyLoadMs": lazy_ms,
            "coldCollectionMs": cold_ms,
            "warmCollectionMs": warm_ms
        },
        "cold": {
            "telemetry": cold_telemetry,
            "networkResponsesCount": len(cold_responses),
            "fullVariantRequestsCount": sum(1 for r in cold_responses if r["variantRole"] == "full"),
            "feedVariantRequestsCount": sum(1 for r in cold_responses if r["variantRole"] == "feed"),
            "thumbnailVariantRequestsCount": sum(1 for r in cold_responses if r["variantRole"] == "thumbnail"),
            "totalTransferSizeBytes": sum(r["transferSize"] for r in cold_telemetry["resources"]),
            "totalEncodedBodySizeBytes": sum(r["encodedBodySize"] for r in cold_telemetry["resources"]),
            "responses": cold_responses
        },
        "warm": warm_block
    }


def run_full_view_check(browser, base_url: str, expected_ids: list[str]):
    t0 = time.perf_counter()
    context = browser.new_context(viewport={"width": 1440, "height": 900}, device_scale_factor=1)
    page = context.new_page()
    login(page, base_url)
    page.goto(f"{base_url}/ResourceLab", wait_until="domcontentloaded")
    wait_for_delivery_images(page, expected_ids)

    links = page.evaluate("""(expected) => {
        const cards = Array.from(document.querySelectorAll('#delivery-pane [data-attachment-id]'));
        const targets = expected.length > 0
            ? cards.filter(c => expected.includes((c.getAttribute('data-attachment-id') || '').toLowerCase()))
            : cards;
        return targets.map(card => {
            const img = card.querySelector('img');
            const a = card.querySelector('a[href*="/variants/full"]');
            return {
                attachmentId: (card.getAttribute('data-attachment-id') || '').toLowerCase(),
                alt: img ? img.alt : '',
                fullHref: a ? a.getAttribute('href') : null
            };
        });
    }""", expected_ids)

    targets = [x for x in links if x["fullHref"] and ("IMG-01" in x["alt"] or "IMG-04" in x["alt"] or "IMG-05" in x["alt"])]
    results = []
    for t in targets:
        full_url = f"{base_url}{t['fullHref']}"
        resp = page.goto(full_url, wait_until="domcontentloaded")
        page.wait_for_function("() => { const i = document.querySelector('img'); return i && i.complete && i.naturalWidth > 0; }", timeout=15000)
        info = page.evaluate("""() => {
            const img = document.querySelector('img');
            const nav = performance.getEntriesByType('navigation')[0];
            return {
                naturalWidth: img ? img.naturalWidth : 0,
                naturalHeight: img ? img.naturalHeight : 0,
                transferSize: nav ? nav.transferSize : null,
                encodedBodySize: nav ? nav.encodedBodySize : null,
                decodedBodySize: nav ? nav.decodedBodySize : null,
                durationMs: nav ? Math.round(nav.duration * 100) / 100 : null
            };
        }""")
        results.append({
            "attachmentId": t["attachmentId"],
            "alt": t["alt"],
            "path": t["fullHref"],
            "status": resp.status if resp else None,
            "contentType": resp.headers.get("content-type") if resp else None,
            "cacheControl": resp.headers.get("cache-control") if resp else None,
            **info
        })

    context.close()
    return results, round((time.perf_counter() - t0) * 1000, 2)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", default="http://localhost:5200")
    parser.add_argument("--output", required=True)
    parser.add_argument("--mode", choices=["smoke", "full"], default="full")
    parser.add_argument("--expected-attachments", default="")
    args = parser.parse_args()

    expected_ids = [x.strip().lower() for x in args.expected_attachments.split(",") if x.strip()]
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)

    with sync_playwright() as p:
        t_launch = time.perf_counter()
        browser, engine_label = launch_browser(p)
        launch_ms = round((time.perf_counter() - t_launch) * 1000, 2)
        try:
            if args.mode == "smoke":
                scenarios = [
                    run_scenario(browser, args.base_url, "mobile_390x844_dpr1", 390, 844, 1, expected_ids, run_warm=False),
                    run_scenario(browser, args.base_url, "desktop_1440x900_dpr2", 1440, 900, 2, expected_ids, run_warm=False),
                ]
            else:
                scenarios = [
                    run_scenario(browser, args.base_url, "mobile_390x844_dpr1", 390, 844, 1, expected_ids, run_warm=True),
                    run_scenario(browser, args.base_url, "mobile_390x844_dpr2", 390, 844, 2, expected_ids, run_warm=True),
                    run_scenario(browser, args.base_url, "desktop_1440x900_dpr1", 1440, 900, 1, expected_ids, run_warm=True),
                    run_scenario(browser, args.base_url, "desktop_1440x900_dpr2", 1440, 900, 2, expected_ids, run_warm=True),
                ]
            full_view, full_view_ms = run_full_view_check(browser, args.base_url, expected_ids)
        finally:
            browser.close()

    payload = {
        "capturedAtUtc": datetime.now(timezone.utc).isoformat(),
        "baseUrl": args.base_url,
        "mode": args.mode,
        "browserEngine": engine_label,
        "expectedAttachmentIds": expected_ids,
        "browserLaunchMs": launch_ms,
        "fullViewMs": full_view_ms,
        "scenarios": scenarios,
        "fullView": full_view
    }
    with open(args.output, "w", encoding="utf-8") as f:
        json.dump(payload, f, indent=2)
    print(f"Delivery benchmark ({args.mode}) saved to {args.output} using {engine_label}")


if __name__ == "__main__":
    main()
