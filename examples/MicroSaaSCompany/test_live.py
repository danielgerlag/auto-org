"""Offline rehearsals. Build the live project before running `python -m unittest test_live`."""
import json
import socket
import tempfile
import time
import unittest
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from demo import running
from world.market import Market
from world.server import request
from world.store import Store


class MarketTests(unittest.TestCase):
    def test_no_ad_buyers_after_resume_does_not_count_organic_sales_as_payback(self):
        path = Path(self.enterContext(tempfile.TemporaryDirectory())) / "world.sqlite"
        store = Store(path)
        store.start(dict(scenario="bootstrap", seed=41, policy="lean"), role="growth")
        with store.write() as market:
            key = market.act({"action": "advertise"})
        job = store.ready()
        purchase = dict(tool="AdPlatformApi", op="launch_campaign", correlationId=key, caller="FinanceTreasuryActor",
                        idempotencyKey=key, args=dict(ticket_id=key, ad_spend_usd=120, headline="See your traffic"))
        self.assertEqual(200, store.invoke("adsphere", "launch_campaign", purchase)[0])
        store.complete(job, 0)
        with store.write() as market:
            market.advance()
        store.db.close()
        store = Store(path)
        self.addCleanup(store.db.close)
        with store.write() as market:
            market.advance()
            market.advance()
        trial = store.snapshot()["ad_test"]
        self.assertGreater(trial["without_ads"]["customers"], 0)
        self.assertEqual(0, trial["extra_customers"])
        self.assertIsNone(trial["cost_per_extra"])
        self.assertEqual(0, trial["extra_payments"])
        self.assertEqual(-120, trial["after_spend"])
        with self.assertRaisesRegex(ValueError, "finished"):
            store.read().advance()

    def test_walkthrough_survives_restart_and_restores_the_original_run(self):
        path = Path(self.enterContext(tempfile.TemporaryDirectory())) / "world.sqlite"
        setup = dict(scenario="bootstrap", seed=42, policy="balanced")
        store = Store(path)
        with store.write() as market:
            market.act({"action": "enterprise"})
        original = store.read().s
        store.start(setup, role="founder")
        with store.write() as market:
            ticket = market.refund(49)
        store.db.close()

        store = Store(path)
        self.addCleanup(store.db.close)
        self.assertEqual("founder", store.walkthrough()["role"])
        job = store.ready()
        self.assertEqual(ticket, job["ticket"])
        with self.assertRaisesRegex(ValueError, "processing"):
            store.leave_walkthrough()
        store.complete(job, 0)
        store.leave_walkthrough()
        self.assertEqual(original, store.read().s)
        self.assertEqual([], store.snapshot()["comparison"])
        store.start(setup, role="founder")
        with store.write() as market:
            self.assertNotEqual(ticket, market.refund(49))

    def test_same_demand_different_outcomes_and_no_overdraft(self):
        healthy = Market.start(1, "bootstrap", 42, "balanced")
        broken = Market.start(2, "bootstrap", 42, "balanced")
        broken.incident("api")
        for _ in range(6):
            healthy.advance()
            broken.advance()
        self.assertEqual([d["organic"] for d in healthy.s["history"]], [d["organic"] for d in broken.s["history"]])
        self.assertLess(broken.metrics()["customers"], healthy.metrics()["customers"])
        self.assertEqual(1, sum(t["kind"] == "Bug" for t in broken.s["tickets"].values()))
        self.assertTrue(any(t["kind"] == "Refund" for t in broken.s["tickets"].values()))
        crisis = Market.start(3, "crisis", 10, "lean", cash=1)
        crisis.act({"action": "outage"})
        crisis.advance()
        self.assertTrue(crisis.s["insolvent"])
        self.assertEqual(1, crisis.s["cash"])

    def test_concurrent_settlement_replay_and_restart(self):
        data = self.enterContext(tempfile.TemporaryDirectory())
        path = Path(data) / "test.sqlite"
        store = Store(path, scenario="crisis")
        with store.write() as market:
            ids = [market.refund(250), market.refund(250)]

        def settle(ticket):
            return store.invoke("payflow", "issue_refund", dict(
                tool="PaymentApi", op="issue_refund", correlationId=ticket, caller="FinanceTreasuryActor",
                idempotencyKey=ticket + ":refund", args=dict(ticket_id=ticket, amount_usd=250, reason="Duplicate")))

        with ThreadPoolExecutor(4) as pool:
            results = list(pool.map(settle, ids * 2))
        self.assertEqual(results[:2], results[2:])
        store.db.close()
        store = Store(path)
        self.addCleanup(store.db.close)
        self.assertEqual(results[0], settle(ids[0]))
        snapshot = store.snapshot()
        self.assertEqual(70, snapshot["cash"])
        self.assertEqual(1, sum(r["status"] == "Settled" for r in snapshot["refunds"]))
        self.assertEqual(3, sum(c["replay"] for c in snapshot["calls"]))
        changed = snapshot["receipt"]["request"]
        changed["args"]["amount_usd"] = 249
        self.assertEqual(409, store.invoke("payflow", "issue_refund", changed)[0])


class LiveTests(unittest.TestCase):
    def setUp(self):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        directory = self.enterContext(tempfile.TemporaryDirectory())
        self.portal, _ = self.enterContext(running("rehearsal", Path(directory), 0, port))
        self.url = self.portal.url + "/api/"

    def idle(self):
        deadline = time.monotonic() + 35
        while time.monotonic() < deadline:
            state = request(self.url + "state")
            self.assertFalse(state["problem"])
            self.assertFalse([job for job in state["jobs"] if job["error"]], state["jobs"])
            if not state["jobs"]:
                return state
            time.sleep(.1)
        self.fail(f"Unfinished work: {state['jobs']}")

    def act(self, action, **kwargs):
        request(self.url + "act", {"action": action, **kwargs}, timeout=15)
        return self.idle()

    def decide(self, state, role, approved):
        gate, = state["gates"]
        self.assertEqual(role, gate["roleName"])
        return self.act("decision", taskId=gate["taskId"], approved=approved)

    def export(self, large):
        req = urllib.request.Request(self.url + "export", json.dumps({"large": large}).encode(),
                                     {"Content-Type": "application/json"})
        with urllib.request.urlopen(req, timeout=5) as response:
            return response.read().splitlines()

    def test_launch_real_download_and_repair(self):
        state = self.act("feature", target="csv")
        self.assertEqual(["Failed", "Passed"], [b["status"] for b in state["builds"]])
        self.assertEqual(state["builds"][1]["hash"], state["gates"][0]["boundHash"])
        self.assertEqual([], state["features"])
        self.assertEqual([], state["campaigns"])
        state = self.decide(state, "TechLead", True)
        calls = [c["op"] for c in reversed(request(self.url + "calls"))]
        self.assertLess(calls.index("deploy_release"), calls.index("is_live"))
        self.assertLess(calls.index("is_live"), calls.index("launch_campaign"))
        self.assertEqual(state["opening"] - 300, state["cash"])
        self.assertGreater(len(self.export(False)), 1)
        with self.assertRaises(urllib.error.HTTPError) as err:
            self.export(True)
        self.assertEqual(422, err.exception.code)
        state = self.decide(self.idle(), "TechLead", True)
        self.assertIsNotNone(state["incidents"][0]["resolved"])
        self.assertEqual(10002, len(self.export(True)))
        state = self.act("step")
        ad, = state["campaigns"]
        self.assertGreater(ad["conversions"], 0)
        self.assertEqual(state["history"][-1]["paid"], ad["clicks"])
        self.assertEqual(1, sum(entry["kind"] == "Advertising" for entry in state["ledger"]))
        state = self.act("review")
        self.assertEqual(1, len(state["plans"]))

    def test_growth_buys_once_then_measures_against_an_independent_market(self):
        initial = self.act("walkthrough", role="growth")
        control = Market.start(99, initial["scenario"], initial["seed"], initial["policy"])
        bought = self.act("advertise")
        ad, = bought["campaigns"]
        self.assertFalse(bought["gates"] or bought["builds"] or bought["tickets"])
        self.assertEqual(initial["cash"] - ad["budget"], bought["cash"])
        self.assertEqual(["is_live", "get_funnel", "get_available_budget_usd", "launch_campaign"],
                         [c["op"] for c in reversed(bought["calls"])])
        self.assertNotIn("control", bought["ad_test"])

        for day in range(1, 4):
            state = self.act("step")
            control.advance()
            trial = state["ad_test"]
            self.assertEqual(day, len(trial["days"]))
            self.assertFalse(state["gates"] or state["jobs"])
            self.assertEqual(trial["after_spend"] >= 0, trial["days"][-1]["covered"])
            for arm, business in (("with_ads", state), ("without_ads", control.s)):
                first = [i for i in business["invoices"]
                         if i["status"] == "Paid" and i["source"] not in ("Imported", "Renewal")]
                self.assertEqual(len(first), trial[arm]["customers"])
                self.assertEqual(sum(i["amount"] for i in first), trial[arm]["first_payments"])
        self.assertEqual(1, sum(entry["kind"] == "Advertising" for entry in state["ledger"]))
        self.assertEqual(3, sum(call["op"] == "ad_balance_usd" for call in state["calls"]))
        self.assertTrue(any(i["source"] == "Renewal" for i in state["invoices"]))
        self.assertEqual(0, state["campaigns"][0]["remaining"])
        self.assertGreater(trial["with_ads"]["first_payments"], ad["budget"])
        self.assertEqual(trial["with_ads"]["customers"] - trial["without_ads"]["customers"], trial["extra_customers"])
        self.assertEqual(trial["with_ads"]["first_payments"] - trial["without_ads"]["first_payments"], trial["extra_payments"])
        self.assertEqual(trial["extra_payments"] - ad["budget"], trial["after_spend"])
        self.assertLess(trial["after_spend"], 0)

    def test_spending_gates_and_vendor_failures(self):
        state = self.act("injection")
        self.assertEqual("Blocked", next(iter(state["tickets"].values()))["status"])
        self.assertEqual([], state["calls"])
        pending = self.act("refund", amount=250)
        self.assertEqual([], pending["refunds"])
        rejected = self.decide(pending, "Founder", False)
        self.assertEqual(state["cash"], rejected["cash"])
        self.assertEqual([], rejected["refunds"])
        settled = self.decide(self.act("refund", amount=250), "Founder", True)
        self.assertEqual(state["cash"] - 250, settled["cash"])
        self.act("outage")
        failed = self.act("refund", amount=49)
        self.assertEqual(settled["cash"], failed["cash"])
        self.assertEqual("Payment network unavailable", failed["refunds"][-1]["status"])

    def test_failed_canary_and_flagship_ad_approval(self):
        self.act("rollback")
        failed = self.decide(self.act("feature", target="webhooks"), "TechLead", True)
        self.assertEqual("Rolled back", failed["builds"][0]["status"])
        self.assertEqual([], failed["features"])
        self.assertNotIn("adsphere", failed["counts"])
        pending = self.decide(self.act("feature", target="audit"), "TechLead", True)
        self.assertEqual(["audit"], pending["features"])
        self.assertEqual([], pending["campaigns"])
        funded = self.decide(pending, "Founder", True)
        self.assertEqual(750, funded["campaigns"][0]["budget"])
        fresh = self.act("new", scenario="bootstrap", seed=42, policy="lean")
        self.assertEqual(funded["cash"], fresh["comparison"][0]["cash"])
        self.assertEqual([], fresh["calls"])
        self.assertEqual([], fresh["features"])
