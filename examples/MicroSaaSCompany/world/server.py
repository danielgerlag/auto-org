"""Loopback vendor APIs, presenter controls and a durable delivery queue for AutoOrg ingress."""
from __future__ import annotations

import csv
import hmac
import http.client
import io
import json
import os
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from .store import Store

WEB = Path(__file__).parent / "web"
ASSETS = {"index.html": "text/html", "styles.css": "text/css", "app.js": "text/javascript",
          "views.js": "text/javascript", "icons.js": "text/javascript", "components.js": "text/javascript",
          "vendors.js": "text/javascript", "walkthroughs.js": "text/javascript", "flow.js": "text/javascript"}

WALKTHROUGHS = {
    "customer": ("bootstrap", 42), "techlead": ("bootstrap", 42), "support": ("incident", 42),
    "founder": ("bootstrap", 42), "growth": ("bootstrap", 42), "auditor": ("bootstrap", 42),
}

# Never send loopback traffic through a machine's system proxy.
LOCAL = urllib.request.build_opener(urllib.request.ProxyHandler({}))


class OrgError(Exception):
    pass


def request(url: str, payload: dict | None = None, timeout=4):
    req = urllib.request.Request(url, json.dumps(payload).encode() if payload is not None else None,
                                {"Content-Type": "application/json"})
    try:
        with LOCAL.open(req, timeout=timeout) as response:
            return json.load(response)
    except urllib.error.HTTPError as exc:
        raise OrgError(f"AutoOrg returned HTTP {exc.code} on {req.selector}. Inspect the flight in Mission Control.") from exc
    except (OSError, json.JSONDecodeError) as exc:
        raise OrgError(f"AutoOrg unavailable: {exc}") from exc


class Portal(ThreadingHTTPServer):
    allow_reuse_address = os.name != "nt"

    def __init__(self, port: int, org_port: int, profile: str, model: str, bridge_key: str, data_dir: Path):
        super().__init__(("127.0.0.1", port), Handler)
        self.url = f"http://127.0.0.1:{self.server_port}"
        self.org_url = f"http://127.0.0.1:{org_port}"
        self.bridge_key = bridge_key
        self.store = Store(data_dir / "world.sqlite")
        self.profile = profile
        self.model = model
        self.stopping = threading.Event()
        self.gates: list[dict] = []
        self.problem = "Connecting to AutoOrg"
        self.proof = None
        self.topology = None
        self.packets = deque(maxlen=160)
        self.flow_revision = 0
        self.flow_connected = False
        self.flow_gap = False
        self.gate_lock = threading.Lock()
        self.workers = []

    def launch(self):
        bootstrap = request(self.org_url + "/api/bootstrap")
        self.proof = bootstrap["bundle"]["attestation"]
        topology = bootstrap["topology"]
        self.topology = {
            "nodes": [{k: node[k] for k in ("id", "label", "kind")} for node in topology["nodes"]],
            "edges": [{k: edge[k] for k in ("source", "target", "label", "category")} for edge in topology["edges"]],
        }
        listener = threading.Thread(target=self.listen, daemon=True)
        self.workers.append(listener)
        listener.start()
        with self.store.changed:
            self.store.changed.wait_for(lambda: self.flow_revision > 0, timeout=4)
        self.sync_gates()
        for target in (self.dispatch, self.clock):
            thread = threading.Thread(target=target, daemon=True)
            thread.start()
            self.workers.append(thread)

    def listen(self):
        # Share one Mission Control subscription across the portal's browser tabs.
        # Only retain packet metadata, never actor state, prompts or message bodies.
        while not self.stopping.is_set():
            try:
                with LOCAL.open(self.org_url + "/api/stream", timeout=40) as stream:
                    for line in stream:
                        if self.stopping.is_set():
                            return
                        if not line.startswith(b"data:"):
                            continue
                        frame = json.loads(line[5:])
                        kind = frame["eventType"]
                        if kind not in ("packet", "connected", "resync"):
                            continue
                        with self.store.changed:
                            if kind == "packet":
                                payload = frame["payload"]
                                ticket = payload["correlationId"]
                                if not ticket.startswith(f"R{self.store.run}-"):
                                    continue
                                packet = {k: payload["data"][k] for k in ("from", "to", "label", "category", "ts")}
                                self.packets.append(dict(packet, ticket=ticket, id=self.flow_revision + 1))
                            elif kind == "connected":
                                self.flow_connected = True
                            else:
                                self.flow_gap = True
                            self.flow_revision += 1
                            self.store.changed.notify_all()
            except (OSError, http.client.HTTPException, json.JSONDecodeError, KeyError) as exc:
                if not self.stopping.is_set():
                    print(f"AutoOrg packet stream interrupted: {exc}", flush=True)
            with self.store.changed:
                self.flow_connected = False
                self.flow_gap = True
                self.flow_revision += 1
                self.store.changed.notify_all()
            self.stopping.wait(1)

    def flow(self):
        run = self.store.run
        return dict(run=run, connected=self.flow_connected, gap=self.flow_gap,
                    packets=[p for p in self.packets if p["ticket"].startswith(f"R{run}-")])

    def sync_gates(self):
        with self.gate_lock:
            result = request(self.org_url + "/v1/role-tasks/pending")
            gates = [{k: gate[k] for k in ("taskId", "correlationId", "roleName", "taskName",
                                          "boundHash", "contextArgs", "resolving")}
                     for gate in result["pending"] if gate["correlationId"].startswith(f"R{self.store.run}-")]
            if self.problem or gates != self.gates:
                self.gates = gates
                self.problem = ""
                self.store.notify()

    def respond(self, data: dict):
        self.sync_gates()
        gate = next((g for g in self.gates if g["taskId"] == data.get("taskId")), None)
        if not gate or gate["resolving"] or type(data.get("approved")) is not bool:
            raise ValueError("This decision is not available. Refresh the inbox.")
        result = request(self.org_url + "/v1/role-tasks/" + urllib.parse.quote(gate["taskId"], safe="") + "/respond",
                         {"principal": gate["roleName"] + "@pulse.example", "response": {"approved": data["approved"]}},
                         timeout=90)
        if not result.get("resolved"):
            raise OrgError("AutoOrg did not confirm this decision.")
        self.sync_gates()

    def clock(self):
        due = 0
        previous_speed = None
        while not self.stopping.wait(.65):
            try:
                self.sync_gates()
            except OrgError as exc:
                if not self.problem:
                    self.problem = str(exc)
                    with self.store.write() as market:
                        market.s["speed"] = 0
                continue
            speed = self.store.read().s["speed"]
            if speed != previous_speed:
                due = time.monotonic() + 12 / max(speed, 1)
                previous_speed = speed
            if speed and time.monotonic() >= due:
                due = time.monotonic() + 12 / speed
                with self.store.write() as market:
                    if market.s["speed"]:
                        if len(market.s["jobs"]) >= 6:
                            market.s["speed"] = 0
                            market.event("market", "Clock paused", "Let the company catch up with incoming work.")
                        else:
                            market.advance()

    def dispatch(self):
        while not self.stopping.is_set():
            with self.store.changed:
                job = self.store.ready() if not self.problem else None
                if not job:
                    self.store.changed.wait(timeout=.35)
                    continue
            # Never wait on the org with a database lock held: tools call back into this server.
            started = time.monotonic()
            error = ""
            try:
                reply = request(f"{self.org_url}/v1/ingress/{job['actor']}/{job['message']}",
                                {"correlationId": job["ticket"], "envelopeId": job["id"],
                                 "sender": job["sender"], "payload": job["payload"]}, timeout=240)
                if not reply.get("ok"):
                    raise OrgError("Ingress did not confirm delivery.")
                self.sync_gates()
                if not any(g["correlationId"] == job["ticket"] for g in self.gates):
                    market = self.store.read()
                    case = market.case(job["ticket"])
                    if job["message"] == "WeeklyReview":
                        done = any(plan["ticket"] == job["ticket"] for plan in market.s["plans"])
                    elif job["message"] == "AdDayClosed":
                        done = "covered" in market.s["ad_test"]["days"][-1]
                    else:
                        done = case is not None and (case["closed"] or case["status"] == "Deploying")
                        if job["message"] == "DeploymentResult" and job["payload"]["announce"]:
                            done = done and case["status"] != "Shipped"
                    if not done:
                        raise OrgError("No outcome or approval. Inspect the agent flight and model access in Mission Control.")
            except OrgError as exc:
                error = str(exc)
            self.store.complete(job, round((time.monotonic() - started) * 1000), error)

    def act(self, data: dict) -> dict:
        if self.problem:
            raise OrgError(self.problem)
        action = data.get("action")
        if action in ("new", "walkthrough", "leave"):
            self.sync_gates()
            with self.store.lock:
                if data.get("run", self.store.run) != self.store.run:
                    raise ValueError("The active company changed. Refresh before switching runs.")
                if self.gates:
                    raise ValueError("Approve or decline the pending decision before switching companies.")
                if action == "walkthrough":
                    role = data.get("role")
                    if not isinstance(role, str) or role not in WALKTHROUGHS:
                        raise ValueError("Unknown walkthrough.")
                    scenario, seed = WALKTHROUGHS[role]
                    self.store.start(dict(scenario=scenario, seed=seed, policy="balanced"), role=role)
                elif action == "leave":
                    self.store.leave_walkthrough()
                else:
                    self.store.start(data)
                return {"run": self.store.run}
        if action == "decision":
            self.respond(data)
            return {"resolved": True}
        with self.store.write(data.get("run")) as market:
            if action == "retry":
                job = next((j for j in market.s["jobs"] if j["id"] == data.get("id") and j["error"]), None)
                if not job:
                    raise ValueError("Only a failed delivery may be retried.")
                job["error"] = ""
                return {"ticket": job["ticket"]}
            return {"ticket": market.act(data)}


class Handler(BaseHTTPRequestHandler):
    server: Portal

    def log_message(self, fmt, *args):
        if self.command not in ("GET", "POST"):
            super().log_message(fmt, *args)

    def send(self, status: int, payload, content_type="application/json", filename=""):
        raw = payload if isinstance(payload, bytes) else json.dumps(payload, allow_nan=False).encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type + "; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Content-Security-Policy", "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'")
        if filename:
            self.send_header("Content-Disposition", f'attachment; filename="{filename}"')
        self.end_headers()
        self.wfile.write(raw)

    def local(self) -> bool:
        host = self.headers.get("Host", "")
        return (host in {f"127.0.0.1:{self.server.server_port}", f"localhost:{self.server.server_port}"}
                and self.headers.get("Origin", "http://" + host) == "http://" + host)

    def do_GET(self):
        if not self.local():
            self.send(403, {"error": "Loopback only."})
            return
        app = self.server
        url = urllib.parse.urlsplit(self.path)
        path = url.path
        asset = path[1:] or "index.html"
        if asset in ASSETS:
            self.send(200, (WEB / asset).read_bytes(), ASSETS[asset])
        elif path == "/api/state":
            self.send(200, {**app.store.snapshot(), "gates": app.gates, "problem": app.problem,
                            "org": app.org_url, "profile": app.profile, "model": app.model, "proof": app.proof,
                            "topology": app.topology})
        elif path == "/events":
            self.events()
        elif path == "/api/calls" or path.startswith("/api/calls/"):
            params = dict(urllib.parse.parse_qsl(url.query))
            try:
                self.send(200, app.store.calls(params.get("vendor", ""), int(params.get("before", 0)))
                          if path == "/api/calls" else app.store.detail(int(path.split("/")[-1])))
            except ValueError as exc:
                self.send(400, {"error": str(exc)})
        else:
            self.send(404, {"error": "Not found."})

    def events(self):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.end_headers()
        store = self.server.store
        revision = -1
        flow_cursor = None
        try:
            while not self.server.stopping.is_set():
                frames = []
                with store.changed:
                    store.changed.wait_for(lambda: revision != store.version or
                                           flow_cursor != (store.run, self.server.flow_revision), timeout=12)
                    if revision != store.version:
                        revision = store.version
                        frames.append(f"data: {revision}\n\n")
                    if flow_cursor != (store.run, self.server.flow_revision):
                        flow_cursor = (store.run, self.server.flow_revision)
                        frames.append(f"event: flow\ndata: {json.dumps(self.server.flow())}\n\n")
                self.wfile.write(("".join(frames) or ": keepalive\n\n").encode())
                self.wfile.flush()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            return

    def do_POST(self):
        app = self.server
        if not self.local() or self.headers.get_content_type() != "application/json":
            self.send(403, {"error": "Expected a local JSON request."})
            return
        try:
            size = int(self.headers.get("Content-Length", 0))
            if size <= 0 or size > 65536:
                raise ValueError("Expected a JSON body up to 64 KiB.")
            raw = self.rfile.read(size)
            data = json.loads(raw)
            if not isinstance(data, dict):
                raise ValueError("Expected a JSON object.")
            if self.path.startswith("/vendors/"):
                if not hmac.compare_digest(self.headers.get("X-World-Key", ""), app.bridge_key):
                    self.send(403, {"error": "A vendor credential is required."})
                    return
                _, _, vendor, op = self.path.split("/")
                self.send(*app.store.invoke(vendor, op, data))
            elif self.path == "/outcomes":
                signature = "sha256=" + hmac.digest(app.bridge_key.encode(), raw, "sha256").hex()
                if not hmac.compare_digest(self.headers.get("X-AutoOrg-Signature", ""), signature):
                    self.send(403, {"error": "Invalid outcome signature."})
                    return
                app.store.outcome(data)
                self.send(200, {"accepted": True})
            elif self.path == "/api/act":
                self.send(200, app.act(data))
            elif self.path == "/api/export":
                self.export(data.get("large") is True, data.get("run"))
            else:
                self.send(404, {"error": "Not found."})
        except (ValueError, KeyError) as exc:
            self.send(400, {"error": str(exc)})
        except OrgError as exc:
            self.send(503, {"error": str(exc)})

    def export(self, large: bool, run: int | None):
        with self.server.store.write(run) as market:
            s = market.s
            if "csv" not in s["features"]:
                raise ValueError("CSV export is not deployed.")
            failed = large and ("csv" in s["faults"] or any(
                i["target"] == "csv" and i["resolved"] is None for i in s["incidents"]))
            if failed:
                ticket = market.act({"action": "incident", "target": "csv"})
            else:
                s["last_export"] = {"large": large, "version": s["version"], "rows": 10001 if large else len(s["history"])}
        if failed:
            self.send(422, {"error": f"Export timed out. Signal reported the failure to Helpdesk as {ticket}."})
            return
        output = io.StringIO()
        writer = csv.writer(output)
        if large:
            writer.writerow(["sample_event", "account", "version"])
            for i in range(10001):
                writer.writerow([i + 1, s["customers"][i % len(s["customers"])]["name"], f"1.{s['version']}"])
        else:
            writer.writerow(["day", "organic_visits", "paid_visits", "errors"])
            for day in s["history"]:
                writer.writerow([day[k] for k in ("day", "organic", "paid", "errors")])
        self.send(200, output.getvalue().encode(), "text/csv", "pulse-events.csv" if large else "pulse-traffic.csv")
