"""
Reusable Python JSON-lines stdio TCK adapter (`aorg-tck/1.0`) for `aorg certify --adapter "..."`.

Any Python runtime built on `autoorg-core` (LangGraph, Google ADK, CrewAI, custom) can certify itself
in 3 lines of Python by calling `run_stdio_tck_adapter(runtime_name="my-runtime", engine_factory=...)`.
"""
from __future__ import annotations

import json
from pathlib import Path
import sys
from typing import Any, Callable

from .bindings import load_bindings, validate_bindings_config
from .bundle import ProofPolicy, verify_bundle_integrity
from .ingress import SignedApprovalVerifier
from .kernel import ActorInstanceState, OrgAclDeniedError, OrgEnvelope, PythonOrgStepKernel
from .memory_backends import OrgSecurityViolationError, ScopedMemoryBroker
from .visualizer import build_topology


def _serialize_state(st: ActorInstanceState) -> dict[str, Any]:
    return {
        "fields": {k: ({"__set__": sorted(v)} if isinstance(v, set) else v) for k, v in st.fields.items()},
        "processedIds": sorted(st.processed_envelope_ids),
        "stashed": [
            {
                "envelopeId": e.envelope_id,
                "correlationId": e.correlation_id,
                "sender": e.sender,
                "target": e.target,
                "msgType": e.msg_type,
                "payload": e.payload,
            }
            for e in st.stashed_envelopes
        ],
    }


def _deserialize_state(raw: dict[str, Any]) -> ActorInstanceState:
    fields = {
        k: (set(v["__set__"]) if isinstance(v, dict) and "__set__" in v else v)
        for k, v in (raw.get("fields") or {}).items()
    }
    stashed = [
        OrgEnvelope(
            envelope_id=e["envelopeId"],
            correlation_id=e["correlationId"],
            sender=e["sender"],
            target=e["target"],
            msg_type=e["msgType"],
            payload=e.get("payload") or {},
        )
        for e in (raw.get("stashed") or [])
    ]
    return ActorInstanceState(
        fields=fields,
        processed_envelope_ids=set(raw.get("processedIds") or []),
        stashed_envelopes=stashed,
    )


def _format_outbox_item(ob: dict[str, Any]) -> dict[str, Any]:
    k = ob["kind"]
    if k == "irreversible_tool":
        return {"kind": k, "tool": ob["tool"], "op": ob["op"], "idempotencyKey": ob["idempotency_key"]}
    if k == "emit":
        return {"kind": k, "target": ob["target"], "msgType": ob["msg_type"]}
    if k == "request_approval":
        return {"kind": k, "role": ob["role"], "boundHash": ob["bound_hash"]}
    if k == "append_memory":
        return {"kind": k, "memory": ob["memory"], "entry": ob["entry"]}
    if k == "curate_memory":
        return {"kind": k, "memory": ob["memory"], "entry": ob["entry"]}
    if k == "escalate":
        return {"kind": k, "role": ob["role"], "reason": ob["reason"]}
    return ob


def handle_tck_request(
    op: str,
    p: dict[str, Any],
    *,
    runtime_name: str,
    engine_factory: Callable[..., Any] | None = None,
) -> dict[str, Any]:
    if op == "hello":
        return {
            "runtime": runtime_name,
            "protocolVersion": "1.0",
            "capabilities": ["bundle", "kernel", "hot_swap", "crash_recovery", "memory", "bindings", "crypto", "shadow", "topology"],
        }

    if op == "verify_bundle":
        bundle = p["bundle"]
        policy = p.get("proofPolicy", "dev_bfs")
        verify_bundle_integrity(bundle, policy)
        return {"contractSha256": bundle["contractSha256"], "lawSha256": bundle["lawSha256"]}

    if op == "step_turn":
        bundle = p["bundle"]
        tunables = {k: float(v) for k, v in (p.get("tunables") or {}).items()} or None
        kernel = PythonOrgStepKernel(bundle, tunables)
        actor_name = p["actorName"]
        key = p["key"]
        st = _deserialize_state(p["state"]) if p.get("state") else kernel.create_initial_state(actor_name)
        eo = p["envelope"]
        env = OrgEnvelope(
            envelope_id=eo["envelopeId"],
            correlation_id=eo["correlationId"],
            sender=eo["sender"],
            target=eo["target"],
            msg_type=eo["msgType"],
            payload=eo.get("payload") or {},
        )
        try:
            sess = kernel.begin_turn(actor_name, key, st, env)
        except OrgAclDeniedError as exc:
            return {"outcome": "acl_denied", "detail": str(exc)}

        effs = list(p.get("effectResults") or [])
        ei = 0
        step = sess.advance()
        while step["outcome"] == "need_effect":
            val = effs[ei] if ei < len(effs) else None
            ei += 1
            step = sess.resume(step["continuation_id"], val)

        out = step["outcome"]
        if out == "committed":
            return {
                "outcome": "committed",
                "state": _serialize_state(step["state"]),
                "decisionsEvaluated": step.get("decisions_evaluated") or [],
                "outbox": [_format_outbox_item(ob) for ob in step["outbox"]],
                "unstashed": [
                    {
                        "envelopeId": u.envelope_id,
                        "correlationId": u.correlation_id,
                        "sender": u.sender,
                        "target": u.target,
                        "msgType": u.msg_type,
                        "payload": u.payload,
                    }
                    for u in (step.get("unstashed") or [])
                ],
            }
        if out == "stashed":
            return {"outcome": "stashed", "state": _serialize_state(step["state"])}
        return {"outcome": out, "errorCode": step.get("code"), "detail": step.get("detail")}

    if op == "hot_swap":
        if engine_factory is None:
            raise RuntimeError("hot_swap requires an engine_factory")
        base_bundle = p["baseBundle"]
        next_bundle = p["nextBundle"]
        bpath = Path(p["bindingsPath"])
        policy = p.get("proofPolicy", ProofPolicy.DEV_BFS)
        ledger_calls: list[dict[str, Any]] = []

        def ledger_tool(op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
            ledger_calls.append({"op": op_name, "args": args})
            return "ok"

        with engine_factory(
            base_bundle,
            bpath,
            tools={"LedgerApi": ledger_tool, "LookupApi": lambda op_, ctx, args: "ok"},
            externs={"clamp_bonus": lambda args: max(0, int(args["amount"]))},
            approval_handler=lambda req: {"approved": True, "principal": "tck", "reason": "ok"},
            proof_policy=policy,
        ) as eng:
            pre = p["preSwapEnvelope"]
            eng.submit_external(
                pre["correlationId"],
                pre["sender"],
                pre["target"],
                pre["msgType"],
                pre.get("payload") or {},
                envelope_id=pre["envelopeId"],
            )
            eng.hot_swap_bundle(next_bundle, proof_policy=policy)
            live_state = eng.actor_states.get(pre["target"], {}).get(pre["correlationId"])
            state_preserved = (
                live_state is not None
                and bool(live_state.fields.get("ready"))
                and pre["envelopeId"] in live_state.processed_envelope_ids
            )
            post_calls = 0
            post = p.get("postSwapEnvelope")
            if post is not None:
                before = len(ledger_calls)
                eng.submit_external(
                    post["correlationId"],
                    post["sender"],
                    post["target"],
                    post["msgType"],
                    post.get("payload") or {},
                    envelope_id=post["envelopeId"],
                )
                post_calls = len(ledger_calls) - before
            return {"swapped": True, "statePreserved": state_preserved, "postSwapToolCalls": post_calls}

    if op == "recover_outbox":
        if engine_factory is None:
            raise RuntimeError("recover_outbox requires an engine_factory")
        bundle = p["bundle"]
        bpath = Path(p["bindingsPath"])
        calls: list[dict[str, Any]] = []

        def ledger_tool(op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
            calls.append({"tool": "LedgerApi", "op": op_name, "idempotencyKey": ctx.get("idempotency_key") or ""})
            return "ok"

        with engine_factory(
            bundle,
            bpath,
            tools={"LedgerApi": ledger_tool, "LookupApi": lambda op_, ctx, args: "ok"},
            externs={"clamp_bonus": lambda args: max(0, int(args["amount"]))},
            approval_handler=lambda req: {"approved": True, "principal": "tck", "reason": "ok"},
        ) as eng:
            recovered = eng.recover_pending_outboxes()
            remaining = sum(len(b["effects"]) + len(b["replay_envelopes"]) for e in eng.actor_store.load_all() for b in e.pending_batches)
            return {
                "recoveredCount": recovered,
                "toolCalls": calls,
                "remainingPendingOutboxCount": remaining,
            }

    if op == "memory_test":
        bundle = p["bundle"]
        bpath = Path(p["bindingsPath"])
        cfg = load_bindings(bpath)
        broker = ScopedMemoryBroker(bundle, cfg.get("memories") or {}, base_dir=bpath.parent)
        broker.seed_canonical("SharedPlaybook", "canon-1")
        broker.propose("GateActor", [{"groupName": "OpsFull", "attenuatedPerms": None}], "SharedPlaybook", "prop-a")
        broker.propose("GateActor", [{"groupName": "OpsFull", "attenuatedPerms": None}], "SharedPlaybook", "prop-b")

        propose_quarantined = len(broker.peek_canonical("SharedPlaybook")) == 1 and len(broker.peek_staged("SharedPlaybook")) == 2
        reloaded = ScopedMemoryBroker(bundle, cfg.get("memories") or {}, base_dir=bpath.parent)
        quarantine_verified = len(reloaded.peek_staged("SharedPlaybook")) == 2

        broker.curate_staged_at_index("SharedPlaybook", 0, promote=True)
        selective_ok = (
            any("prop-a" in e for e in broker.peek_canonical("SharedPlaybook"))
            and len(broker.peek_staged("SharedPlaybook")) == 1
            and broker.peek_staged("SharedPlaybook")[0][1] == "prop-b"
        )

        unauth_denied = False
        try:
            broker.write_canonical("WorkerAgent", [{"groupName": "OpsReadOnly", "attenuatedPerms": None}], "SharedPlaybook", None, "evil")
        except (OrgSecurityViolationError, PermissionError):
            unauth_denied = True

        priv_isolated = False
        broker.write_private("WorkerAgent", "WorkerAgent", "scratch", "k", "secret")
        try:
            broker.read_private("OtherAgent", "WorkerAgent", "scratch")
        except (OrgSecurityViolationError, PermissionError):
            priv_isolated = True

        return {
            "proposeQuarantined": propose_quarantined,
            "quarantineVerified": quarantine_verified,
            "selectiveCurateOk": selective_ok,
            "unauthorizedWriteDenied": unauth_denied,
            "privateMemoryIsolated": priv_isolated,
        }

    if op == "validate_bindings":
        bundle = p["bundle"]
        bpath = Path(p["bindingsPath"])
        cfg = load_bindings(bpath)
        validate_bindings_config(cfg, bundle)
        return {"valid": True}

    if op == "verify_crypto":
        mode = p["mode"]
        if mode == "ingress":
            valid = SignedApprovalVerifier.verify_ingress_signature(
                secret=p["secret"],
                method=p["method"],
                path=p["path"],
                sender=p["sender"],
                idempotency_key=p["idempotencyKey"],
                timestamp=p["timestamp"],
                raw_body=p["rawBody"].encode("utf-8"),
                header_value=p["signature"],
            )
            return {"valid": valid}
        if mode == "approval":
            role = p["roleName"]
            verifier = SignedApprovalVerifier(
                p["orgName"],
                p["secret"],
                role_principals={role: list(p["allowedPrincipals"])},
            )
            ok, _ = verifier.verify({
                "correlationId": p["correlationId"],
                "actorName": p["actorName"],
                "roleName": role,
                "boundHash": p["boundHash"],
                "principalId": p["principalId"],
                "approved": bool(p["approved"]),
                "signatureHex": p["signatureHex"],
            })
            return {"valid": ok}
        raise ValueError(f"Unsupported crypto mode: {mode}")

    if op == "shadow_turn":
        if engine_factory is None:
            raise RuntimeError("shadow_turn requires an engine_factory")
        bundle = p["bundle"]
        bpath = Path(p["bindingsPath"])
        calls: list[dict[str, Any]] = []

        def ledger_tool(op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
            calls.append({"op": op_name, "args": args})
            return "ok"

        with engine_factory(
            bundle,
            bpath,
            tools={"LedgerApi": ledger_tool, "LookupApi": lambda op_, ctx, args: "ok"},
            externs={"clamp_bonus": lambda args: max(0, int(args["amount"]))},
            approval_handler=lambda req: {"approved": True, "principal": "tck", "reason": "ok"},
        ) as eng:
            for eo in p["envelopes"]:
                eng.submit_external(
                    eo["correlationId"],
                    eo["sender"],
                    eo["target"],
                    eo["msgType"],
                    eo.get("payload") or {},
                    envelope_id=eo["envelopeId"],
                )
            diverged = sum(1 for r in (eng.shadow_runner.records if eng.shadow_runner else []) if r["Diverged"])
            return {"primaryToolCalls": len(calls), "divergedCount": diverged}

    if op == "build_topology":
        return build_topology(p["bundle"])

    if op == "budget_test":
        from .budget import CorrelationBudgetTracker
        bundle = p["bundle"]
        cfg = load_bindings(Path(p["bindingsPath"]))
        tracker = CorrelationBudgetTracker((bundle.get("ir") or {}).get("budgetDecls"), cfg)
        tracker.record_tool_call("corr-budget-1", "LedgerApi")
        snap = tracker.get_snapshot("corr-budget-1")
        return {
            "breached": snap.breached,
            "totalUsd": snap.total_usd,
            "onExceededAction": snap.on_exceeded_action or "",
            "escalateRole": snap.escalate_role or "",
        }

    if op == "migrate_test":
        if engine_factory is None:
            raise RuntimeError("migrate_test requires an engine_factory")
        b1 = p["v1Bundle"]
        b2 = p["v2Bundle"]
        bpath = Path(p["bindingsPath"])
        policy = p.get("policy") or "migrate_in_place"
        with engine_factory(
            b1,
            bpath,
            tools={"LedgerApi": lambda op_, ctx, args: "ok", "LookupApi": lambda op_, ctx, args: "ok"},
            externs={"clamp_bonus": lambda args: max(0, int(args["amount"]))},
            approval_handler=lambda req: {"approved": True, "principal": "tck", "reason": "ok"},
        ) as eng:
            eng.submit_external("R1", "Client", "GateActor", "ContextReady", {"req_id": "R1"}, envelope_id="env-r1-ctx")
            eng.submit_external("R1", "Client", "GateActor", "WorkItem", {"req_id": "R1", "amount": 600, "score": 0.75, "flags": ""}, envelope_id="env-r1-work")
            eng.upgrade_bundle(b2, policy=policy)
            if policy == "migrate_in_place":
                st = eng.actor_states["GateActor"]["R1"].fields
                return {
                    "migratedAmount": int(st.get("migrated_amount", -1)),
                    "tierLabel": str(st.get("tier_label", "")),
                }
            else:
                eng.submit_external("R2", "Client", "GateActor", "ContextReady", {"req_id": "R2"}, envelope_id="env-r2-ctx")
                eng.submit_external("R2", "Client", "GateActor", "WorkItem", {"req_id": "R2", "amount": 450, "score": 0.75, "flags": ""}, envelope_id="env-r2-work")
                st1 = eng.actor_states["GateActor"]["R1"].fields
                st2 = eng.actor_states["GateActor"]["R2"].fields
                return {
                    "oldKeyRetainedV1Schema": "settled_amount" in st1 and "migrated_amount" not in st1,
                    "newKeyUsedV2Schema": int(st2.get("migrated_amount", -1)) == 450,
                }

    raise ValueError(f"Unsupported TCK op '{op}'")


def run_stdio_tck_adapter(
    runtime_name: str = "autoorg-core/python",
    engine_factory: Callable[..., Any] | None = None,
) -> None:
    """Serve `aorg-tck/1.0` JSON-lines requests over stdin/stdout until EOF."""
    for raw_line in sys.stdin:
        line = raw_line.strip()
        if not line:
            continue
        req = json.loads(line)
        req_id = req.get("id")
        op = req.get("op", "")
        params = req.get("params") or {}
        try:
            res = handle_tck_request(op, params, runtime_name=runtime_name, engine_factory=engine_factory)
            resp = {"id": req_id, "ok": True, "result": res}
        except Exception as exc:
            resp = {"id": req_id, "ok": False, "error": {"code": type(exc).__name__, "message": str(exc)}}
        sys.stdout.write(json.dumps(resp) + "\n")
        sys.stdout.flush()


if __name__ == "__main__":
    run_stdio_tck_adapter()
