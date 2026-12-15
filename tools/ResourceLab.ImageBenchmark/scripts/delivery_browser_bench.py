import argparse
import json
import os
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


def wait_for_delivery_images(page):
    page.click("#delivery-tab")
    page.wait_for_selector("#delivery-pane.show, #delivery-pane.active", timeout=10000)
    page.evaluate("""async () => {
        const step = 300;
        for (let y = 0; y <= document.body.scrollHeight + 400; y += step) {
            window.scrollTo(0, y);
            await new Promise(r => setTimeout(r, 120));
        }
        window.scrollTo(0, 0);
    }""")
    page.wait_for_function("""() => {
        const imgs = Array.from(document.querySelectorAll('#delivery-pane img'));
        return imgs.length > 0 && imgs.every(i => i.complete && i.naturalWidth > 0);
    }""", timeout=25000)


def collect_page_telemetry(page):
    return page.evaluate("""() => {
        const imgs = Array.from(document.querySelectorAll('#delivery-pane img')).map(i => ({
            alt: i.alt,
            srcAttr: i.getAttribute('src'),
            srcsetAttr: i.getAttribute('srcset'),
            sizesAttr: i.getAttribute('sizes'),
            currentSrc: i.currentSrc,
            naturalWidth: i.naturalWidth,
            naturalHeight: i.naturalHeight,
            clientWidth: Math.round(i.getBoundingClientRect().width),
            clientHeight: Math.round(i.getBoundingClientRect().height)
        }));
        const resources = performance.getEntriesByType('resource')
            .filter(e => e.name.includes('/resourcelab/attachments/'))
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
    }""")


def login(page, base_url: str):
    page.goto(f"{base_url}/Auth/Login", wait_until="networkidle")
    page.fill("main input[name='Email'], main #Email", "owner@demo.local")
    page.fill("main input[name='Password'], main #Password", "DemoUser!2026")
    page.locator("main button[type='submit']").first.click()
    page.wait_for_load_state("networkidle")


def run_scenario(browser, base_url: str, name: str, width: int, height: int, dpr: float):
    context = browser.new_context(viewport={"width": width, "height": height}, device_scale_factor=dpr)
    page = context.new_page()

    cold_responses = []
    warm_responses = []
    phase = {"current": "cold"}

    def on_response(resp):
        if "/resourcelab/attachments/" in resp.url:
            entry = {
                "url": resp.url,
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

    login(page, base_url)
    page.goto(f"{base_url}/ResourceLab", wait_until="networkidle")
    wait_for_delivery_images(page)
    cold_telemetry = collect_page_telemetry(page)

    phase["current"] = "warm"
    page.reload(wait_until="networkidle")
    wait_for_delivery_images(page)
    warm_telemetry = collect_page_telemetry(page)

    context.close()

    return {
        "scenario": name,
        "configuredViewport": {"width": width, "height": height},
        "configuredDpr": dpr,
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
        "warm": {
            "telemetry": warm_telemetry,
            "networkResponsesCount": len(warm_responses),
            "totalTransferSizeBytes": sum(r["transferSize"] for r in warm_telemetry["resources"]),
            "totalEncodedBodySizeBytes": sum(r["encodedBodySize"] for r in warm_telemetry["resources"]),
            "zeroTransferResourceCount": sum(1 for r in warm_telemetry["resources"] if r["transferSize"] == 0)
        }
    }


def run_full_view_check(browser, base_url: str):
    context = browser.new_context(viewport={"width": 1440, "height": 900}, device_scale_factor=1)
    page = context.new_page()
    login(page, base_url)
    page.goto(f"{base_url}/ResourceLab", wait_until="networkidle")
    wait_for_delivery_images(page)

    links = page.evaluate("""() => {
        return Array.from(document.querySelectorAll('#delivery-pane .card')).map(card => {
            const img = card.querySelector('img');
            const a = card.querySelector('a[href*="/variants/full"]');
            return { alt: img ? img.alt : '', fullHref: a ? a.getAttribute('href') : null };
        });
    }""")

    targets = [x for x in links if x["fullHref"] and ("IMG-01" in x["alt"] or "IMG-04" in x["alt"])]
    results = []
    for t in targets:
        full_url = f"{base_url}{t['fullHref']}"
        resp = page.goto(full_url, wait_until="networkidle")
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
            "alt": t["alt"],
            "path": t["fullHref"],
            "status": resp.status if resp else None,
            "contentType": resp.headers.get("content-type") if resp else None,
            "cacheControl": resp.headers.get("cache-control") if resp else None,
            **info
        })

    context.close()
    return results


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base-url", default="http://localhost:5200")
    parser.add_argument("--output", required=True)
    args = parser.parse_args()

    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)

    with sync_playwright() as p:
        browser, engine_label = launch_browser(p)
        try:
            scenarios = [
                run_scenario(browser, args.base_url, "mobile_390x844_dpr1", 390, 844, 1),
                run_scenario(browser, args.base_url, "mobile_390x844_dpr2", 390, 844, 2),
                run_scenario(browser, args.base_url, "desktop_1440x900_dpr1", 1440, 900, 1),
                run_scenario(browser, args.base_url, "desktop_1440x900_dpr2", 1440, 900, 2),
            ]
            full_view = run_full_view_check(browser, args.base_url)
        finally:
            browser.close()

    payload = {
        "capturedAtUtc": datetime.now(timezone.utc).isoformat(),
        "baseUrl": args.base_url,
        "browserEngine": engine_label,
        "scenarios": scenarios,
        "fullView": full_view
    }
    with open(args.output, "w", encoding="utf-8") as f:
        json.dump(payload, f, indent=2)
    print(f"Delivery benchmark saved to {args.output} using {engine_label}")


if __name__ == "__main__":
    main()
