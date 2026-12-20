"""One SQLite commit covers vendor state, its receipt, the call log and any follow-up delivery."""
from __future__ import annotations

import json
import sqlite3
import threading
import time
from contextlib import contextmanager
from pathlib import Path

from . import vendors
from .market import FEATURES, Market, now


class Store:
    def __init__(self, path: Path, scenario="bootstrap", seed=42, policy="balanced"):
        self.lock = threading.RLock()
        self.changed = threading.Condition(self.lock)
        self.version = 0
        self.db = sqlite3.connect(path, check_same_thread=False)
        self.db.row_factory = sqlite3.Row
        # One portal owns a run directory, including its matching file-backed AutoOrg state.
        self.db.execute("PRAGMA locking_mode=EXCLUSIVE")
        self.db.executescript("""
            CREATE TABLE IF NOT EXISTS runs(id INTEGER PRIMARY KEY, state TEXT NOT NULL, score TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS walkthroughs(
                run INTEGER PRIMARY KEY, home INTEGER NOT NULL, role TEXT NOT NULL, returned INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS receipts(key TEXT PRIMARY KEY, request TEXT NOT NULL, response TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS calls(
                id INTEGER PRIMARY KEY, run INTEGER, at TEXT, vendor TEXT, op TEXT, caller TEXT,
                ticket TEXT, duration_ms INTEGER, status INTEGER, replay INTEGER, request TEXT, response TEXT);
            CREATE INDEX IF NOT EXISTS calls_by_run ON calls(run, vendor, id);
        """)
        self.run = self.db.execute("""
            SELECT max(id) FROM runs WHERE id NOT IN (SELECT run FROM walkthroughs WHERE returned=1)
        """).fetchone()[0] or 0
        if not self.run:
            self.start(dict(scenario=scenario, seed=seed, policy=policy))
        else:
            with self.write() as market:
                market.s["speed"] = 0

    def walkthrough(self):
        with self.lock:
            row = self.db.execute("SELECT home,role FROM walkthroughs WHERE run=?", (self.run,)).fetchone()
            return dict(row) if row else None

    def start(self, data: dict, *, role: str | None = None):
        with self.lock:
            if self.walkthrough():
                raise ValueError("Return to your company before starting another run.")
            if self.run:
                current = self.read().s
                if any(not j["error"] for j in current["jobs"]):
                    raise ValueError("Wait for active deliveries before starting a new run.")
                if role and current["speed"]:
                    raise ValueError("Pause the market before starting a walkthrough.")
            # Run IDs also namespace actor keys and effect receipts. Never recycle a tour's IDs.
            next_id = self.db.execute("SELECT coalesce(max(id), 0) + 1 FROM runs").fetchone()[0]
            market = Market.start(next_id, data["scenario"], data["seed"], data["policy"], data.get("cash"))
            if role == "growth":
                market.prepare_ad_test()
            with self.db:
                self.db.execute("INSERT INTO runs VALUES(?,?,?)",
                                (next_id, json.dumps(market.s), json.dumps(market.score())))
                if role:
                    self.db.execute("INSERT INTO walkthroughs(run,home,role) VALUES(?,?,?)", (next_id, self.run, role))
            self.run = next_id
            self.notify()

    def leave_walkthrough(self):
        with self.lock:
            tour = self.walkthrough()
            if not tour:
                raise ValueError("No walkthrough is active.")
            if any(not j["error"] for j in self.read().s["jobs"]):
                raise ValueError("Wait for the company to finish processing this step.")
            with self.db:
                self.db.execute("UPDATE walkthroughs SET returned=1 WHERE run=?", (self.run,))
            self.run = tour["home"]
            self.notify()

    def notify(self):
        with self.changed:
            self.version += 1
            self.changed.notify_all()

    def read(self) -> Market:
        with self.lock:
            row = self.db.execute("SELECT state FROM runs WHERE id=?", (self.run,)).fetchone()
            return Market(json.loads(row[0]))

    @contextmanager
    def write(self, expected_run: int | None = None):
        with self.lock:
            if expected_run is not None and self.run != expected_run:
                raise ValueError("The active company changed. Refresh before taking another action.")
            with self.db:
                market = self.read()
                yield market
                self.db.execute("UPDATE runs SET state=?, score=? WHERE id=?",
                                (json.dumps(market.s), json.dumps(market.score()), self.run))
            self.notify()

    def snapshot(self) -> dict:
        with self.lock:
            market = self.read()
            s = market.s
            if "ad_test" in s:
                s["ad_test"] = market.ad_report()
            s["guide"] = self.walkthrough()
            s["metrics"] = market.metrics()
            s["comparison"] = [json.loads(row[0]) for row in self.db.execute(
                "SELECT score FROM runs WHERE id<>? AND id NOT IN (SELECT run FROM walkthroughs) ORDER BY id DESC LIMIT 8",
                (self.run,))]
            s["counts"] = dict(self.db.execute("SELECT vendor,count(*) FROM calls WHERE run=? GROUP BY vendor", (self.run,)))
            s["calls"] = self.calls(limit=15)
            s["receipt"] = self.detail(s["calls"][0]["id"]) if s["calls"] else None
            s["catalog"] = {k: v[0] for k, v in FEATURES.items()}
            s["revision"] = self.version
            s["failed_charges"] = sum(i["status"] == "Failed" for i in s["invoices"])
            s["expenses"] = -sum(r["amount"] for r in s["ledger"] if r["kind"] == "Operating")
            for field in ("invoices", "customers", "ledger", "history"):
                s[field] = s[field][-90:]
            return s

    def calls(self, vendor: str = "", before: int = 0, limit: int = 50) -> list[dict]:
        with self.lock:
            records = self.db.execute("""
                SELECT id, at, vendor, op, caller, ticket, duration_ms, status, replay FROM calls
                WHERE run=? AND (?='' OR vendor=?) AND (?=0 OR id<?) ORDER BY id DESC LIMIT ?
            """, (self.run, vendor, vendor, before, before, limit))
            return [dict(row) for row in records]

    def detail(self, call_id: int) -> dict:
        with self.lock:
            row = self.db.execute("SELECT * FROM calls WHERE id=? AND run=?", (call_id, self.run)).fetchone()
            if not row:
                raise ValueError("Unknown call.")
            return {**row, "request": json.loads(row["request"]), "response": json.loads(row["response"])}

    def invoke(self, vendor: str, op: str, body: dict) -> tuple[int, dict]:
        started = time.monotonic()
        raw = json.dumps(body, sort_keys=True)
        key = body.get("idempotencyKey") if op in vendors.WRITES else None
        ticket = body.get("correlationId", "")

        def record(status, response, replay=False):
            elapsed = round((time.monotonic() - started) * 1000)
            self.db.execute("INSERT INTO calls VALUES(NULL,?,?,?,?,?,?,?,?,?,?,?)",
                            (self.run, now(), vendor, op, body.get("caller"), ticket, elapsed,
                             status, int(replay), raw, json.dumps(response)))
            return status, response

        try:
            vendors.validate(vendor, op, body, self.run)
            if op == "run_tests":
                # Run the simulated suite outside the writer lock so its progress is visible.
                time.sleep(2 / self.read().s["config"]["velocity"])
            with self.write() as market:
                vendors.validate(vendor, op, body, self.run)
                if key:
                    prior = self.db.execute("SELECT request,response FROM receipts WHERE key=?", (key,)).fetchone()
                    if prior:
                        if prior["request"] != raw:
                            return record(409, {"error": "Idempotency key reused for a different instruction."})
                        return record(200, json.loads(prior["response"]), True)
                result = {"result": vendors.invoke(market, op, ticket, body["args"])}
                if key:
                    self.db.execute("INSERT INTO receipts VALUES(?,?,?)", (key, raw, json.dumps(result)))
                return record(200, result)
        except (KeyError, ValueError) as exc:
            with self.lock, self.db:
                failure = record(422, {"error": str(exc)})
                self.notify()
                return failure

    def outcome(self, body: dict):
        with self.write() as market:
            args = body["payload"]
            key = body["envelope_id"]
            if self.db.execute("SELECT 1 FROM receipts WHERE key=?", (key,)).fetchone():
                return
            case = market.case(args["ticket_id"])
            if not case or body["correlation_id"] != case["id"]:
                raise ValueError("Unexpected company outcome.")
            if body["msg_type"] == "PaybackChecked":
                if (case["kind"] != "Campaign" or body["sender"] != "OperationsActor"
                        or args["day"] != market.s["day"] or type(args["covered"]) is not bool):
                    raise ValueError("Unexpected campaign day or payback result.")
                market.s["ad_test"]["days"][-1]["covered"] = args["covered"]
                market.event("ledgerly", f"Day {args['day']} reviewed",
                             "Ad cost covered." if args["covered"] else "First payments have not covered the ad.", case["id"])
            elif body["msg_type"] == "CompanyOutcome":
                vendor = "adsphere" if case["kind"] == "Campaign" else "helpdesk"
                vendors.close(market, case, vendor, args["status"], args["detail"])
            else:
                raise ValueError("Unknown company output.")
            self.db.execute("INSERT INTO receipts VALUES(?,?,?)", (key, json.dumps(body), "{}"))

    def ready(self) -> dict | None:
        with self.lock:
            job = next((j for j in self.read().s["jobs"] if not j["error"] and j["due"] <= time.time()), None)
            if job and job["message"] == "DeploymentResult" and job["actor"] == "ReleaseGateActor":
                with self.write() as market:
                    vendors.finish_rollout(market, job)
            return job

    def complete(self, job: dict, duration_ms: int, error: str = ""):
        with self.write() as market:
            jobs = market.s["jobs"]
            active = next(j for j in jobs if j["id"] == job["id"])
            if job["message"] == "DeploymentResult" and job["actor"] == "ReleaseGateActor":
                market.s["deliveries"].append(dict(day=market.s["day"], ticket=job["ticket"], at=now(),
                                                    duration_ms=duration_ms, status="Failed" if error else "Delivered"))
            if error:
                active["error"] = error
                market.s["speed"] = 0
                market.event("market", "Delivery stopped", error, job["ticket"])
            else:
                jobs.remove(active)
