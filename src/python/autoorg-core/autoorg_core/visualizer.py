"""
LangGraph Visualizer Parity (`AutoOrgVisualizerServer`):
Serves the shared interactive SVG network UI (`viz_ui.html`) at `/` and Mission Control at `/mission`,
streaming real-time SSE telemetry (`packet`, `node_status`, `actor_state`, `memory_state`, `flight`,
`role_task_pending`, `role_task_resolved`) and wiring in-browser schema-driven Role Task forms directly to
native LangGraph `interrupt()` checkpoints (`engine.resume_approval(...)`).

CLI usage:
    python -m autoorg.visualizer examples/SimpleSupportDesk/langgraph/desk.orgir.json \
        --bindings examples/SimpleSupportDesk/bindings/aorg.dev.toml --port 5179
"""
from __future__ import annotations

import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import ipaddress
from pathlib import Path
import queue
import threading
import time
from typing import Any, Callable
from urllib.parse import unquote, urlsplit
import uuid

from .ingress import validate_external_ingress, validate_external_ingress_target
from .memory_backends import InMemoryStoreBackend

MAX_VIZ_BODY_BYTES = 1024 * 1024  # 1 MiB
VIZ_BODY_READ_TIMEOUT_SEC = 10.0

_FORWARDING_HEADERS = ("Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Real-IP")


def _is_loopback_host_name(host: str | None) -> bool:
    value = (host or "").strip()
    if not value:
        return False
    if value.startswith("["):
        end = value.find("]")
        value = value[1:end] if end > 0 else value
    elif value.count(":") == 1:
        value = value.split(":", 1)[0]
    if value.lower() == "localhost":
        return True
    try:
        return ipaddress.ip_address(value).is_loopback
    except ValueError:
        return False


def is_direct_loopback_request(handler: BaseHTTPRequestHandler) -> bool:
    """Default policy when no authorization callback is supplied. Mirrors .NET `VisualizerAccess.IsDirectLoopbackRequest`:
    the peer address is loopback, the Host header names a loopback host (blocking DNS rebinding), and no proxy
    forwarding header is present. Anything else is denied, so exposure beyond loopback fails closed."""
    try:
        peer = ipaddress.ip_address(str(handler.client_address[0]).split("%", 1)[0])
    except (ValueError, IndexError, TypeError):
        return False
    mapped = getattr(peer, "ipv4_mapped", None)
    if not (mapped or peer).is_loopback:
        return False
    if any(handler.headers.get(h) is not None for h in _FORWARDING_HEADERS):
        return False
    return _is_loopback_host_name(handler.headers.get("Host"))


def is_cross_origin_browser_request(handler: BaseHTTPRequestHandler) -> bool:
    """True when a browser's `Sec-Fetch-Site` or `Origin` header shows the request came from another site.
    Mirrors .NET `VisualizerAccess.IsCrossOriginBrowserRequest`; clients sending neither header are not browsers."""
    fetch_site = (handler.headers.get("Sec-Fetch-Site") or "").strip().lower()
    if fetch_site and fetch_site not in ("same-origin", "none"):
        return True
    origin = (handler.headers.get("Origin") or "").strip()
    if not origin:
        return False
    try:
        return not _origin_matches_host(origin, handler)
    except ValueError:
        # A malformed Origin or Host cannot prove a same-origin request.
        return True


def _origin_matches_host(origin: str, handler: BaseHTTPRequestHandler) -> bool:
    parsed = urlsplit(origin)
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        return False
    default_port = 443 if parsed.scheme == "https" else 80
    origin_port = parsed.port or default_port
    # The server speaks plain HTTP; a proxy's X-Forwarded-Host is paired with its X-Forwarded-Proto.
    forwarded_proto = (handler.headers.get("X-Forwarded-Proto") or "").split(",")[0].strip().lower() or "http"
    forwarded_host = (handler.headers.get("X-Forwarded-Host") or "").split(",")[0].strip()
    for scheme, host in (("http", handler.headers.get("Host")), (forwarded_proto, forwarded_host)):
        if not host or scheme != parsed.scheme:
            continue
        try:
            candidate = urlsplit(f"{parsed.scheme}://{host}")
            same_port = (candidate.port or default_port) == origin_port
        except ValueError:
            continue
        if same_port and (candidate.hostname or "").lower() == parsed.hostname.lower():
            return True
    return False
    default_port = 443 if parsed.scheme == "https" else 80
    for host in (handler.headers.get("Host"), (handler.headers.get("X-Forwarded-Host") or "").split(",")[0].strip()):
        if not host:
            continue
        candidate = urlsplit(f"{parsed.scheme}://{host}")
        try:
            same_port = (candidate.port or default_port) == (parsed.port or default_port)
        except ValueError:
            continue
        if (candidate.hostname or "").lower() == parsed.hostname.lower() and same_port:
            return False
    return True


def _place_vertical(items: list[Any], x: float, y_start: float, y_end: float) -> list[tuple[Any, float, float]]:
    n = len(items)
    if n == 0:
        return []
    if n == 1:
        return [(items[0], x, (y_start + y_end) / 2.0)]
    step = (y_end - y_start) / (n - 1)
    return [(it, x, y_start + i * step) for i, it in enumerate(items)]


def _flatten_stmts(stmts: list[dict[str, Any]]) -> list[dict[str, Any]]:
    out: list[dict[str, Any]] = []
    for s in stmts:
        out.append(s)
        if s.get("$type") == "if":
            out.extend(_flatten_stmts(s.get("thenBranch") or []))
            out.extend(_flatten_stmts(s.get("elseBranch") or []))
    return out


def build_topology(bundle: dict[str, Any], bindings: dict[str, Any] | None = None) -> dict[str, Any]:
    ir = bundle["ir"]
    cfg = bindings or {}
    nodes: list[dict[str, Any]] = []
    edges: list[dict[str, Any]] = []
    edge_keys: set[str] = set()

    def add_edge(src: str, tgt: str, label: str, category: str) -> None:
        k = f"{src}->{tgt}:{category}:{label}"
        if k not in edge_keys:
            edge_keys.add(k)
            edges.append({"id": f"e_{len(edges) + 1}", "source": src, "target": tgt, "label": label, "category": category})

    externals: list[str] = []
    for v in ir.get("verifications") or []:
        for em in v.get("externalEmits") or []:
            nm = em["externalName"]
            if nm not in externals:
                externals.append(nm)
    if not externals:
        externals = ["Client"]

    for ext, x, y in _place_vertical(externals, 105, 120, 320):
        nodes.append({"id": ext, "label": ext, "kind": "external", "subtitle": "World Stimulus", "x": x, "y": y, "metadata": {"role": "External Source"}})

    from .bindings import resolve_decision_tier, resolve_model_tier

    dec_tiers = (cfg.get("judges") or {}).get("decision_tiers") or {}
    jd_items: list[tuple[str, str, str, dict[str, Any]]] = []
    for j in ir.get("judges") or []:
        dep = (resolve_decision_tier(dec_tiers, j["decisionTier"]) or {}).get("deployment", j["decisionTier"])
        jd_items.append((j["name"], "judge", f"System-1 · {dep}", {"tier": j["decisionTier"], "deployment": dep}))
    for d in ir.get("decisions") or []:
        jd_items.append((d["name"], "decision", f"table({d['hitPolicy']}) -> {d['returnType']}", {"hitPolicy": d["hitPolicy"], "returnType": d["returnType"]}))
    for (nid, kind, sub, meta), x, y in _place_vertical(jd_items, 335, 130, 650):
        nodes.append({"id": nid, "label": nid, "kind": kind, "subtitle": sub, "x": x, "y": y, "metadata": meta})

    for a, x, y in _place_vertical(ir.get("actors") or [], 610, 120, 680):
        kb = a.get("keyBy")
        nodes.append({
            "id": a["name"], "label": a["name"], "kind": "actor",
            "subtitle": f"[{kb['name']}: {_field_type(kb)}]" if kb else "singleton actor",
            "x": x, "y": y,
            "metadata": {
                "keyBy": kb["name"] if kb else None,
                "stateFields": [
                    f"{sf['name']}: {sf.get('typeName') or (sf.get('type') or {}).get('name', 'Any')}"
                    for sf in a.get("stateFields") or []
                ],
            },
        })

    model_tiers = (cfg.get("models") or {}).get("tiers") or {}
    for ag, x, y in _place_vertical(ir.get("agents") or [], 900, 190, 560):
        mt = resolve_model_tier(model_tiers, ag["modelTier"]) or {}
        dep = f"{mt.get('deployment', ag['modelTier'])} ({mt.get('protocol', 'chat_completions')})"
        nodes.append({
            "id": ag["name"], "label": ag["name"], "kind": "agent", "subtitle": dep,
            "x": x, "y": y,
            "metadata": {"tier": ag["modelTier"], "maxTurns": ag.get("maxTurns"), "escalatesTo": ag.get("escalatesToRole")},
        })

    right_col: list[tuple[str, str, str, dict[str, Any]]] = []
    for r in ir.get("roles") or []:
        right_col.append((r["name"], "role", f"Role · {r.get('timeoutAction', 'expire')}", {"timeoutAction": r.get("timeoutAction")}))
    for t in ir.get("tools") or []:
        right_col.append((t["name"], "tool", str(t.get("effect", "read_only")), {"effect": t.get("effect")}))
    for m in ir.get("memories") or []:
        right_col.append((m["name"], "memory", f"{m['kind']} · {m['classification']}", {"kind": m["kind"], "classification": m["classification"]}))
    right_col.append(("External", "external", "Outbound Effects", {"role": "External Sink"}))
    for (nid, kind, sub, meta), x, y in _place_vertical(right_col, 1190, 90, 710):
        nodes.append({"id": nid, "label": nid, "kind": kind, "subtitle": sub, "x": x, "y": y, "metadata": meta})

    for v in ir.get("verifications") or []:
        for em in v.get("externalEmits") or []:
            add_edge(em["externalName"], em["targetActor"], em["msgType"], "external")
    for a in ir.get("actors") or []:
        for h in a.get("handlers") or []:
            for st in _flatten_stmts(h.get("body") or []):
                k = st.get("$type")
                if k == "let_judge":
                    add_edge(a["name"], st["judgeName"], "judge", "judge")
                elif k == "let_decide":
                    add_edge(a["name"], st["decisionName"], "decide", "decide")
                elif k == "let_call":
                    add_edge(a["name"], st["toolName"], st["opName"], "tool")
                elif k == "append_memory":
                    add_edge(a["name"], st["memoryName"], "append", "memory")
                elif k == "curate_memory":
                    add_edge(a["name"], st["memoryName"], "curate", "memory")
                elif k == "emit":
                    for tgt in st.get("targets") or []:
                        add_edge(a["name"], tgt, st["msgType"], "message")
                elif k == "assign_role_task":
                    tname = st.get("taskName") or "role_task"
                    for r in ir.get("roles") or []:
                        add_edge(a["name"], r["name"], f"assign {tname}", "governance")
    for ag in ir.get("agents") or []:
        for tb in ag.get("tools") or []:
            add_edge(ag["name"], tb["toolName"], "tool", "tool")
        for er in ag.get("emits") or []:
            for tgt in er.get("targets") or []:
                add_edge(ag["name"], tgt, er["msgType"], "message")

    att = bundle.get("attestation") or {}
    return {
        "orgName": ir.get("name", "auto-org"),
        "version": ir.get("version", "0.1.0"),
        "orgVersion": ir.get("version", "0.1.0"),
        "verified": bool(att.get("passed", True)),
        "exploredStates": int(att.get("exploredStates", 0)),
        "verification": {
            "passed": bool(att.get("passed", True)),
            "exploredStates": int(att.get("exploredStates", 0)),
            "transitionsExplored": int(att.get("transitionsExplored", 0)),
            "elapsedMs": 0,
        },
        "nodes": nodes,
        "edges": edges,
        "domains": [
            {
                "name": d.get("name"),
                "exports": d.get("exportsMsgs") or [],
                "imports": d.get("importsMsgs") or [],
                "actors": d.get("actors") or [],
                "agents": d.get("agents") or [],
                "assumes": d.get("assumes") or [],
                "guarantees": d.get("guarantees") or [],
            }
            for d in (ir.get("domainDecls") or [])
        ],
    }


def _gate_match(actor: str, role: str, task: str, bound_hash: str, task_id: str | None) -> dict[str, Any]:
    """Selects one parked role task; the engine's task id tells apart tasks with the same actor, role, task and hash."""
    match = {"actor": actor, "role": role, "task": task, "bound_hash": bound_hash}
    if task_id is not None:
        match["task_id"] = task_id
    return match


def _field_type(field: dict[str, Any]) -> str:
    raw = field.get("typeName") or field.get("type") or "Str"
    return raw if isinstance(raw, str) else raw["name"]


def _dispatch_schema(ir: dict[str, Any]) -> dict[str, Any]:
    messages = ir.get("messages") or []
    declared = {m["name"] for m in messages}
    routes: list[dict[str, str]] = []

    def add_route(sender: str, target: str, msg_type: str) -> None:
        if msg_type not in declared or validate_external_ingress(ir, sender, msg_type):
            return
        if validate_external_ingress_target(ir, target):
            return
        route = {"externalSender": sender, "targetActor": target, "msgType": msg_type}
        if route not in routes:
            routes.append(route)

    for actor in ir.get("actors") or []:
        for handler in actor.get("handlers") or []:
            if handler.get("handlerKind", "message") != "message":
                continue
            for sender in handler.get("allowedSources") or []:
                add_route(sender, actor["name"], handler["msgType"])
    for agent in ir.get("agents") or []:
        for msg_type in agent.get("receives") or []:
            add_route("*", agent["name"], msg_type)

    external = {r["msgType"] for r in routes}
    return {
        "routes": routes,
        "messages": [
            {"name": m["name"], "fields": [
                {"name": f["name"], "typeName": _field_type(f)}
                for f in m.get("fields") or []
            ]}
            for m in messages if m["name"] in external
        ],
        "enums": [{"name": e["name"], "values": e["values"]} for e in ir.get("enums") or []],
    }


def _derive_default_entry(bundle: dict[str, Any]) -> dict[str, Any]:
    ir = bundle["ir"]
    sender, target, msg_type = "Client", "", ""
    for v in ir.get("verifications") or []:
        for em in v.get("externalEmits") or []:
            sender, target, msg_type = em["externalName"], em["targetActor"], em["msgType"]
            break
        if target:
            break
    if not target:
        actors = ir.get("actors") or []
        if actors and actors[0].get("handlers"):
            h0 = actors[0]["handlers"][0]
            sender = (h0.get("allowedSources") or ["Client"])[0]
            target = actors[0]["name"]
            msg_type = h0["msgType"]

    msg_decl = next((m for m in (ir.get("messages") or []) if m["name"] == msg_type), None)
    fields: list[dict[str, str]] = []
    id_field: str | None = None
    if msg_decl:
        for f in msg_decl.get("fields") or []:
            tname = _field_type(f)
            fields.append({"name": f["name"], "type": tname})
            if id_field is None and tname == "Id":
                id_field = f["name"]

    return {
        "externalSender": sender,
        "targetActor": target,
        "msgType": msg_type,
        "idField": id_field,
        "fields": fields,
    }


class AutoOrgVisualizerServer:
    """Live SSE + REST visualizer host for `AutoOrgLangGraphEngine` serving the shared SVG UI."""

    def __init__(
        self,
        engine: Any,
        host: str = "127.0.0.1",
        port: int = 5179,
        scenarios: list[dict[str, Any]] | None = None,
        inbox: Any = None,
        authorize_read: Callable[[BaseHTTPRequestHandler], bool] | None = None,
        authorize_write: Callable[[BaseHTTPRequestHandler, bytes], bool] | None = None,
        allow_anonymous_loopback: bool = False,
    ) -> None:
        """`authorize_read` gates every GET route (UI, Mission Control, bootstrap, SSE, sandboxes); `authorize_write`
        gates every POST/DELETE route and receives the raw body. When a callback is omitted the route is denied, unless
        `allow_anonymous_loopback=True` opts in for local development, which allows direct loopback requests only
        (see `is_direct_loopback_request`). Cross-site browser writes are always rejected."""
        self.engine = engine
        anonymous: Callable[[BaseHTTPRequestHandler], bool] = (
            is_direct_loopback_request if allow_anonymous_loopback else (lambda _h: False))
        self._authorize_read = authorize_read if authorize_read is not None else anonymous
        self._authorize_write = authorize_write if authorize_write is not None else (lambda h, _raw: anonymous(h))
        self.scenarios = scenarios or []
        self.interactive_mode = True
        self._lock = threading.Lock()
        self._subscribers: dict[str, queue.Queue[str]] = {}
        self._pending_role_tasks: dict[str, dict[str, Any]] = {}
        self._topology = build_topology(engine.bundle, engine.bindings)
        self._default_entry = _derive_default_entry(engine.bundle)
        self._ui_html = (Path(__file__).parent / "viz_ui.html").read_text(encoding="utf-8")
        # UI dispatches go through the durable inbox (lanes, dedup, visible queue depth) unless `[ingress] inbox = "off"`.
        # Without `inbox`, it shares the engine's inbox with an `OrgHttpIngressServer` on the same engine.
        self._owns_inbox = inbox is None
        self.inbox = inbox if inbox is not None else self._create_inbox()
        self._remove_interrupt_handler = (self.inbox.add_interrupt_handler(
            lambda corr_id, res: self._handle_result(corr_id, res, final_event=False)) if self.inbox is not None else None)
        self._last_queue: tuple[int, float] | None = None
        self._stopped = threading.Event()

        prev_signal = engine.on_signal

        def _on_sig(sig_type: str, corr_id: str, data: dict[str, Any]) -> None:
            if sig_type == "flight" and data.get("eventKind") == "HOT_SWAP_LAW":
                self._topology = build_topology(engine.bundle, engine.bindings)
                self._default_entry = _derive_default_entry(engine.bundle)
                self.broadcast("deployment", {})
            self.broadcast(sig_type, {"correlationId": corr_id, "data": data})
            if prev_signal is not None:
                prev_signal(sig_type, corr_id, data)

        engine.on_signal = _on_sig
        self._server = ThreadingHTTPServer((host, port), self._make_handler())
        self.port = self._server.server_address[1]
        self.base_url = f"http://{host}:{self.port}"
        self._thread: threading.Thread | None = None

    def broadcast(self, event_type: str, payload: dict[str, Any]) -> None:
        msg = json.dumps({"eventType": event_type, "payload": payload})
        with self._lock:
            for q in list(self._subscribers.values()):
                try:
                    q.put_nowait(msg)
                except queue.Full:
                    # An authoritative snapshot supersedes the incomplete backlog.
                    while True:
                        try:
                            q.get_nowait()
                        except queue.Empty:
                            break
                    q.put_nowait('{"eventType":"resync","payload":{}}')

    def start(self) -> None:
        if self.inbox is not None:
            if self._owns_inbox:
                self.inbox.start()
            threading.Thread(target=self._queue_loop, name="aorg-viz-queue", daemon=True).start()
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stopped.set()
        with self._lock:
            for q in list(self._subscribers.values()):
                try:
                    q.put_nowait("__CLOSE__")
                except queue.Full:
                    pass
        self._server.shutdown()
        self._server.server_close()
        if self.inbox is not None:
            if self._remove_interrupt_handler is not None:
                self._remove_interrupt_handler()
            if self._owns_inbox:
                from .ingress_inbox import release_shared_inbox
                release_shared_inbox(self.engine, self.inbox)

    def _create_inbox(self) -> Any:
        if not hasattr(self.engine, "create_ingress_inbox"):
            return None
        from .bindings import effective_ingress_inbox
        from .inbox_stores import inbox_enabled_for
        bindings = getattr(self.engine, "bindings", None) or {}
        mode = effective_ingress_inbox(bindings.get("ingress"))
        if not inbox_enabled_for(mode, bindings.get("actors")):
            return None
        from .ingress_inbox import acquire_shared_inbox
        # The visualizer runs no stale-batch reaper, so the inbox recovers the outbox itself.
        return acquire_shared_inbox(self.engine, lambda: self.engine.create_ingress_inbox(pod_id="visualizer", recover_outboxes=True))

    def publish_queue(self) -> None:
        """Broadcasts `ingress_queue` (depth and oldest entry age) when it changed since the last broadcast."""
        try:
            stats = self.inbox.dispatcher.refresh_stats()
        except Exception:
            return
        current = (stats.depth, round(stats.oldest_age_sec, 1))
        with self._lock:
            if current == self._last_queue:
                return
            self._last_queue = current
        self.broadcast("ingress_queue", {"depth": stats.depth, "oldestAge": current[1], "dead": stats.dead, "lanes": stats.lanes})

    def _queue_loop(self) -> None:
        while not self._stopped.wait(1.0):
            with self._lock:
                listening = bool(self._subscribers)
            if listening:
                self.publish_queue()

    def _dispatch_through_inbox(self, corr_id: str, sender: str, target: str, msg_type: str, payload: dict[str, Any],
                                raw: bytes) -> tuple[int, dict[str, Any]]:
        from .ingress_inbox import IngressRejectedError, IngressSubmission, InboxStatus, sha256_hex, validate_external_route
        from .kernel import OrgEnvelope

        def refused(status: int, code: str, error: str) -> tuple[int, dict[str, Any]]:
            self.broadcast("run_completed", {"correlationId": corr_id, "ok": False, "error": error, "code": code})
            return status, {"ok": False, "correlationId": corr_id, "code": code, "error": error}

        target_err = validate_external_ingress_target(self.engine.ir, target)
        if target_err is not None:
            return refused(404, "target_not_found", target_err)
        route_err = validate_external_route(self.engine.ir, target, sender, msg_type)
        if route_err is not None:
            return refused(422, "route_rejected", route_err)
        envelope_id = uuid.uuid4().hex
        try:
            admitted = self.inbox.admit(IngressSubmission(
                OrgEnvelope(envelope_id, corr_id, sender, target, msg_type, payload), sha256_hex(raw), self.inbox.pod_id,
                response_mode="async"))
        except IngressRejectedError as exc:
            return refused(exc.status_code, exc.code, str(exc))
        self.publish_queue()

        def wait() -> None:
            done = self.inbox.wait_for_terminal(envelope_id, None)
            with self._lock:
                parked = any(p["correlationId"] == corr_id for p in self._pending_role_tasks.values())
            if not parked:
                ok = done is not None and done.status == InboxStatus.COMPLETED
                self.broadcast("run_completed", {
                    "correlationId": corr_id, "ok": ok, "receiptId": admitted.receipt_id,
                    "status": done.status if done is not None else None, "outcome": done.outcome if done is not None else None,
                    "error": None if ok else ((done.last_error if done is not None else None) or "The message did not complete."),
                })
            self.publish_queue()

        threading.Thread(target=wait, name="aorg-viz-wait", daemon=True).start()
        return 202, {"correlationId": corr_id, "envelopeId": envelope_id, "receiptId": admitted.receipt_id,
                     "status": admitted.entry.status, "lanePosition": admitted.lane_position, "duplicate": admitted.duplicate}

    def __enter__(self) -> AutoOrgVisualizerServer:
        self.start()
        return self

    def __exit__(self, *args: Any) -> None:
        self.stop()

    def _handle_result(self, corr_id: str, res: dict[str, Any], final_event: bool = True) -> None:
        from .role_tasks import build_default_response
        while "__interrupt__" in res:
            intr = res["__interrupt__"][0]
            req = intr.value if hasattr(intr, "value") else intr
            task_name = req.get("task") or ""
            if not self.interactive_mode:
                tdecl = next((t for t in (self.engine.ir.get("roleTasks") or []) if t["name"] == task_name), None)
                auto_resp = build_default_response(self.engine.ir, tdecl, prefer_authorize=True) if tdecl else {}
                res = self.engine.resume_role_task(
                    corr_id,
                    {"timed_out": False, "response": auto_resp, "principal": "auto-responder@local", "reason": "Auto-responded"},
                    match=_gate_match(req["actor"], req["role"], task_name, req.get("bound_hash", ""), req.get("task_id")),
                )
                continue
            task_id = req.get("task_id") or f"rt_{uuid.uuid4().hex[:8]}"
            pending_obj = {
                "taskId": task_id,
                "correlationId": corr_id,
                "actorName": req["actor"],
                "actorKey": req.get("key") or "__singleton__",
                "roleName": req["role"],
                "taskName": task_name,
                "boundHash": req.get("bound_hash", ""),
                "contextArgs": req.get("context_args") or {},
                "schema": req.get("schema"),
                "actorStateSnapshot": req.get("actor_state") or {},
                "gateTaskId": req.get("task_id"),
            }
            with self._lock:
                self._pending_role_tasks[task_id] = pending_obj
            self.broadcast("role_task_pending", pending_obj)
            return
        if final_event:
            self.broadcast("run_completed", {"correlationId": corr_id, "ok": True})

    def _run_dispatch(self, corr_id: str, sender: str, target: str, msg_type: str, payload: dict[str, Any]) -> None:
        self.broadcast("run_started", {"correlationId": corr_id, "msgType": msg_type, "target": target})
        try:
            res = self.engine.submit_external(corr_id, sender, target, msg_type, payload)
            self._handle_result(corr_id, res)
        except Exception as exc:
            self.broadcast("run_completed", {"correlationId": corr_id, "ok": False, "error": str(exc)})

    def _pending_snapshot(self) -> list[dict[str, Any]]:
        with self._lock:
            return list(self._pending_role_tasks.values())

    def _make_handler(self):
        parent = self
        started = time.monotonic()
        content_types = {".html": "text/html", ".css": "text/css", ".js": "text/javascript"}
        mission_dir = Path(__file__).with_name("mission")
        if not mission_dir.is_dir():
            mission_dir = Path(__file__).resolve().parents[3] / "mission-control"
        mission = {
            f"/mission/{file.name}": (content_types[file.suffix], file.read_bytes())
            for file in mission_dir.glob("*")
            if (file.name == "index.html" or file.suffix in {".js", ".css"})
            and not file.is_symlink() and file.is_file()
        }

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, fmt: str, *args: Any) -> None:
                return

            def _json(self, status: int, data: dict[str, Any]) -> None:
                self._send(status, "application/json", json.dumps(data).encode("utf-8"))

            def _send(self, status: int, content_type: str, raw: bytes) -> None:
                self.send_response(status)
                self.send_header("Content-Type", content_type)
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def _unauthorized(self) -> None:
                self._json(401, {"ok": False, "error": "Unauthorized."})

            def _read_body(self) -> bytes | None:
                if self.headers.get("Transfer-Encoding") is not None:
                    # Bodies are read by Content-Length only, so authorization always sees the exact bytes sent.
                    self.close_connection = True
                    self._json(411, {"error": "Transfer-Encoding is not supported; send Content-Length"})
                    return None
                try:
                    length = int(self.headers.get("Content-Length", "0"))
                except ValueError:
                    length = -1
                if length < 0:
                    self._json(400, {"error": "Invalid Content-Length"})
                    return None
                if length > MAX_VIZ_BODY_BYTES:
                    self._json(413, {"error": "Request body exceeds 1 MiB limit"})
                    return None
                if length == 0:
                    return b""
                # Bound the whole body read (not each recv) so a trickling client cannot hold this thread.
                previous = self.connection.gettimeout()
                deadline = time.monotonic() + VIZ_BODY_READ_TIMEOUT_SEC
                chunks: list[bytes] = []
                received = 0
                try:
                    while received < length:
                        remaining = deadline - time.monotonic()
                        if remaining <= 0:
                            break
                        self.connection.settimeout(remaining)
                        chunk = self.rfile.read1(min(65536, length - received))
                        if not chunk:
                            break
                        chunks.append(chunk)
                        received += len(chunk)
                except (TimeoutError, OSError):
                    pass
                finally:
                    self.connection.settimeout(previous)
                raw = b"".join(chunks)
                if len(raw) != length:
                    self.close_connection = True
                    self._json(408, {"error": "Request body was not received in time"})
                    return None
                return raw

            def _reject_unsafe_write(self, raw: bytes, require_json: bool) -> bool:
                """Blocks cross-site request forgery and unauthorized writes; mirrors .NET `RejectUnsafeBrowserWrite`.
                JSON routes require `application/json`, which a cross-site form or no-preflight fetch cannot send."""
                content_type = (self.headers.get("Content-Type") or "").split(";", 1)[0].strip().lower()
                if require_json and content_type != "application/json":
                    self._json(415, {"ok": False, "error": "Content-Type must be application/json."})
                    return True
                if is_cross_origin_browser_request(self):
                    self._json(403, {"ok": False, "error": "Cross-origin requests are not allowed."})
                    return True
                if not parent._authorize_write(self, raw):
                    self._unauthorized()
                    return True
                return False

            def do_GET(self) -> None:
                path = self.path.split("?", 1)[0]
                if not parent._authorize_read(self):
                    self._unauthorized()
                    return
                if path == "/":
                    self._send(200, "text/html; charset=utf-8", parent._ui_html.encode("utf-8"))
                    return

                if path == "/mission/discovery":
                    caps = ["bootstrap", "roleTasks", "roleTaskQueue", "state", "flights", "dispatch", "memories", "stream"]
                    if getattr(parent.engine, "sandboxes", None) is not None:
                        caps.append("sandboxes")
                    self._json(200, {
                        "protocolVersion": 1,
                        "runtime": "Python",
                        "mode": "visualizer",
                        "capabilities": caps,
                        "cluster": "Standalone",
                        "node": {
                            "id": str(os.getpid()),
                            "uptimeSeconds": time.monotonic() - started,
                            "cpuSeconds": time.process_time(),
                            "processors": os.cpu_count() or 1,
                        },
                    })
                    return

                if path == "/v1/sandboxes" or path.startswith("/v1/sandboxes/"):
                    self._handle_sandbox_get(path)
                    return

                if path in ("/mission", "/mission/"):
                    path = "/mission/index.html"
                if path in mission:
                    content_type, raw = mission[path]
                    self._send(200, f"{content_type}; charset=utf-8", raw)
                    return

                if path == "/api/role-tasks/pending":
                    self._json(200, {"pending": parent._pending_snapshot()})
                    return

                if path == "/api/bootstrap":
                    memories = {}
                    for m in parent.engine.ir.get("memories") or []:
                        b = parent.engine.memory.get_shared_backend(m["name"])
                        memories[m["name"]] = {
                            "kind": m["kind"],
                            "classification": m["classification"],
                            "canonical": b.read_all(),
                            "staged": [{"proposedBy": a, "entry": e} for a, e in b.peek_staged()],
                        }
                        if isinstance(b, InMemoryStoreBackend):
                            memories[m["name"]]["conditionalCuration"] = True
                    actor_states = {
                        an: {
                            k: {fk: (sorted(fv) if isinstance(fv, set) else fv) for fk, fv in list(st.fields.items())}
                            for k, st in list(by_k.items())
                        }
                        for an, by_k in list(parent.engine.actor_states.items())
                    }
                    self._json(200, {
                        "topology": parent._topology,
                        "defaultEntry": parent._default_entry,
                        "dispatchSchema": _dispatch_schema(parent.engine.ir),
                        "bundle": {
                            "contractSha256": parent.engine.bundle.get("contractSha256", ""),
                            "lawSha256": parent.engine.bundle.get("lawSha256", ""),
                            "attestation": parent.engine.bundle.get("attestation"),
                        },
                        "aorgSource": parent.engine.bundle.get("rawSource", ""),
                        "tlaSource": "",
                        "scenarios": parent.scenarios,
                        "interactiveRoleTasks": parent.interactive_mode,
                        "pendingRoleTasks": parent._pending_snapshot(),
                        "actorStates": actor_states,
                        "memories": memories,
                        "flights": list(parent.engine.flight_log),
                    })
                    return

                if path == "/api/stream":
                    sub_id = uuid.uuid4().hex
                    q: queue.Queue[str] = queue.Queue(maxsize=256)
                    with parent._lock:
                        parent._subscribers[sub_id] = q
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream")
                    self.send_header("X-Accel-Buffering", "no")
                    self.send_header("Cache-Control", "no-cache")
                    # An SSE response has no content length. EOF lets EventSource reconnect.
                    self.send_header("Connection", "close")
                    self.close_connection = True
                    self.end_headers()
                    try:
                        self.wfile.write(f'data: {{"eventType":"connected","payload":{{"subscriberId":"{sub_id}"}}}}\n\n'.encode("utf-8"))
                        self.wfile.flush()
                        while True:
                            try:
                                item = q.get(timeout=15.0)
                            except queue.Empty:
                                self.wfile.write(b": keepalive\n\n")
                                self.wfile.flush()
                                continue
                            if item == "__CLOSE__":
                                break
                            self.wfile.write(f"data: {item}\n\n".encode("utf-8"))
                            self.wfile.flush()
                    except Exception:
                        pass
                    finally:
                        with parent._lock:
                            parent._subscribers.pop(sub_id, None)
                    return

                self._json(404, {"error": "not_found"})

            def do_POST(self) -> None:
                try:
                    path = self.path.split("?", 1)[0]
                    raw = self._read_body()
                    if raw is None:
                        return
                    if self._reject_unsafe_write(raw, require_json=not path.startswith("/v1/sandboxes/")):
                        return
                    try:
                        body = json.loads(raw.decode("utf-8")) if raw else {}
                    except Exception:
                        self._json(400, {"error": "Malformed JSON body"})
                        return
                    if not isinstance(body, dict):
                        self._json(400, {"error": "JSON body must be an object"})
                        return

                    if path == "/api/dispatch":
                        corr_id = body.get("correlationId") or f"RUN-{int(time.time()) % 10000:04d}"
                        sender = body.get("externalSender") or parent._default_entry["externalSender"]
                        target = body.get("targetActor") or parent._default_entry["targetActor"]
                        msg_type = body.get("msgType") or parent._default_entry["msgType"]
                        payload = dict(body.get("payload") or {})
                        spoof_err = validate_external_ingress(parent.engine.ir, sender, msg_type)
                        if spoof_err is not None:
                            self._json(403, {"error": spoof_err})
                            return

                        mdecl = next((m for m in (parent.engine.ir.get("messages") or []) if m["name"] == msg_type), None)
                        id_field = None
                        if mdecl:
                            for f in mdecl.get("fields") or []:
                                if _field_type(f) == "Id":
                                    id_field = f["name"]
                                    break
                        if id_field:
                            if not payload.get(id_field):
                                payload[id_field] = corr_id
                            else:
                                corr_id = str(payload[id_field])

                        if parent.inbox is not None:
                            parent.broadcast("run_started", {"correlationId": corr_id, "msgType": msg_type, "target": target})
                            status, result = parent._dispatch_through_inbox(corr_id, sender, target, msg_type, payload, raw)
                            self._json(status, result)
                            return
                        threading.Thread(
                            target=parent._run_dispatch,
                            args=(corr_id, sender, target, msg_type, payload),
                            daemon=True,
                        ).start()
                        self._json(202, {"correlationId": corr_id})
                        return

                    if path.startswith("/api/role-tasks/") and path.endswith("/respond"):
                        from .role_tasks import validate_role_task_response
                        task_id = unquote(path[len("/api/role-tasks/"):-len("/respond")])
                        with parent._lock:
                            pending = parent._pending_role_tasks.get(task_id)
                        if pending is None:
                            self._json(404, {"resolved": False})
                            return
                        raw_resp = body.get("response") if isinstance(body.get("response"), dict) else {}
                        tdecl = next((t for t in (parent.engine.ir.get("roleTasks") or []) if t["name"] == pending["taskName"]), None)
                        validated = dict(raw_resp)
                        if tdecl is not None:
                            vok, coerced, verr = validate_role_task_response(parent.engine.ir, tdecl, raw_resp)
                            if not vok:
                                self._json(400, {"resolved": False, "error": verr})
                                return
                            validated = coerced
                        with parent._lock:
                            pending = parent._pending_role_tasks.pop(task_id, None)
                        if pending is None:
                            self._json(404, {"resolved": False})
                            return
                        principal = body.get("principal") or "operator@local"
                        reason = body.get("reason") or "Responded in Visualizer"
                        resp_obj = {"timed_out": False, "response": validated, "principal": principal, "reason": reason}
                        parent.broadcast("role_task_resolved", {"taskId": task_id, "response": resp_obj})

                        def _resume() -> None:
                            try:
                                next_res = parent.engine.resume_role_task(pending["correlationId"], resp_obj, match=_gate_match(
                                    pending["actorName"], pending["roleName"], pending["taskName"], pending["boundHash"], pending.get("gateTaskId"),
                                ))
                                parent._handle_result(pending["correlationId"], next_res)
                            except Exception as exc:
                                parent.broadcast("run_completed", {"correlationId": pending["correlationId"], "ok": False, "error": str(exc)})

                        threading.Thread(target=_resume, daemon=True).start()
                        self._json(200, {"resolved": True})
                        return

                    if path == "/api/role-tasks/mode":
                        parent.interactive_mode = bool(body.get("interactive", True))
                        parent.broadcast("role_task_mode", {"interactive": parent.interactive_mode})
                        self._json(200, {"interactive": parent.interactive_mode})
                        return

                    if path.startswith("/api/memory/") and path.endswith("/curate"):
                        store_name = unquote(path[len("/api/memory/"):-len("/curate")])
                        try:
                            b = parent.engine.memory.get_shared_backend(store_name)
                        except KeyError:
                            self._json(404, {"error": f"Unknown memory store '{store_name}'"})
                            return
                        action = body.get("action", "promote")
                        idx = body.get("index")
                        if "expectedProposal" in body:
                            expected = body["expectedProposal"]
                            if type(idx) is not int or idx < 0:
                                self._json(400, {"error": "Expected a non-negative integer index"})
                                return
                            if not isinstance(expected, dict) or not all(
                                isinstance(expected.get(key), str) for key in ("proposedBy", "entry")
                            ):
                                self._json(400, {"error": "Invalid expectedProposal"})
                                return
                            if not isinstance(b, InMemoryStoreBackend):
                                self._json(409, {"error": "Conditional curation is not supported"})
                                return
                            count = b.curate_staged_if_matches(
                                idx, (expected["proposedBy"], expected["entry"]), promote=(action != "discard")
                            )
                            if count is None:
                                self._json(409, {"error": "Staged proposal has changed"})
                                return
                        elif isinstance(idx, int):
                            count = parent.engine.memory.curate_staged_at_index(store_name, idx, promote=(action != "discard"))
                        elif action == "discard":
                            b.clear_staged()
                            count = 0
                        else:
                            count = b.curate_staged()
                        parent.broadcast("memory_state", {
                            "correlationId": "curator",
                            "data": {
                                "store": store_name,
                                "canonical": b.read_all(),
                                "staged": [{"proposedBy": a, "entry": e} for a, e in b.peek_staged()],
                            },
                        })
                        self._json(200, {"store": store_name, "promoted": count})
                        return

                    if path.startswith("/v1/sandboxes/"):
                        self._handle_sandbox_post(path)
                        return

                    self._json(404, {"error": "not_found"})
                except Exception as exc:
                    self._json(500, {"error": str(exc)})

            def do_DELETE(self) -> None:
                try:
                    path = self.path.split("?", 1)[0]
                    raw = self._read_body()
                    if raw is None or self._reject_unsafe_write(raw, require_json=False):
                        return
                    if path.startswith("/v1/sandboxes/"):
                        self._handle_sandbox_delete(path)
                        return
                    self._json(404, {"error": "not_found"})
                except Exception as exc:
                    self._json(500, {"error": str(exc)})

            def _redact_profile(self, name: str, p: dict[str, Any]) -> dict[str, Any]:
                cid = p.get("cloud_identity") if isinstance(p.get("cloud_identity"), dict) else None
                return {
                    "name": name,
                    "image": p.get("image"),
                    "devcontainer": p.get("devcontainer"),
                    "hasSetupScript": bool(p.get("setup_script")),
                    "workdir": p.get("workdir", "/workspace"),
                    "persistUserToolchains": bool(p.get("persist_user_toolchains", True)),
                    "cpu": p.get("cpu", 2.0),
                    "memoryMb": p.get("memory_mb", 2048),
                    "diskMb": p.get("disk_mb", 10240),
                    "egress": p.get("egress", "deny_all"),
                    "allowedHosts": list(p.get("allowed_hosts") or []),
                    "envKeys": sorted(str(k) for k in (p.get("env") or {}).keys()),
                    "seedFiles": [
                        {"src": s.get("src") or s.get("file_store_scope"), "dest": s.get("dest", "/workspace"), "readOnly": bool(s.get("readonly", False))}
                        for s in (p.get("seed_files") or []) if isinstance(s, dict)
                    ],
                    "credentialRules": [
                        {
                            "name": c.get("name"),
                            "hosts": list(c.get("hosts") or []),
                            "header": c.get("header", "Authorization"),
                            "scheme": c.get("scheme", "Bearer"),
                            "secretSource": f"env:{c['secret_env']}" if c.get("secret_env") else "configured",
                        }
                        for c in (p.get("credentials") or []) if isinstance(c, dict)
                    ],
                    "cloudIdentity": None if cid is None else {
                        "awsRoleArn": cid.get("aws_role_arn"),
                        "azureManagedIdentityClientId": cid.get("azure_managed_identity_client_id"),
                        "gcpServiceAccount": cid.get("gcp_service_account"),
                        "tokenTtlSeconds": cid.get("token_ttl_sec", 600),
                    },
                }

            def _handle_sandbox_get(self, path: str) -> None:
                from urllib.parse import parse_qs, urlsplit
                from .sandbox import SandboxError

                mgr = getattr(parent.engine, "sandboxes", None)
                qs = parse_qs(urlsplit(self.path).query)
                if path == "/v1/sandboxes":
                    if mgr is None:
                        self._json(200, {"enabled": False, "backend": None, "summary": {"total": 0, "running": 0, "snapshotted": 0, "migrated": 0, "egressDenied": 0}, "profiles": [], "sandboxes": []})
                        return
                    agent_f = (qs.get("agent") or [""])[0]
                    state_f = (qs.get("state") or [""])[0].lower()
                    prof_f = (qs.get("profile") or [""])[0]
                    q_f = (qs.get("q") or [""])[0].lower()
                    leases = mgr.provider.list_leases(agent_f or None)
                    events = mgr.get_audit_events(limit=500)
                    filtered = [
                        l for l in leases
                        if (not state_f or l.state.lower() == state_f)
                        and (not prof_f or l.profile_name == prof_f)
                        and (not q_f or q_f in l.agent_name.lower() or q_f in l.thread_key.lower() or q_f in l.sandbox_id.lower() or q_f in l.profile_name.lower())
                    ]
                    filtered.sort(key=lambda l: l.last_active_utc or "", reverse=True)
                    profiles = [self._redact_profile(k, v) for k, v in (mgr.cfg.get("profiles") or {}).items() if isinstance(v, dict)]
                    self._json(200, {
                        "enabled": True,
                        "backend": mgr.provider.backend_name,
                        "backendDescription": mgr.provider.backend_description,
                        "summary": {
                            "total": len(leases),
                            "running": sum(1 for l in leases if l.state.lower() == "running"),
                            "snapshotted": sum(1 for l in leases if l.state.lower() == "snapshotted"),
                            "migrated": sum(1 for l in leases if l.migration_count > 0),
                            "egressDenied": sum(1 for e in events if e.kind == "egress_deny"),
                        },
                        "profiles": profiles,
                        "sandboxes": [l.to_dict() for l in filtered],
                    })
                    return

                if mgr is None:
                    self._json(404, {"error": "Sandboxes are not configured."})
                    return
                parts = [unquote(seg) for seg in path[len("/v1/sandboxes/"):].split("/") if seg]
                if parts and parts[0] == "lease":
                    ag = (qs.get("agent") or [""])[0]
                    tk = (qs.get("thread") or [""])[0]
                    action = parts[1] if len(parts) > 1 else ""
                elif len(parts) == 2:
                    ag, tk, action = parts[0], parts[1], ""
                elif len(parts) == 3:
                    ag, tk, action = parts[0], parts[1], parts[2]
                else:
                    self._json(404, {"error": "not_found"})
                    return

                if action == "":
                    lease = mgr.lease_store.load(ag, tk)
                    if lease is None:
                        self._json(404, {"error": f"Sandbox '{ag}/{tk}' not found."})
                        return
                    pcfg = mgr.get_profile(lease.profile_name)
                    self._json(200, {
                        "lease": lease.to_dict(),
                        "profile": self._redact_profile(lease.profile_name, pcfg) if pcfg else None,
                        "recentEvents": [e.to_dict() for e in mgr.get_audit_events(ag, tk, limit=100)],
                    })
                    return
                if action == "events":
                    self._json(200, {"events": [e.to_dict() for e in mgr.get_audit_events(ag, tk, limit=200)]})
                    return
                if action == "files":
                    rel_path = (qs.get("path") or ["."])[0]
                    read_flag = (qs.get("read") or [""])[0].lower() in ("1", "true")
                    dl_flag = (qs.get("download") or [""])[0].lower() in ("1", "true")
                    try:
                        if read_flag or dl_flag:
                            if not rel_path or rel_path == ".":
                                self._json(400, {"error": "Query parameter 'path' is required."})
                                return
                            res = mgr.provider.read_workspace_file(ag, tk, rel_path, 256 * 1024)
                            if res is None:
                                self._json(404, {"error": f"File '{rel_path}' not found."})
                                return
                            raw_bytes, fname = res
                            self.send_response(200)
                            self.send_header("X-Content-Type-Options", "nosniff")
                            self.send_header("Content-Security-Policy", "default-src 'none'; sandbox")
                            if dl_flag:
                                leaf = Path(fname).name
                                safe_name = "".join(
                                    "_" if (ord(ch) <= 0x1F or ord(ch) == 0x7F or ch in '"\\;/:') else ch
                                    for ch in leaf
                                ).strip() or "download"
                                self.send_header("Content-Type", "application/octet-stream")
                                self.send_header("Content-Disposition", f'attachment; filename="{safe_name}"')
                            else:
                                self.send_header("Content-Type", "text/plain; charset=utf-8")
                            self.send_header("Content-Length", str(len(raw_bytes)))
                            self.end_headers()
                            self.wfile.write(raw_bytes)
                            return
                        entries = mgr.provider.list_workspace_files(ag, tk, rel_path)
                        if entries is None:
                            self._json(404, {"error": f"Workspace '{ag}/{tk}' not found."})
                            return
                        self._json(200, {"path": rel_path, "entries": [e.to_dict() for e in entries]})
                        return
                    except SandboxError as exc:
                        self._json(404 if exc.code == "NOT_FOUND" else 400, {"error": str(exc), "code": exc.code})
                        return
                self._json(404, {"error": "not_found"})

            def _handle_sandbox_post(self, path: str) -> None:
                from urllib.parse import parse_qs, urlsplit
                mgr = getattr(parent.engine, "sandboxes", None)
                if mgr is None:
                    self._json(404, {"error": "Sandboxes are not configured."})
                    return
                qs = parse_qs(urlsplit(self.path).query)
                parts = [unquote(seg) for seg in path[len("/v1/sandboxes/"):].split("/") if seg]
                if len(parts) == 2 and parts[0] == "lease":
                    ag, tk, action = (qs.get("agent") or [""])[0], (qs.get("thread") or [""])[0], parts[1]
                elif len(parts) == 3:
                    ag, tk, action = parts[0], parts[1], parts[2]
                else:
                    self._json(404, {"error": "not_found"})
                    return
                if action == "snapshot":
                    lease = mgr.snapshot(ag, tk)
                    if lease is None:
                        self._json(404, {"error": "Sandbox not found."})
                        return
                    self._json(200, {"ok": True, "lease": lease.to_dict()})
                    return
                if action == "revoke-identity":
                    self._json(200, {"ok": True, "revoked": mgr.provider.revoke_active_identity(ag, tk)})
                    return
                self._json(404, {"error": "not_found"})

            def _handle_sandbox_delete(self, path: str) -> None:
                from urllib.parse import parse_qs, urlsplit
                mgr = getattr(parent.engine, "sandboxes", None)
                if mgr is None:
                    self._json(404, {"error": "Sandboxes are not configured."})
                    return
                qs = parse_qs(urlsplit(self.path).query)
                parts = [unquote(seg) for seg in path[len("/v1/sandboxes/"):].split("/") if seg]
                if len(parts) == 1 and parts[0] == "lease":
                    ag, tk = (qs.get("agent") or [""])[0], (qs.get("thread") or [""])[0]
                elif len(parts) == 2:
                    ag, tk = parts[0], parts[1]
                else:
                    self._json(404, {"error": "not_found"})
                    return
                purge = (qs.get("purge") or ["false"])[0].lower() in ("true", "1")
                ok = mgr.destroy(ag, tk, purge_workspace=purge)
                if not ok:
                    self._json(404, {"error": "Sandbox not found."})
                    return
                self._json(200, {"ok": True, "destroyed": True, "purged": purge})

        return Handler


def main(engine_factory: Any = None) -> None:
    parser = argparse.ArgumentParser(description="Launch the interactive SVG visualizer for a Python OrgBundle.")
    parser.add_argument("bundle", help="Path to compiled *.orgir.json OrgBundle")
    parser.add_argument("--bindings", required=True, help="Path to bindings/aorg.<env>.toml")
    parser.add_argument("--port", type=int, default=5179)
    args = parser.parse_args()

    if engine_factory is None:
        from autoorg.engine import AutoOrgLangGraphEngine
        engine_factory = AutoOrgLangGraphEngine.from_files
    engine = engine_factory(args.bundle, args.bindings)
    with AutoOrgVisualizerServer(engine, port=args.port, allow_anonymous_loopback=True) as viz:
        print(f"auto-org visualizer listening on {viz.base_url} (Ctrl+C to stop)")
        try:
            while True:
                time.sleep(1)
        except KeyboardInterrupt:
            pass


if __name__ == "__main__":
    main()
