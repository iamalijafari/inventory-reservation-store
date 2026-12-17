"""Run against a fresh, disposable shop with sample-001 stocked at three."""
import os
from playwright.sync_api import sync_playwright, expect

url = os.getenv("ORDERS_URL", "http://127.0.0.1:5080")
with sync_playwright() as p:
    browser = p.chromium.launch(executable_path=os.getenv("CHROMIUM_PATH"), args=["--no-sandbox"])
    desktop = browser.new_page(viewport={"width": 1280, "height": 800})
    mobile = browser.new_page(viewport={"width": 320, "height": 680})
    for page in (desktop, mobile):
        page.goto(url)
        expect(page.locator("#stock")).to_have_text("3 available")
        assert page.evaluate("document.documentElement.scrollWidth <= innerWidth")
        page.keyboard.press("Tab")
        expect(page.get_by_text("Skip to product")).to_be_focused()
    def interrupt(route):
        assert mobile.locator("#reserve").is_disabled()
        assert mobile.locator("#qty").is_disabled()
        assert "Reserving" in mobile.locator("#message").inner_text()
        route.abort()

    mobile.route("**/attempts", interrupt)
    mobile.get_by_label("Quantity").fill("3")
    mobile.get_by_role("button", name="Reserve journal").click()
    expect(mobile.locator("#message")).to_contain_text("Connection interrupted")
    mobile.unroute("**/attempts")
    submissions = []
    reads = []
    mobile.on("request", lambda req: submissions.append(req.post_data_json["attemptId"])
              if req.method == "POST" and req.url.endswith("/attempts") else None)

    def pending(route):
        reads.append(route.request.url)
        route.fulfill(json={"status": "pending"})

    # Hold the status response pending while the real Orders submission completes.
    mobile.route("**/attempts/*", pending)
    mobile.get_by_role("button", name="Try again").click()
    check = mobile.get_by_role("button", name="Check again")
    expect(check).to_be_visible(timeout=10000)
    assert len(submissions) == 1 and len(reads) == 8
    assert all(path.endswith("/" + submissions[0]) for path in reads)
    mobile.wait_for_timeout(650)
    assert len(reads) == 8
    mobile.unroute("**/attempts/*")
    check.click()
    expect(mobile.locator("#message")).to_contain_text("Reserved 3")
    assert len(submissions) == 1
    print("PASS bounded pending polling and GET-only Check again for original attempt")
    expect(mobile.locator("#stock")).to_have_text("Sold out")
    desktop.get_by_role("button", name="Reserve journal").click()
    expect(desktop.locator("#message")).to_contain_text("Another shopper")
    expect(desktop.locator("#stock")).to_have_text("Sold out")
    expect(desktop.get_by_role("button",name="Reserve journal")).to_be_disabled()
    print("PASS desktop 1280px and mobile 320px, keyboard focus, network retry, reservation, stale-stock conflict and refreshed availability")
    browser.close()
