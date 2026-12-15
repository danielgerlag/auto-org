"""Multi-node clustered Python/LangGraph host for Kubernetes horizontal scale testing."""
from __future__ import annotations

import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import logging
import os
from pathlib import Path
import platform
import threading
import time
from typing import Any
from urllib.parse import unquote
import uuid

import psycopg

from autoorg import AutoOrgLangGraphEngine, OrgClusterRouter, ProofPolicy
from autoorg_core.bindings import server_timeout_sec
from autoorg_core.ingress_admission import IngressBackpressureError

BUNDLE_PATH = Path(os.environ.get("BUNDLE_PATH", "/app/order-mesh.orgir.json"))
BINDINGS_PATH = Path(os.environ.get("BINDINGS_PATH", "/app/aorg.k8s.toml"))
POSTGRES_CONN = os.environ["POSTGRES_CONN"]
POD_IP = os.environ.get("POD_IP", "127.0.0.1")
POD_NAME = os.environ.get("POD_NAME", platform.node())
HEADLESS_HOST = os.environ.get("CLUSTER_HEADLESS_HOST")
PEER_PORT = int(os.environ.get("CLUSTER_PORT", "8080"))
CLUSTER_SECRET = os.environ.get("AORG_CLUSTER_SECRET") or None

_ingress_local = threading.local()
_logger = logging.getLogger(__name__)


def _ensure_tables() -> None:
    for attempt in range(20):
        try:
            with psycopg.connect(POSTGRES_CONN, autocommit=True) as conn:
                conn.execute(
                    """
                    CREATE TABLE IF NOT EXISTS scale_executions (
                        id BIGSERIAL PRIMARY KEY,
                        runtime TEXT NOT NULL,
                        correlation_id TEXT NOT NULL,
                        actor_name TEXT NOT NULL,
                        actor_key TEXT NOT NULL,
                        msg_type TEXT NOT NULL,
                        outcome TEXT NOT NULL,
                        ingress_pod TEXT NOT NULL,
                        executed_pod TEXT NOT NULL,
                        executed_pod_name TEXT NOT NULL,
                        peer_ring TEXT NOT NULL,
                        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );
                    CREATE TABLE IF NOT EXISTS scale_captures (
                        idempotency_key TEXT PRIMARY KEY,
                        runtime TEXT NOT NULL,
                        order_id TEXT NOT NULL,
                        amount_usd INT NOT NULL,
                        executed_pod TEXT NOT NULL,
                        capture_count INT NOT NULL DEFAULT 1,
                        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );
                    """
                )
            return
        except Exception:
            if attempt == 19:
                raise
            time.sleep(0.5)


_ensure_tables()
bundle = json.loads(BUNDLE_PATH.read_text(encoding="utf-8"))


def _inventory_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
    return "OK"


def _payment_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
    idem = ctx.get("idempotency_key") or f"{ctx['correlation_id']}:{uuid.uuid4().hex}"
    order_id = str(args.get("order_id", ctx["correlation_id"]))
    amount = int(args.get("amount_usd", 0))
    with psycopg.connect(POSTGRES_CONN, autocommit=True) as conn:
        conn.execute(
            """
            INSERT INTO scale_captures (idempotency_key, runtime, order_id, amount_usd, executed_pod, capture_count)
            VALUES (%s, 'python', %s, %s, %s, 1)
            ON CONFLICT (idempotency_key) DO UPDATE SET capture_count = scale_captures.capture_count + 1
            """,
            (idem, order_id, amount, POD_IP),
        )
    return "CAPTURED"


engine = AutoOrgLangGraphEngine(
    bundle,
    BINDINGS_PATH,
    tools={"InventoryApi": _inventory_tool, "PaymentApi": _payment_tool},
    approval_handler=None,  # Park high-value orders cleanly for explicit out-of-band ApprovalGranted!
    proof_policy=ProofPolicy.DEV_BFS,
)
router = OrgClusterRouter(
    POD_IP, f"http://{POD_IP}:{PEER_PORT}", headless_dns_host=HEADLESS_HOST, peer_port=PEER_PORT,
    cluster_secret=CLUSTER_SECRET,
    forward_timeout_sec=server_timeout_sec(engine.bindings, "cluster_forward_timeout_sec"),
)


def _forwarder(actor_name: str, key: str, env: dict[str, Any]) -> bool:
    ingress = getattr(_ingress_local, "pod", POD_IP)
    forwarded, _ = router.route_or_forward(actor_name, key, env, ingress)
    return forwarded


def _on_executed(corr_id: str, actor_name: str, key: str, msg_type: str, outcome: str) -> None:
    ring = ",".join(p.peer_id for p in router.get_live_peers())
    ingress = getattr(_ingress_local, "pod", POD_IP)
    with psycopg.connect(POSTGRES_CONN, autocommit=True) as conn:
        conn.execute(
            """
            INSERT INTO scale_executions
                (runtime, correlation_id, actor_name, actor_key, msg_type, outcome, ingress_pod, executed_pod, executed_pod_name, peer_ring)
            VALUES ('python', %s, %s, %s, %s, %s, %s, %s, %s, %s)
            """,
            (corr_id, actor_name, key, msg_type, outcome, ingress, POD_IP, POD_NAME, ring),
        )


engine.cluster_actor_forwarder = _forwarder
engine.on_actor_turn_executed = _on_executed


class Handler(BaseHTTPRequestHandler):
    def log_message(self, format: str, *args: Any) -> None:
        pass

    def _send_json(self, code: int, obj: Any, extra_headers: dict[str, str] | None = None) -> None:
        raw = json.dumps(obj).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        for k, v in (extra_headers or {}).items():
            self.send_header(k, v)
        self.end_headers()
        try:
            self.wfile.write(raw)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def _read_json(self) -> dict[str, Any]:
        n = int(self.headers.get("Content-Length", "0"))
        return json.loads(self.rfile.read(n).decode("utf-8")) if n > 0 else {}

    def do_GET(self) -> None:
        path = self.path.split("?", 1)[0]
        if path == "/healthz":
            admission = engine.ingress_admission
            self._send_json(200, {"ok": True, "runtime": "python", "podIp": POD_IP, "podName": POD_NAME,
                                  "ingress": {"inflight": admission.inflight, "maxInflight": admission.max_inflight,
                                              "maxWaitersPerKey": admission.max_waiters_per_key},
                                  "delivery": engine.delivery_health()})
            return
        if path == "/ring":
            peers = [p.peer_id for p in router.get_live_peers(force_refresh=True)]
            self._send_json(200, {"runtime": "python", "self": POD_IP, "podName": POD_NAME, "peers": peers})
            return
        if path.startswith("/state/"):
            parts = [unquote(p) for p in path[len("/state/"):].split("/", 1)]
            if len(parts) != 2:
                self._send_json(400, {"error": "expected /state/{actor}/{key}"})
                return
            actor, key = parts
            persisted = engine.actor_store.load_one(actor, key)
            if persisted is None:
                self._send_json(404, {"error": f"No state for {actor}::{key}"})
                return
            fields = {k: (sorted(v) if isinstance(v, set) else v) for k, v in persisted.state.fields.items()}
            self._send_json(200, {"actor": actor, "key": key, "fields": fields, "processedCount": len(persisted.state.processed_envelope_ids)})
            return
        self._send_json(404, {"error": "not found"})

    def do_POST(self) -> None:
        path = self.path.split("?", 1)[0]
        try:
            body = self._read_json()
            if path.startswith("/ingress/"):
                parts = [unquote(p) for p in path[len("/ingress/"):].split("/", 1)]
                target, msg_type = parts[0], parts[1]
                corr_id = str(body["correlationId"])
                sender = str(body.get("sender") or "Gateway")
                env_id = str(body.get("envelopeId") or f"env_{uuid.uuid4().hex[:12]}")
                payload = body.get("payload") or {}
                _ingress_local.pod = POD_IP
                with engine.ingress_admission.admit():
                    engine.submit_external(corr_id, sender, target, msg_type, payload, envelope_id=env_id, ingress_root=True)
                ring = [p.peer_id for p in router.get_live_peers()]
                self._send_json(
                    200,
                    {"ok": True, "runtime": "python", "ingressPod": POD_IP, "ingressPodName": POD_NAME, "envelopeId": env_id, "ring": ring},
                    {"X-AutoOrg-Ingress-Pod": POD_IP},
                )
                return
            if path == "/internal/deliver":
                if CLUSTER_SECRET and not hmac.compare_digest(self.headers.get("X-AutoOrg-Cluster-Secret") or "", CLUSTER_SECRET):
                    self._send_json(401, {"error": "Invalid or missing X-AutoOrg-Cluster-Secret."})
                    return
                receiver_commit_only = body.get("receiverCommitOnly", False)
                ingress_root = body.get("ingressRoot", False)
                if not isinstance(receiver_commit_only, bool) or not isinstance(ingress_root, bool):
                    self._send_json(400, {"error": "receiverCommitOnly and ingressRoot must be booleans"})
                    return
                _ingress_local.pod = str(body.get("ingressPod") or POD_IP)
                engine.submit_external(
                    str(body["correlationId"]),
                    str(body["sender"]),
                    str(body["target"]),
                    str(body["msgType"]),
                    body.get("payload") or {},
                    envelope_id=str(body["envelopeId"]),
                    receiver_commit_only=receiver_commit_only,
                    ingress_root=ingress_root,
                )
                self._send_json(200, {"ok": True, "executedPod": POD_IP, "executedPodName": POD_NAME}, {"X-AutoOrg-Executed-Pod": POD_IP})
                return
            self._send_json(404, {"error": "not found"})
        except IngressBackpressureError as exc:
            self._send_json(429, {"ok": False, "code": exc.code, "error": str(exc)},
                            {"Retry-After": str(exc.retry_after_sec)})
        except Exception as exc:
            self._send_json(500, {"error": f"{type(exc).__name__}: {exc}"})


def _outbox_reaper_loop() -> None:
    while True:
        time.sleep(2.0)
        try:
            _ingress_local.pod = POD_IP
            engine.refresh_outbox_stats()
            engine.recover_stale_distributed_outboxes(min_age_seconds=3.0)
        except Exception:
            _logger.exception("Pending outbox recovery failed")


if __name__ == "__main__":
    threading.Thread(target=_outbox_reaper_loop, daemon=True, name="outbox-reaper").start()
    srv = ThreadingHTTPServer(("0.0.0.0", PEER_PORT), Handler)
    print(f"AutoOrg Python scale host listening on {POD_IP}:{PEER_PORT} ({POD_NAME})", flush=True)
    srv.serve_forever()
