"""Tests for issue #50 (rendezvous forward timeout vs owner commit) and issue #54 (internal delivery metrics, spans, cascade bound, agent reruns, health)."""
from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import threading
import time
from typing import Any

from autoorg import AgentTurnResult, AutoOrgLangGraphEngine, OrgClusterRouter, ProofPolicy
from autoorg_core.bundle import compute_contract_sha256
from autoorg_core.cluster import ClusterPeer, pick_owner
from autoorg_core.telemetry import delivery_metrics


def _make_slow_judge_bundle() -> dict[str, Any]:
    ir = {
        "name": "SlowJudgePyOrg",
        "version": "1.0.0",
        "messages": [
            {"name": "Work", "fields": [{"name": "id", "type": {"name": "Id"}}]},
            {"name": "Done", "fields": [{"name": "id", "type": {"name": "Id"}}]},
        ],
        "tools": [],
        "memories": [],
        "memoryGroups": [],
        "roles": [],
        "decisions": [],
        "judges": [{
            "name": "SlowJudge",
            "decisionTier": "fast",
            "params": [{"name": "body", "type": {"name": "Str"}}],
            "questions": [{"name": "risky", "kind": "noul", "prompt": "risky"}],
        }],
        "agents": [],
        "actors": [{
            "name": "Receiver",
            "keyBy": {"name": "id", "type": {"name": "Id"}},
            "memoryGroups": [],
            "stateFields": [{"name": "commits", "type": {"name": "Int"}, "defaultValue": {"$type": "lit", "value": 0}}],
            "handlers": [{
                "paramName": "w",
                "msgType": "Work",
                "allowedSources": ["Caller"],
                "body": [
                    {"$type": "let_judge", "varName": "j", "judgeName": "SlowJudge",
                     "args": [{"$type": "member", "target": {"$type": "ident", "name": "w"}, "member": "id"}]},
                    {
                        "$type": "if",
                        "condition": {"$type": "unary", "op": "!", "operand": {"$type": "member", "target": {"$type": "ident", "name": "j"}, "member": "risky"}},
                        "thenBranch": [
                            {"$type": "assign", "targetField": "commits", "value": {
                                "$type": "binary", "op": "+",
                                "left": {"$type": "ident", "name": "commits"},
                                "right": {"$type": "lit", "value": 1},
                            }},
                            {"$type": "emit", "msgType": "Done", "targets": ["External"],
                             "args": [{"$type": "member", "target": {"$type": "ident", "name": "w"}, "member": "id"}]},
                        ],
                        "elseBranch": [],
                    },
                ],
            }],
        }],
        "budgetDecls": [],
        "verifications": [],
    }
    return {
        "schemaVersion": "1.0",
        "orgName": ir["name"],
        "contractSha256": compute_contract_sha256(ir),
        "lawSha256": "1" * 64,
        "ir": ir,
        "attestation": {"tier": "dev_bfs", "passed": True},
    }


def _make_cascade_bundle() -> dict[str, Any]:
    def _step_actor(name: str, allowed: list[str], next_target: str, emit_msg: str) -> dict[str, Any]:
        return {
            "name": name,
            "keyBy": {"name": "id", "type": {"name": "Id"}},
            "memoryGroups": [],
            "stateFields": [{"name": "count", "type": {"name": "Int"}, "defaultValue": {"$type": "lit", "value": 0}}],
            "handlers": [{
                "paramName": "h",
                "msgType": "Hop",
                "allowedSources": allowed,
                "body": [
                    {"$type": "assign", "targetField": "count", "value": {
                        "$type": "binary", "op": "+",
                        "left": {"$type": "ident", "name": "count"},
                        "right": {"$type": "lit", "value": 1},
                    }},
                    {"$type": "emit", "msgType": emit_msg, "targets": [next_target],
                     "args": [{"$type": "member", "target": {"$type": "ident", "name": "h"}, "member": "id"}]},
                ],
            }],
        }

    ir = {
        "name": "CascadePyOrg",
        "version": "1.0.0",
        "messages": [
            {"name": "Hop", "fields": [{"name": "id", "type": {"name": "Id"}}]},
            {"name": "Ping", "fields": [{"name": "id", "type": {"name": "Id"}}]},
            {"name": "Pong", "fields": [{"name": "id", "type": {"name": "Id"}}]},
        ],
        "tools": [],
        "memories": [],
        "memoryGroups": [],
        "roles": [{"name": "Ops"}],
        "decisions": [],
        "judges": [],
        "actors": [
            _step_actor("StepA", ["Client"], "StepB", "Hop"),
            _step_actor("StepB", ["StepA"], "StepC", "Hop"),
            _step_actor("StepC", ["StepB"], "External", "Pong"),
        ],
        "agents": [{
            "name": "EchoAgent",
            "modelTier": "fast",
            "receives": ["Ping"],
            "emits": ["Pong"],
            "maxTurns": 1,
            "memoryGroups": [],
            "tools": [],
            "decisions": [],
            "directive": "echo",
            "escalatesToRole": "Ops",
        }],
        "budgetDecls": [],
        "verifications": [{"name": "CascadeBound", "bounds": {"MaxMailboxes": [2]}}],
    }
    return {
        "schemaVersion": "1.0",
        "orgName": ir["name"],
        "contractSha256": compute_contract_sha256(ir),
        "lawSha256": "b" * 64,
        "ir": ir,
        "attestation": {"tier": "dev_bfs", "passed": True},
    }


def test_rendezvous_slow_precommit_judge_exceeding_forward_timeout_commits_once(tmp_path):
    bindings = tmp_path / "aorg.toml"
    bindings.write_text("[actors]\nbackend = \"in_memory\"\n", encoding="utf-8")

    owner = AutoOrgLangGraphEngine(_make_slow_judge_bundle(), bindings, proof_policy=ProofPolicy.UNSAFE_UNVERIFIED)
    judge_calls = 0
    judge_lock = threading.Lock()

    def slow_eval_judge(jdecl: dict[str, Any], evidence: list[Any]):
        nonlocal judge_calls
        with judge_lock:
            judge_calls += 1
        time.sleep(0.35)
        return ({"risky": False}, "not risky", 350)

    owner.judge_driver.evaluate = slow_eval_judge  # type: ignore[method-assign]

    class _DeliverHandler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: Any) -> None:
            pass

        def do_POST(self) -> None:
            n = int(self.headers.get("Content-Length", "0"))
            body = json.loads(self.rfile.read(n).decode("utf-8"))
            outcome = owner.deliver_forwarded({
                "envelope_id": body["envelopeId"],
                "correlation_id": body["correlationId"],
                "sender": body["sender"],
                "target": body["target"],
                "msg_type": body["msgType"],
                "payload": body.get("payload") or {},
                "receiver_commit_only": bool(body.get("receiverCommitOnly", False)),
                "ingress_root": bool(body.get("ingressRoot", False)),
                "await_cascade": bool(body.get("awaitCascade", False)),
                "inbox_root": bool(body.get("inboxRoot", False)),
                "inbox_root_envelope_id": body.get("inboxRootEnvelopeId"),
            })
            raw = json.dumps({"ok": True}).encode("utf-8")
            try:
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(raw)))
                self.send_header("X-AutoOrg-Executed-Pod", "node-2")
                if outcome:
                    self.send_header("X-AutoOrg-Outcome", outcome)
                self.end_headers()
                self.wfile.write(raw)
            except (BrokenPipeError, ConnectionResetError):
                pass

    srv = ThreadingHTTPServer(("127.0.0.1", 0), _DeliverHandler)
    port = srv.server_port
    t = threading.Thread(target=srv.serve_forever, daemon=True)
    t.start()

    timeouts_recorded = 0
    latencies_recorded: list[str] = []
    dm = delivery_metrics()
    orig_timeout = dm.add_forward_timeout
    orig_latency = dm.record_forward_latency

    def spy_timeout() -> None:
        nonlocal timeouts_recorded
        timeouts_recorded += 1
        orig_timeout()

    def spy_latency(seconds: float, outcome: str) -> None:
        latencies_recorded.append(outcome)
        orig_latency(seconds, outcome)

    dm.add_forward_timeout = spy_timeout  # type: ignore[method-assign]
    dm.record_forward_latency = spy_latency  # type: ignore[method-assign]
    try:
        ring = [
            ClusterPeer("node-1", "http://127.0.0.1:1"),
            ClusterPeer("node-2", f"http://127.0.0.1:{port}"),
        ]
        key_for_node2 = next(f"work-{i}" for i in range(1, 100) if pick_owner("Receiver", f"work-{i}", ring).peer_id == "node-2")

        router = OrgClusterRouter("node-1", "http://127.0.0.1:1", static_peers=ring, forward_timeout_sec=0.15)
        outcomes: list[str | None] = []
        forwarded, executed_on = router.route_or_forward(
            "Receiver",
            key_for_node2,
            {
                "envelope_id": f"env-{key_for_node2}",
                "correlation_id": key_for_node2,
                "sender": "Caller",
                "target": "Receiver",
                "msg_type": "Work",
                "payload": {"id": key_for_node2},
                "receiver_commit_only": True,
            },
            "node-1",
            on_outcome=outcomes.append,
        )

        assert forwarded is True
        assert executed_on == "node-2"
        assert outcomes == ["duplicate_ignored"]
        assert judge_calls == 1
        persisted = owner.actor_store.load_one("Receiver", key_for_node2)
        assert persisted is not None
        assert persisted.state.fields["commits"] == 1
        assert timeouts_recorded >= 1
        assert "timeout" in latencies_recorded and "ok" in latencies_recorded
    finally:
        dm.add_forward_timeout = orig_timeout  # type: ignore[method-assign]
        dm.record_forward_latency = orig_latency  # type: ignore[method-assign]
        srv.shutdown()
        srv.server_close()
        owner.close()


def test_delivery_metrics_span_cascade_bound_agent_reruns_and_health(tmp_path):
    bindings = tmp_path / "aorg.toml"
    bindings.write_text("[actors]\nbackend = \"in_memory\"\n", encoding="utf-8")

    engine = AutoOrgLangGraphEngine(_make_cascade_bundle(), bindings, proof_policy=ProofPolicy.UNSAFE_UNVERIFIED)
    engine.agent_runner.run = lambda *args, **kwargs: AgentTurnResult()  # type: ignore[method-assign]

    spans_seen: list[tuple[str, dict[str, Any]]] = []
    orig_start_span = engine.telemetry.start_span

    def spy_start_span(name: str, attributes: dict[str, Any] | None = None):
        spans_seen.append((name, dict(attributes or {})))
        return orig_start_span(name, attributes)

    engine.telemetry.start_span = spy_start_span  # type: ignore[method-assign]

    dm = delivery_metrics()
    recorded: dict[str, list[Any]] = {
        "receiver_wait": [],
        "lease_hold": [],
        "effect_latency": [],
        "outbox_recovered": [],
        "waiters": [],
        "agent_reruns": [],
        "cascade_depth": [],
    }
    orig = {
        "record_receiver_wait": dm.record_receiver_wait,
        "record_lease_hold": dm.record_lease_hold,
        "record_effect_latency": dm.record_effect_latency,
        "add_outbox_recovered": dm.add_outbox_recovered,
        "add_waiters": dm.add_waiters,
        "add_agent_rerun": dm.add_agent_rerun,
        "record_cascade_depth": dm.record_cascade_depth,
    }
    dm.record_receiver_wait = lambda s, o, k: (recorded["receiver_wait"].append((o, k)), orig["record_receiver_wait"](s, o, k))[1]  # type: ignore[method-assign]
    dm.record_lease_hold = lambda s, o: (recorded["lease_hold"].append(o), orig["record_lease_hold"](s, o))[1]  # type: ignore[method-assign]
    dm.record_effect_latency = lambda s, o, k: (recorded["effect_latency"].append((o, k)), orig["record_effect_latency"](s, o, k))[1]  # type: ignore[method-assign]
    dm.add_outbox_recovered = lambda o, r, c=1: (recorded["outbox_recovered"].append((o, r)), orig["add_outbox_recovered"](o, r, c))[1]  # type: ignore[method-assign]
    dm.add_waiters = lambda d, o, k: (recorded["waiters"].append(d), orig["add_waiters"](d, o, k))[1]  # type: ignore[method-assign]
    dm.add_agent_rerun = lambda o, a: (recorded["agent_reruns"].append((o, a)), orig["add_agent_rerun"](o, a))[1]  # type: ignore[method-assign]
    dm.record_cascade_depth = lambda depth, o: (recorded["cascade_depth"].append(depth), orig["record_cascade_depth"](depth, o))[1]  # type: ignore[method-assign]

    try:
        # 1. Cascade StepA -> StepB -> StepC -> External (depth 4 > MaxMailboxes 2)
        engine.submit_external("c-1", "Client", "StepA", "Hop", {"id": "k1"}, envelope_id="env-c1")
        assert any(ev["event_kind"] == "CASCADE_BOUND_EXCEEDED" for ev in engine.flight_log)
        assert any(d >= 3 for d in recorded["cascade_depth"])
        assert ("CascadePyOrg", "actor") in recorded["receiver_wait"]
        assert "CascadePyOrg" in recorded["lease_hold"]
        assert ("CascadePyOrg", "emit_message") in recorded["effect_latency"]
        assert sum(recorded["waiters"]) == 0
        assert engine.delivery_waiters == 0
        delivery_spans = [attrs for name, attrs in spans_seen if name == "org.delivery"]
        assert len(delivery_spans) >= 4

        # 2. Agent rerun detection
        engine.submit_external("c-ag", "Client", "EchoAgent", "Ping", {"id": "a1"}, envelope_id="env-ag-dup")
        assert recorded["agent_reruns"] == []
        engine.submit_external("c-ag", "Client", "EchoAgent", "Ping", {"id": "a1"}, envelope_id="env-ag-dup")
        assert recorded["agent_reruns"] == [("CascadePyOrg", "EchoAgent")]

        # 3. Pending outbox stats, delivery_health(), and startup/reaper recovery
        engine.submit_external("c-p", "Client", "StepA", "Hop", {"id": "k-p"}, envelope_id="env-p1", receiver_commit_only=True)
        health = engine.delivery_health()
        assert health["pendingBatches"] >= 1
        assert health["oldestPendingAgeSec"] >= 0.0
        assert health["waiters"] == 0

        assert engine.recover_pending_outboxes() > 0
        assert ("CascadePyOrg", "startup") in recorded["outbox_recovered"]

        engine.submit_external("c-r", "Client", "StepA", "Hop", {"id": "k-r"}, envelope_id="env-r1", receiver_commit_only=True)
        assert engine.recover_stale_distributed_outboxes(min_age_seconds=0.0) > 0
        assert ("CascadePyOrg", "reaper") in recorded["outbox_recovered"]
        assert engine.delivery_health()["pendingBatches"] == 0
    finally:
        for k, v in orig.items():
            setattr(dm, k, v)
        engine.close()
