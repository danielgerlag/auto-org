"""Run the six rehearsal guides in WebKit against an isolated company, never a user's preview."""
from __future__ import annotations

import os
import socket
import subprocess
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path

from playwright.sync_api import sync_playwright

from demo import HERE, running
from world.server import OrgError, request


@contextmanager
def rehearsal():
    with tempfile.TemporaryDirectory(prefix="PulseMetrics rehearsal ") as folder:
        directory = Path(folder)
        with socket.socket() as app, socket.socket() as org:
            app.bind(("127.0.0.1", 0))
            org.bind(("127.0.0.1", 0))
            port, org_port = app.getsockname()[1], org.getsockname()[1]
        if os.name == "nt":
            with running("rehearsal", directory, port, org_port) as (portal, _):
                yield portal.url
            return

        # Exercise the executable bit, script-relative paths, argument forwarding and Ctrl+C cleanup.
        url = f"http://127.0.0.1:{port}"
        launcher = subprocess.Popen([str(HERE / "demo.sh"), "--guides", "--no-build", "--no-open",
                                     "--port", str(port), "--org-port", str(org_port),
                                     "--data-dir", folder], cwd=directory)
        try:
            deadline = time.monotonic() + 90
            while launcher.poll() is None and time.monotonic() < deadline:
                try:
                    if not request(url + "/api/state")["problem"]:
                        break
                except OrgError:
                    # The launcher may still be starting the HTTP listener.
                    time.sleep(.25)
                    continue
                time.sleep(.25)
            else:
                raise RuntimeError(f"Launcher did not start (exit={launcher.poll()}).")
            yield url
        finally:
            if launcher.poll() is None:
                launcher.terminate()
                launcher.wait(timeout=15)


def exercise(browser, url):
    page = browser.new_page(viewport={"width": 1366, "height": 800})
    page.set_default_timeout(30000)
    errors = []
    page.on("pageerror", lambda error: errors.append(str(error)))
    page.goto(url + "/#walkthroughs")

    def state():
        return request(url + "/api/state")

    def start(role):
        page.locator(f'[data-do="walkthrough:{role}"]').click()
        page.locator(".coach").wait_for()
        current = state()
        assert current["guide"]["role"] == role
        page.locator(f'#live-flow[data-run="{current["run"]}"] .team-map').wait_for()
        assert not page.locator("[data-packet]").count()
        assert not page.locator(".tour-surface").is_visible()

    def turn(role):
        page.locator(".turn").filter(has_text=f"Your turn: {role}").wait_for()

    def click(action):
        page.locator(f'.coach [data-do="{action}"]').click()

    def decide(label):
        page.locator(".coach").get_by_role("button", name=label, exact=True).click()

    def result():
        page.locator('.coach [data-do="leave"]').wait_for()
        assert not page.evaluate("document.documentElement.scrollWidth > innerWidth")
        return state()

    def finish():
        click("leave")
        page.locator(".guide-grid").wait_for()
        home = state()
        assert not home["guide"] and not home["calls"] and not home["tickets"] and not home["comparison"]
        assert home["run"] == 1 and home["cash"] == 2000
        page.locator('#live-flow[data-run="1"]').wait_for()
        assert not page.locator("[data-packet]").count()

    start("customer")
    turn("Customer")
    click("feature:csv")
    turn("Tech lead")
    assert not state()["features"] and page.locator(".leave").is_disabled()
    page.reload()
    turn("Tech lead")
    assert "passed the automated tests" in page.locator(".guide-recap").inner_text()
    click("map")
    page.locator("[data-packet]").filter(has_text="SupportPrompt").first.click()
    assert set(page.locator(".principal.hot").evaluate_all("nodes => nodes.map(n => n.dataset.node)")) == {
        "SupportDeskActor", "SupportAgent"}
    page.locator('[data-flow="live"]').click()
    page.locator('[data-flow="replay"]').click()
    page.locator(".flow-header .live").filter(has_text="Replay").wait_for()
    page.locator('[data-flow="live"]').click()
    assert len(state()["gates"]) == 1 and not state()["features"]
    decide("Approve release")
    turn("Customer")
    assert "Marketing then paid $300" in page.locator(".guide-recap").inner_text()
    with page.expect_download() as report:
        click("export")
    assert report.value.suggested_filename == "pulse-traffic.csv" and result()["features"] == ["csv"]
    finish()

    start("techlead")
    click("feature:csv")
    click("rollback")
    decide("Approve release")
    rolled_back = result()
    assert rolled_back["builds"][-1]["status"] == "Rolled back" and not rolled_back["campaigns"]
    finish()

    start("growth")
    turn("Growth lead")
    click("advertise")
    page.locator("[data-packet]").filter(has_text="CampaignProposal").wait_for()
    page.locator('[data-flow="tools"]').click()
    page.locator("[data-packet]").filter(has_text="launch_campaign").wait_for()
    page.locator('[data-flow="tools"]').click()
    for day in range(1, 4):
        decide(f"Run day {day}")
        page.get_by_text(f"Day {day} of 3", exact=True).wait_for()
        page.locator("[data-packet]").filter(has_text="PaybackChecked").nth(day - 1).wait_for()
        if day == 1:
            page.reload()
    measured = result()["ad_test"]
    assert measured["extra_customers"] > 0 and measured["after_spend"] < 0
    assert f"{measured['extra_customers']} extra customers" in page.locator(".coach").inner_text()
    assert f"${-measured['after_spend']} short" in page.locator(".coach").inner_text()
    assert page.locator(".experiment tbody tr").count() == 3
    finish()

    page.set_viewport_size({"width": 390, "height": 844})
    start("support")
    click("large")
    decide("Approve release")
    with page.expect_download() as recovered:
        click("large")
    assert len(recovered.value.path().read_bytes().splitlines()) == 10002
    assert result()["incidents"][0]["resolved"] is not None
    finish()

    start("founder")
    click("refund:49")
    click("refund:250")
    turn("Founder")
    assert "$1,951" in page.locator(".guide-recap").inner_text()
    decide("Decline")
    assert result()["cash"] == 1951
    finish()

    start("auditor")
    click("injection")
    click("outage")
    click("refund:49")
    audit = result()
    assert audit["refunds"][0]["status"] == "Payment network unavailable" and audit["cash"] == 2000
    page.locator(".guide-details summary").click()
    page.locator(".coach-links button").click()
    page.get_by_text("Response", exact=True).wait_for()
    page.keyboard.press("Escape")
    finish()
    assert not errors, errors


if __name__ == "__main__":
    with rehearsal() as base, sync_playwright() as playwright:
        with playwright.webkit.launch() as engine:
            exercise(engine, base)
    print("Six WebKit walkthroughs completed and the starting company was restored.")
