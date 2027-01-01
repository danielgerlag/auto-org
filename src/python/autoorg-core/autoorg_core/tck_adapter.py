"""
Reusable Python JSON-lines stdio TCK adapter (`aorg-tck/2.0`) for `aorg certify --adapter "..."`.

Any Python runtime built on `autoorg-core` (LangGraph, Google ADK, CrewAI, custom) can certify itself
in 3 lines of Python by calling `run_stdio_tck_adapter(runtime_name="my-runtime", engine_factory=...)`.
"""
from __future__ import annotations

import base64
import json
from pathlib import Path
import sys
import threading
import time
from typing import Any, Callable

from .outbox_retry import OutboxRetryPolicy, parse_utc
from .bindings import OrgBindingsConfig, OrgBindingsValidationError, load_bindings, resolve_path, validate_against_bundle
from .bundle import OrgBundleIntegrityError, ProofPolicy, verify_bundle_integrity
from .effects import decode_effect_ledger
from .ingress import SignedRoleTaskVerifier
from .kernel import ActorInstanceState, OrgAclDeniedError, OrgEnvelope, PythonOrgStepKernel
from .memory_backends import MemoryAccessDeniedError, ScopedMemoryBroker
from .visualizer import build_topology


class _Refusal(Exception):
    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code


def _error_code(op: str, exc: Exception) -> str:
    """Translate known validator diagnostics only; never infer a refusal from the request."""
    if isinstance(exc, _Refusal):
        return exc.code
    message = str(exc)
    if op == "verify_bundle" and isinstance(exc, OrgBundleIntegrityError):
        if message.startswith("OrgBundle contract_sha256 mismatch"):
            return "CONTRACT_HASH_MISMATCH"
        if message.startswith(("OrgBundle law_sha256 for ", "OrgBundle law_sha256 mismatch")):
            return "INVALID_LAW_HASH"
        for diagnostic, code in (
            ("signature: attestation carries no signed certificate envelope", "SIGNATURE_REQUIRED"),
            ("signature: no DSSE signature verifies against a trusted proof key", "UNTRUSTED_SIGNATURE"),
            ("ir_sha256 mismatch", "CERTIFICATE_IR_MISMATCH"),
            ("vacuous proof:", "VACUOUS_PROOF"),
            ("decision table(s) lack a universal proof (skipped)", "SKIPPED_DECISIONS"),
        ):
            if diagnostic in message:
                return code
    if op == "hot_swap" and isinstance(exc, OrgBundleIntegrityError) and message.startswith("Hot-swap refused: Contract mismatch"):
        return "CONTRACT_CHANGED"
    if op == "ingress_lane" and isinstance(exc, ValueError) and message.startswith("Unknown actor or agent "):
        return "UNKNOWN_TARGET"
    if op == "inbox_codec" and isinstance(exc, ValueError) and message.startswith("Unsupported inbox entry schema"):
        return "UNKNOWN_INBOX_SCHEMA"
    if op == "validate_bindings" and isinstance(exc, OrgBindingsValidationError):
        if ".sandbox_profile " in message and "is not defined under" in message:
            return "UNKNOWN_SANDBOX_PROFILE"
        if "Unknown key " in message and " in [delivery]." in message:
            return "UNKNOWN_DELIVERY_KEY"
        for diagnostic, code in (
            ("outside proven finite range", "TUNABLE_RANGE"),
            ("[shadow].sample_rate must", "SHADOW_SAMPLE_RATE"),
            ("[threads].ttl_hours must", "THREAD_TTL"),
            ("].egress must", "SANDBOX_EGRESS"),
            ("[delivery].receiver_wait_ms must", "DELIVERY_RECEIVER_WAIT"),
            ("[delivery].failure_backoff_sec must", "DELIVERY_BACKOFF"),
            ("[delivery].failure_window_hours must", "DELIVERY_WINDOW"),
            ("[delivery].failure_max_attempts must", "DELIVERY_ATTEMPTS"),
        ):
            if diagnostic in message:
                return code
    return "ADAPTER_ERROR"


def _serialize_envelope(e: OrgEnvelope) -> dict[str, Any]:
    out: dict[str, Any] = {
        "envelopeId": e.envelope_id,
        "correlationId": e.correlation_id,
        "sender": e.sender,
        "target": e.target,
        "msgType": e.msg_type,
        "payload": e.payload,
    }
    if e.root_envelope_id is not None:
        out["rootEnvelopeId"] = e.root_envelope_id
    return out


def _serialize_state(st: ActorInstanceState) -> dict[str, Any]:
    return {
        "fields": {k: ({"__set__": sorted(v)} if isinstance(v, set) else v) for k, v in st.fields.items()},
        "processedIds": sorted(st.processed_envelope_ids),
        **({"effectLedger": sorted(st.effect_ledger)} if st.effect_ledger else {}),
        "stashed": [_serialize_envelope(e) for e in st.stashed_envelopes],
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
            root_envelope_id=e.get("rootEnvelopeId"),
        )
        for e in (raw.get("stashed") or [])
    ]
    return ActorInstanceState(
        fields=fields,
        processed_envelope_ids=set(raw.get("processedIds") or []),
        effect_ledger=decode_effect_ledger(raw.get("effectLedger", [])),
        stashed_envelopes=stashed,
    )


def _format_outbox_item(ob: dict[str, Any]) -> dict[str, Any]:
    k = ob["kind"]
    if k == "irreversible_tool":
        return {"kind": k, "tool": ob["tool"], "op": ob["op"], "idempotencyKey": ob["idempotency_key"]}
    if k == "emit":
        return {"kind": k, "target": ob["target"], "msgType": ob["msg_type"]}
    if k == "assign_role_task":
        return {"kind": k, "role": ob["role"], "task": ob["task"], "boundHash": ob.get("bound_hash", "")}
    if k == "append_memory":
        return {"kind": k, "memory": ob["memory"], "entry": ob["entry"]}
    if k == "curate_memory":
        return {"kind": k, "memory": ob["memory"], "entry": ob["entry"]}
    if k == "escalate":
        return {"kind": k, "role": ob["role"], "reason": ob["reason"]}
    if k == "schedule_timer":
        return {"kind": k, "timerName": ob["timer_name"], "afterDuration": ob["after_duration"], "everyDuration": ob.get("every_duration")}
    if k == "cancel_timer":
        return {"kind": k, "timerName": ob["timer_name"]}
    if k == "schedule_reminder":
        return {"kind": k, "reminderName": ob["reminder_name"], "afterDuration": ob["after_duration"], "everyDuration": ob.get("every_duration")}
    if k == "cancel_reminder":
        return {"kind": k, "reminderName": ob["reminder_name"]}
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
            "protocolVersion": "2.0",
            "capabilities": ["bundle", "kernel", "hot_swap", "crash_recovery", "memory", "bindings", "crypto", "shadow", "topology", "budget", "migration", "actor_features", "ingress_inbox", "internal_delivery", "sandboxes", "runtime_events"],
        }

    if op == "verify_bundle":
        bundle = p["bundle"]
        policy = p.get("proofPolicy", "dev_bfs")
        verify_bundle_integrity(bundle, policy, trusted_keys=list(p.get("trustedKeys") or []))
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
            root_envelope_id=eo.get("rootEnvelopeId"),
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
                "unstashed": [_serialize_envelope(u) for u in (step.get("unstashed") or [])],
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
            role_task_handler=lambda req: {"timed_out": False, "response": {"approved": True}, "principal": "tck", "reason": "ok"},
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
            eng.hot_swap_bundle(next_bundle)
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
            role_task_handler=lambda req: {"timed_out": False, "response": {"approved": True}, "principal": "tck", "reason": "ok"},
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
        bindings = load_bindings(bpath)
        broker = ScopedMemoryBroker(bundle, bindings.memories, base_dir=bpath.parent)
        broker.seed_canonical("SharedPlaybook", "canon-1")
        broker.propose("GateActor", [{"groupName": "OpsFull", "attenuatedPerms": None}], "SharedPlaybook", "prop-a")
        broker.propose("GateActor", [{"groupName": "OpsFull", "attenuatedPerms": None}], "SharedPlaybook", "prop-b")

        propose_quarantined = len(broker.peek_canonical("SharedPlaybook")) == 1 and len(broker.peek_staged("SharedPlaybook")) == 2
        reloaded = ScopedMemoryBroker(bundle, bindings.memories, base_dir=bpath.parent)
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
        except MemoryAccessDeniedError:
            unauth_denied = True

        priv_isolated = False
        broker.write_private("WorkerAgent", "WorkerAgent", "scratch", "k", "secret")
        try:
            broker.read_private("OtherAgent", "WorkerAgent", "scratch")
        except MemoryAccessDeniedError:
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
        bindings = load_bindings(bpath)
        validate_against_bundle(bindings, bundle)
        return {"valid": True}

    if op == "verify_crypto":
        mode = p["mode"]
        if mode == "ingress":
            error = SignedRoleTaskVerifier.ingress_signature_error(
                secret=p["secret"],
                method=p["method"],
                path=p["path"],
                sender=p["sender"],
                correlation_id=p.get("correlationId"),
                idempotency_key=p["idempotencyKey"],
                timestamp=p["timestamp"],
                raw_body=p["rawBody"].encode("utf-8"),
                header_value=p["signature"],
            )
            if error:
                raise _Refusal(error, error)
            return {"valid": True}
        if mode == "role_task":
            role = p["roleName"]
            verifier = SignedRoleTaskVerifier(
                p["orgName"],
                p["secret"],
                role_principals={role: list(p["allowedPrincipals"])},
            )
            ok, reason = verifier.verify({
                "correlationId": p["correlationId"],
                "actorName": p["actorName"],
                "actorKey": p["actorKey"],
                "roleName": role,
                "taskName": p["taskName"],
                "boundHash": p.get("boundHash", ""),
                "taskId": p["taskId"],
                "principalId": p["principalId"],
                "responseSha256": p["responseSha256"],
                "expiresAtUnix": p["expiresAtUnix"],
                "signatureHex": p["signatureHex"],
            })
            if not ok:
                if "is not authorized for role" in reason:
                    raise _Refusal("PRINCIPAL_DENIED", reason)
                if reason == "Cryptographic role task response signature verification failed.":
                    raise _Refusal("INVALID_SIGNATURE", reason)
                raise _Refusal("ADAPTER_ERROR", reason)
            return {"valid": True}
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
            role_task_handler=lambda req: {"timed_out": False, "response": {"approved": True}, "principal": "tck", "reason": "ok"},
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
        bindings = load_bindings(Path(p["bindingsPath"]))
        tracker = CorrelationBudgetTracker((bundle.get("ir") or {}).get("budgetDecls"), bindings)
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
            role_task_handler=lambda req: {"timed_out": False, "response": {"approved": True}, "principal": "tck", "reason": "ok"},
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

    if op == "memory_upgrade_test":
        if engine_factory is None:
            raise RuntimeError("memory_upgrade_test requires an engine_factory")
        calls = []
        worker_groups = [{"groupName": "OpsReadOnly", "attenuatedPerms": None}]
        with engine_factory(
            p["bundle"],
            Path(p["bindingsPath"]),
            tools={"LedgerApi": lambda op_, ctx, args: calls.append(op_) or "ok", "LookupApi": lambda op_, ctx, args: "ok"},
            externs={"clamp_bonus": lambda args: max(0, int(args["amount"]))},
        ) as eng:
            def ready(key: str) -> None:
                eng.submit_external(key, "Client", "GateActor", "ContextReady", {"req_id": key}, envelope_id=f"{key}-ready")

            def work(key: str) -> None:
                eng.submit_external(key, "Client", "GateActor", "WorkItem",
                                    {"req_id": key, "amount": 100, "score": 0.2, "flags": ""}, envelope_id=f"{key}-work")

            memory = eng.memory
            memory.seed_canonical("SharedPlaybook", "canon-1")
            ready("R1")
            work("R1")
            ready("R2")
            appends_before, calls_before = len(memory.peek_canonical("AuditTrail")), len(calls)

            eng.upgrade_bundle(p["nextBundle"], policy=p["policy"])

            # R2 started before the upgrade, so a drain keeps it on the old law. R3 is new.
            ready("R3")
            for key in ("R2", "R3"):
                try:
                    work(key)
                except MemoryAccessDeniedError:
                    pass

            read_denied = False
            try:
                memory.read_canonical("WorkerAgent", worker_groups, "SharedPlaybook")
            except MemoryAccessDeniedError:
                read_denied = True
            memory.write_canonical("WorkerAgent", worker_groups, "FieldNotes", "k", "v")
            return {
                "appendsBefore": appends_before,
                "appendsAfter": len(memory.peek_canonical("AuditTrail")),
                "deadBatches": sum(bool(b.get("dead")) for e in eng.actor_store.load_all() for b in e.pending_batches),
                "toolCallsAfterDenial": len(calls) - calls_before,
                "revokedReadDenied": read_denied,
                "retainedEntry": memory.peek_canonical("SharedPlaybook") == ["canon-1"],
                "addedStoreWritable": len(memory.read_canonical("WorkerAgent", worker_groups, "FieldNotes")) == 1,
            }

    if op == "actor_features_test":
        if engine_factory is None:
            raise RuntimeError("actor_features_test requires an engine_factory")
        from .actor_store import create_actor_state_store
        from .kernel import OrgContractViolationError
        from .value_types import OrgValueTypeError

        bundle = p["bundle"]
        bpath = Path(p["bindingsPath"])
        bindings = load_bindings(bpath)
        inner_store = create_actor_state_store(bindings.actors, base_dir=bpath.parent)
        written_actors: set[str] = set()

        class _SpyStore:
            is_distributed = getattr(inner_store, "is_distributed", False)
            capabilities = getattr(inner_store, "capabilities", {})
            def acquire_distributed_lock(self, actor_name: str, key: str):
                return inner_store.acquire_distributed_lock(actor_name, key)
            def load_all(self, *args, **kwargs):
                return inner_store.load_all(*args, **kwargs)
            def load_one(self, *args, **kwargs):
                return inner_store.load_one(*args, **kwargs)
            def commit(self, actor_name: str, *args, **kwargs):
                written_actors.add(actor_name)
                return inner_store.commit(actor_name, *args, **kwargs)
            def save_state(self, actor_name: str, *args, **kwargs):
                written_actors.add(actor_name)
                return inner_store.save_state(actor_name, *args, **kwargs)
            def acknowledge(self, actor_name: str, *args, **kwargs):
                written_actors.add(actor_name)
                return inner_store.acknowledge(actor_name, *args, **kwargs)
            def try_claim_batch(self, *args, **kwargs):
                return inner_store.try_claim_batch(*args, **kwargs)
            def release_batch_claim(self, *args, **kwargs):
                return inner_store.release_batch_claim(*args, **kwargs)
            def load_stale_pending_outboxes(self, *args, **kwargs):
                return inner_store.load_stale_pending_outboxes(*args, **kwargs)

        slow_started = threading.Event()
        release_slow = threading.Event()
        completion_order: list[str] = []
        order_lock = threading.Lock()

        def slow_api(op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
            tag = str(args.get("tag", ""))
            if tag == "slow":
                slow_started.set()
                release_slow.wait(timeout=5.0)
            with order_lock:
                completion_order.append(tag)
            return f"ok:{tag}"

        audit_calls: list[tuple[str, dict[str, Any]]] = []

        def echo_audit(op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
            audit_calls.append((ctx["idempotency_key"], args))
            return "ok"

        tools = {"SlowApi": slow_api, "EchoAudit": echo_audit}
        stateless_val = -1
        reentrant_completed = -1
        reentrant_dedup = False
        paused_at = time.time()

        def clock() -> float:
            return paused_at if paused_at is not None else time.time()

        with engine_factory(
            bundle,
            bpath,
            tools=tools,
            actor_store=_SpyStore(),
            clock=clock,
        ) as eng:
            # 1. Stateless actor: output without persisting state
            eng.submit_external("E1", "Client", "StatelessEcho", "EchoReq", p["echoPayload"], envelope_id="env-echo-1")
            outs = eng.get_external_outputs("E1")
            if outs:
                first_out = outs[0]
                out_payload = first_out.get("payload", {}) if isinstance(first_out, dict) else getattr(first_out, "payload", {})
                stateless_val = int(out_payload.get("final_val", -1))

            # 2. Reentrant actor interleaving + RebaseState + processed_envelope_ids preservation
            slow_exc: list[BaseException] = []
            def _run_slow() -> None:
                try:
                    eng.submit_external("W1-slow", "Client", "ConcurrentAcc", "CheckWork", {"work_id": "W1", "tag": "slow"}, envelope_id="env-w-slow")
                except BaseException as exc:
                    slow_exc.append(exc)

            t_slow = threading.Thread(target=_run_slow, daemon=True)
            t_slow.start()
            slow_started.wait(timeout=5.0)
            eng.submit_external("W1-fast", "Client", "ConcurrentAcc", "CheckWork", {"work_id": "W1", "tag": "fast"}, envelope_id="env-w-fast")
            release_slow.set()
            t_slow.join(timeout=5.0)
            if slow_exc:
                raise slow_exc[0]

            w1 = eng.get_actor_state("ConcurrentAcc", "W1") or {}
            reentrant_completed = int(w1.get("completed", -1))
            eng.submit_external("W1-fast", "Client", "ConcurrentAcc", "CheckWork", {"work_id": "W1", "tag": "fast"}, envelope_id="env-w-fast")
            w1_after = eng.get_actor_state("ConcurrentAcc", "W1") or {}
            reentrant_dedup = int(w1_after.get("completed", -1)) == 2

            for payload in p["fanIn"]:
                eng.submit_external(f"forward-{payload['src']}", "Client", "Producer", "Forward", payload, envelope_id="first")
            fan_in_state = eng.get_actor_state("Sink", "S")

            def increment(eid: str, amount: int) -> None:
                eng.submit_external(eid, "Client", "Sink", "Increment", {"sink": "S", "amount": amount}, envelope_id=eid)

            rejected_ints = 0
            for amount in p["invalidInts"]:
                try:
                    increment(f"invalid-{amount}", amount)
                except OrgValueTypeError as exc:
                    if (exc.msg_type, exc.field) != ("Increment", "amount"):
                        raise
                    rejected_ints += 1
            after_invalid = eng.get_actor_state("Sink", "S")
            overflow_raised = False
            try:
                increment("overflow", p["overflow"])
            except OrgContractViolationError:
                overflow_raised = True
            overflow_codes = [
                e["detail"].partition(":")[0] for e in eng.flight_log
                if e["correlationId"] == "overflow" and e["principal"] == "Sink[S]"
                and e["eventKind"] == "CONTRACT_VIOLATION"
            ]
            after_overflow = eng.get_actor_state("Sink", "S")

            # Schedule the live control last so both cancelled deadlines pass before disposal.
            eng.submit_external("TK2", "Client", "WatchActor", "OpenTicket", {"ticket_id": "TK2"}, envelope_id="env-tk2-open")
            eng.submit_external("TK2", "Client", "WatchActor", "CloseTicket", {"ticket_id": "TK2"}, envelope_id="env-tk2-close")
            eng.submit_external("TK1", "Client", "WatchActor", "OpenTicket", {"ticket_id": "TK1"}, envelope_id="env-tk1-open")
            paused_at = None

            deadline = time.monotonic() + 5.0
            while time.monotonic() < deadline:
                st = eng.get_actor_state("WatchActor", "TK1") or {}
                if st.get("timer_hits", 0) >= 1 and st.get("reminder_hits", 0) >= 1:
                    break
                time.sleep(0.025)
            live = eng.get_actor_state("WatchActor", "TK1")
            cancelled = eng.get_actor_state("WatchActor", "TK2")

            # Schedule durable reminder on TK3, then close engine before it fires
            paused_at = time.time()
            eng.submit_external("TK3", "Client", "WatchActor", "OpenTicket", {"ticket_id": "TK3"}, envelope_id="env-tk3-open")

        # 4. Restart engine against same json_dir -> TK3 reminder survives & fires, then re-schedules cleanly!
        restarted_rem_hits = 0
        rescheduled_rem_hits = 0
        with engine_factory(bundle, bpath, tools=tools) as restarted:
            deadline2 = time.monotonic() + 5.0
            while time.monotonic() < deadline2:
                st3 = restarted.get_actor_state("WatchActor", "TK3") or {}
                if int(st3.get("reminder_hits", 0)) >= 1:
                    break
                time.sleep(0.025)
            restarted_rem_hits = int((restarted.get_actor_state("WatchActor", "TK3") or {}).get("reminder_hits", 0))
            restarted_timer_hits = restarted.get_actor_state("WatchActor", "TK3")["timer_hits"]

            restarted.submit_external("TK3-reopen", "Client", "WatchActor", "OpenTicket", {"ticket_id": "TK3"}, envelope_id="env-tk3-reopen")
            deadline3 = time.monotonic() + 5.0
            while time.monotonic() < deadline3:
                st3 = restarted.get_actor_state("WatchActor", "TK3") or {}
                if st3.get("reminder_hits", 0) >= 2 and st3.get("timer_hits", 0) >= 1:
                    break
                time.sleep(0.025)
            rescheduled_rem_hits = int((restarted.get_actor_state("WatchActor", "TK3") or {}).get("reminder_hits", 0))
            rescheduled_timer_hits = restarted.get_actor_state("WatchActor", "TK3")["timer_hits"]

        return {
            "statelessPersisted": "StatelessEcho" in written_actors,
            "statelessOutputVal": stateless_val,
            "statelessIdempotencyKey": audit_calls[0][0] if len(audit_calls) == 1 else None,
            "statelessAudit": audit_calls[0][1] if len(audit_calls) == 1 else None,
            "reentrantCompletionOrder": list(completion_order),
            "reentrantCompleted": reentrant_completed,
            "reentrantDedupPreserved": reentrant_dedup,
            "fanInState": fan_in_state,
            "rejectedInts": rejected_ints,
            "afterInvalid": after_invalid,
            "overflowRaised": overflow_raised,
            "overflowCode": overflow_codes[0] if len(overflow_codes) == 1 else None,
            "afterOverflow": after_overflow,
            "timerHits": live["timer_hits"],
            "reminderHits": live["reminder_hits"],
            "cancelledTimerHits": cancelled["timer_hits"],
            "restartedTimerHits": restarted_timer_hits,
            "rescheduledTimerHits": rescheduled_timer_hits,
            "restartedReminderHits": restarted_rem_hits,
            "cancelledReminderHits": cancelled["reminder_hits"],
            "rescheduledReminderHits": rescheduled_rem_hits,
        }

    inbox_result = _handle_inbox_op(op, p, engine_factory)
    if inbox_result is not None:
        return inbox_result

    if op == "runtime_events_test":
        return _handle_runtime_events_test(p, engine_factory)

    if op == "workspace_lock_test":
        return _handle_workspace_lock_test(p, engine_factory)

    if op == "workspace_binding_test":
        return _handle_workspace_binding_test(p, engine_factory)

    if op == "internal_delivery_test":
        return _handle_internal_delivery_test(p, engine_factory)

    sandbox_result = _handle_sandbox_op(op, p)
    if sandbox_result is not None:
        return sandbox_result

    raise _Refusal("UNSUPPORTED_OP", f"Unsupported TCK op '{op}'")


def _handle_runtime_events_test(p: dict[str, Any], engine_factory: Callable[..., Any] | None) -> dict[str, Any]:
    if engine_factory is None:
        raise RuntimeError("runtime_events_test requires an engine_factory")
    bundle = p["bundle"]
    with engine_factory(
        bundle,
        Path(p["bindingsPath"]),
        tools={t["name"]: lambda op_name, ctx, args: "ok" for t in bundle["ir"]["tools"]},
        externs={"clamp_bonus": lambda args: max(0, int(args["amount"]))},
    ) as eng:
        if p.get("outboxMaxAttempts") is not None:
            eng.outbox_retry = OutboxRetryPolicy(0.0, 0.0, max_attempts=int(p["outboxMaxAttempts"]))

        def submit(envelopes: list[dict[str, Any]]) -> int:
            thrown = 0
            for e in envelopes:
                try:
                    eng.submit_external(e["correlationId"], e["sender"], e["target"], e["msgType"], e["payload"], envelope_id=e["envelopeId"])
                except Exception:
                    thrown += 1
            return thrown

        thrown = submit(p["envelopes"])
        if p.get("hotSwap"):
            eng.hot_swap_bundle(p.get("hotSwapBundle") or bundle)
        thrown += submit(p.get("envelopesAfterHotSwap") or [])
        batches = [b for entry in eng.actor_store.load_all() for b in entry.pending_batches]
        dead = sum(1 for b in batches if b.get("dead"))
        return {
            "events": list(eng.flight_log),
            "escalations": list(eng.escalations),
            "pendingBatches": len(batches) - dead,
            "deadBatches": dead,
            "thrown": thrown,
        }


def _handle_workspace_lock_test(p: dict[str, Any], engine_factory: Callable[..., Any] | None) -> dict[str, Any]:
    """Runs one envelope while "another replica" holds a workspace, and reports whether it waited and what it locked."""
    from concurrent.futures import ThreadPoolExecutor, wait
    from contextlib import contextmanager

    from .backends import register_thread_store
    from .thread_store import InMemoryThreadStore

    if engine_factory is None:
        raise RuntimeError("workspace_lock_test requires an engine_factory")
    acquired: list[str] = []
    locks: dict[tuple[str, str], threading.Lock] = {}

    class LockingThreadStore(InMemoryThreadStore):
        """Its locks are not reentrant, as when each replica opens its own database session."""

        @contextmanager
        def acquire_distributed_lock(self, agent_name: str, thread_key: str):
            with locks.setdefault((agent_name, thread_key), threading.Lock()):
                acquired.append(f"{agent_name}/{thread_key}")
                yield

    # The in-memory store has only the locks that every store without its own gets.
    threads = InMemoryThreadStore() if p.get("store") == "in_memory" else LockingThreadStore()
    register_thread_store("tck_locking", lambda *_: threads)
    source = Path(p["bindingsPath"])
    bindings = source.with_name(f"{source.stem}-py.toml")
    bindings.write_text(source.read_text(encoding="utf-8") + '\n[threads]\nbackend = "tck_locking"\n', encoding="utf-8")
    e = p["envelope"]
    with engine_factory(p["bundle"], bindings) as eng, ThreadPoolExecutor(1) as pool:
        with threads.acquire_distributed_lock(p["lock"]["owner"], p["lock"]["key"]):
            acquired.clear()
            submitted = pool.submit(eng.submit_external, e["correlationId"], e["sender"], e["target"], e["msgType"],
                                    e["payload"], envelope_id=e["envelopeId"])
            finished = bool(wait([submitted], timeout=1.0).done)
        submitted.result(timeout=30.0)
    return {"finishedWhileHeld": finished, "locks": acquired}


class _ToolError(Exception):
    def __init__(self, status: int) -> None:
        super().__init__(f"returned {status}")
        self.status_code = status


def _failed_deliveries(p: dict[str, Any], engine_factory: Callable[..., Any], bindings: Path) -> dict[str, Any]:
    """Call n of the tool gets the nth HTTP status, and the last one from then on. 200 succeeds, 0 is a refused connection and
    -1 an unknown error."""
    from .actor_store import InMemoryActorStateStore

    bindings.write_text("", encoding="utf-8")
    store, answers, keys = InMemoryActorStateStore(), list(p["answers"]), []
    now = [time.time()]
    warnings = 0

    def charge(op_name: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        keys.append(ctx["idempotency_key"])
        status = answers[min(len(keys), len(answers)) - 1]
        if status == 200:
            return "ok"
        raise ConnectionRefusedError("refused") if status == 0 else ValueError("unknown") if status == -1 else _ToolError(status)

    def start() -> Any:
        return engine_factory(p["bundle"], bindings, actor_store=store, tools={"Ledger": charge}, clock=lambda: now[0])

    def pending() -> dict[str, Any] | None:
        return next((b for entry in store.load_all() for b in entry.pending_batches), None)

    def report(change: str | None = None) -> dict[str, Any]:
        batch = pending() or {}
        following = batch.get("next_attempt_at_utc")
        return {
            "calls": len(keys), "pending": bool(batch), "dead": bool(batch.get("dead")), "attempts": batch.get("attempts", 0),
            "deliveredThrough": batch.get("delivered_through", 0),
            "nextInSec": parse_utc(following).timestamp() - now[0] if following else None, "change": change,
        }

    def attempt(deliver: Callable[[], Any]) -> None:
        try:
            deliver()
        except Exception:
            pass  # The attempt was recorded on the batch.

    def count_warnings() -> int:
        return sum(e["eventKind"] == "OUTBOX_BATCH_RETRYING" for e in engine.flight_log)

    engine = start()
    try:
        attempt(lambda: engine.submit_external("c-fail", "Client", "Payer", "Start", {"id": "A", "n": 1}, envelope_id="env-fail-1"))
        steps = [report()]
        for step in p["steps"]:
            change = None
            now[0] += float(step.get("advanceSec") or 0)
            if step.get("restart"):
                warnings += count_warnings()
                engine.close()
                engine = start()
            if step.get("operator"):
                batch_id = pending()["batch_id"]  # type: ignore[index]
                change = {
                    "retry": lambda: engine.retry_outbox_batch_now(batch_id),
                    "stop": lambda: engine.stop_retrying_outbox_batch(batch_id),
                    "requeue": lambda: engine.requeue_dead_outbox_batch(batch_id),
                    "requeue_confirmed": lambda: engine.requeue_dead_outbox_batch(batch_id, confirmed=True),
                }[step["operator"]]().change.value
            for index in range(int(step.get("recoveries", 1))):
                if index:
                    now[0] += float(step["everySec"])
                attempt(engine.recover_pending_outboxes)
            steps.append(report(change))
        return {"steps": steps, "distinctKeys": len(set(keys)), "warnings": warnings + count_warnings()}
    finally:
        engine.close()


def _handle_workspace_binding_test(p: dict[str, Any], engine_factory: Callable[..., Any] | None) -> dict[str, Any]:
    """Starts an engine with these bindings, and upgrades it when there is a next bundle. Reports which step refused them."""

    if engine_factory is None:
        raise RuntimeError("workspace_binding_test requires an engine_factory")
    try:
        engine = engine_factory(p["bundle"], Path(p["bindingsPath"]))
    except OrgBindingsValidationError as exc:
        return {"refusedAt": "start", "message": str(exc), "lawSha256": None}
    with engine as eng:
        refused_at, message = None, None
        try:
            if p.get("nextBundle"):
                eng.hot_swap_bundle(p["nextBundle"])
        except OrgBindingsValidationError as exc:
            refused_at, message = "upgrade", str(exc)
        return {"refusedAt": refused_at, "message": message, "lawSha256": eng.bundle["lawSha256"]}


def _handle_internal_delivery_test(p: dict[str, Any], engine_factory: Callable[..., Any] | None) -> dict[str, Any]:
    import concurrent.futures
    import tempfile

    scenario = str(p["scenario"])
    bundle = p["bundle"]

    if scenario == "fenced_cursor":
        from .actor_store import InMemoryActorStateStore, PersistedActorEntry, materialize_batch, serialize_actor_entry
        from .kernel import ActorInstanceState, OrgEnvelope
        store = InMemoryActorStateStore()
        state = ActorInstanceState(fields={"sent": 0})
        env = OrgEnvelope("env-1", "corr-1", "Client", "Sender", "Start", {"id": "A", "n": 1})
        batch = materialize_batch(
            bundle["orgName"], "Sender", "A", env, state,
            [
                {"kind": "append_memory", "memory": "AuditLog", "entry": "sent-A"},
                {"kind": "emit", "target": "Receiver", "msg_type": "Hop", "payload": {"id": "A", "n": 1}},
            ],
            [], bundle["lawSha256"], ["Ops"], "id",
        )
        assert batch is not None
        serialized = json.dumps(serialize_actor_entry(PersistedActorEntry("Sender", "A", state, [batch])))
        omitted_when_zero = "delivered_through" not in serialized

        store.commit("Sender", "A", state, batch)
        assert store.try_claim_batch("Sender", "A", batch["batch_id"], "owner-1", 30.0)
        fenced_ok = store.try_checkpoint_batch("Sender", "A", batch["batch_id"], "owner-1", 1)
        stale_rejected = not store.try_checkpoint_batch("Sender", "A", batch["batch_id"], "owner-stale", 2)
        reloaded = store.load_one("Sender", "A")
        persisted_cursor = -1
        if reloaded is not None:
            for b in reloaded.pending_batches:
                if b["batch_id"] == batch["batch_id"]:
                    persisted_cursor = int(b.get("delivered_through", 0) or 0)
        return {
            "omittedWhenZero": omitted_when_zero,
            "fencedWriteAccepted": fenced_ok,
            "staleWriteRejected": stale_rejected,
            "persistedCursor": persisted_cursor,
        }

    if engine_factory is None:
        raise RuntimeError(f"internal_delivery_test scenario '{scenario}' requires an engine_factory")

    with tempfile.TemporaryDirectory(prefix="aorg-tck-deliv-") as td:
        bpath = Path(td) / "delivery.toml"
        if scenario == "checkpoint_defer_memory_once":
            bpath.write_text(
                "[delivery]\nreceiver_wait_ms = 20\nretry_backoff_ms = [20, 100]\n"
                "[delivery.targets.Receiver]\nmax_concurrency = 1\n",
                encoding="utf-8",
            )
            with engine_factory(bundle, bpath) as eng:
                permit = eng.internal_delivery.acquire_target_permit_or_defer("Receiver", False, False)
                try:
                    eng.submit_external("c-defer", "Client", "Sender", "Start", {"id": "A", "n": 1}, envelope_id="env-defer-1")
                finally:
                    if permit is not None:
                        permit.release()
                eng.internal_delivery.wait_for_deferred_deliveries(timeout_sec=5.0)
                remaining = sum(len(e.pending_batches) for e in eng.actor_store.load_all())
                return {
                    "deferredCount": eng.internal_delivery.deferred_count,
                    "memoryAppends": len(eng.memory.peek_canonical("AuditLog")),
                    "receiverHits": int((eng.get_actor_state("Receiver", "A") or {}).get("hits", 0)),
                    "remainingPendingBatches": remaining,
                }

        if scenario == "max_hops_cycle":
            bpath.write_text("[delivery]\nmax_hops = 3\n", encoding="utf-8")
            with engine_factory(bundle, bpath) as eng:
                eng.submit_external("c-hops", "Client", "Ping", "Start", {"id": "A", "n": 1}, envelope_id="env-hops-1")
                eng.internal_delivery.wait_for_deferred_deliveries(timeout_sec=5.0)
                remaining = sum(len(e.pending_batches) for e in eng.actor_store.load_all())
                return {
                    "maxHopsExceeded": eng.internal_delivery.max_hops_exceeded_count,
                    "pingHits": int((eng.get_actor_state("Ping", "A") or {}).get("hits", 0)),
                    "pongHits": int((eng.get_actor_state("Pong", "A") or {}).get("hits", 0)),
                    "remainingPendingBatches": remaining,
                }

        if scenario == "contended_cycle_no_deadlock":
            bpath.write_text(
                "[delivery]\nreceiver_wait_ms = 20\nmax_waiters_per_key = 2\nmax_hops = 4\nretry_backoff_ms = [10, 80]\n"
                "[delivery.targets.Ping]\nmax_concurrency = 1\n"
                "[delivery.targets.Pong]\nmax_concurrency = 1\n",
                encoding="utf-8",
            )
            with engine_factory(bundle, bpath) as eng:
                with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
                    futs = [
                        pool.submit(eng.submit_external, f"c-cyc-{i}", "Client", "Ping", "Start", {"id": "A", "n": i}, f"env-cyc-{i}")
                        for i in range(6)
                    ]
                    for f in futs:
                        f.result(timeout=10.0)
                eng.internal_delivery.wait_for_deferred_deliveries(timeout_sec=10.0)
                remaining = sum(len(e.pending_batches) for e in eng.actor_store.load_all())
                return {
                    "completed": True,
                    "remainingPendingBatches": remaining,
                }

        if scenario == "stateless_busy_receiver":
            bpath.write_text(
                "[delivery]\nreceiver_wait_ms = 20\nretry_backoff_ms = [20, 100]\n"
                "[delivery.targets.Receiver]\nmax_concurrency = 1\n",
                encoding="utf-8",
            )
            with engine_factory(bundle, bpath) as eng, concurrent.futures.ThreadPoolExecutor(1) as pool:
                permit = eng.internal_delivery.acquire_target_permit_or_defer("Receiver", False, False)
                try:
                    submitted = pool.submit(eng.submit_external, "c-relay", "Client", "Front", "Relay", {"id": "A"}, "env-relay-1")
                    time.sleep(0.3)
                finally:
                    permit.release()
                submitted.result(timeout=10.0)
                eng.internal_delivery.wait_for_deferred_deliveries(timeout_sec=5.0)
                return {
                    "deferredCount": eng.internal_delivery.deferred_count,
                    "memoryAppends": len(eng.memory.peek_canonical("AuditLog")),
                    "receiverHits": int((eng.get_actor_state("Receiver", "A") or {}).get("hits", 0)),
                    "remainingPendingBatches": sum(len(e.pending_batches) for e in eng.actor_store.load_all()),
                }

        if scenario == "busy_stateless_actor":
            bpath.write_text(
                "[delivery]\nreceiver_wait_ms = 20\nretry_backoff_ms = [20, 100]\n"
                "[delivery.targets.Relayer]\nmax_concurrency = 1\n",
                encoding="utf-8",
            )
            with engine_factory(bundle, bpath) as eng:
                permit = eng.internal_delivery.acquire_target_permit_or_defer("Relayer", False, False)
                try:
                    eng.submit_external("c-busy", "Client", "Front", "Relay", {"id": "A"}, "env-busy-1")
                    appends_while_busy = len(eng.memory.peek_canonical("AuditLog"))
                finally:
                    permit.release()
                eng.internal_delivery.wait_for_deferred_deliveries(timeout_sec=5.0)
                return {
                    "deferredCount": eng.internal_delivery.deferred_count,
                    "memoryAppendsWhileBusy": appends_while_busy,
                    "memoryAppends": len(eng.memory.peek_canonical("AuditLog")),
                    "receiverHits": int((eng.get_actor_state("Receiver", "A") or {}).get("hits", 0)),
                    "remainingPendingBatches": sum(len(e.pending_batches) for e in eng.actor_store.load_all()),
                }

        if scenario == "failed_deliveries":
            return _failed_deliveries(p, engine_factory, bpath)

        if scenario == "hops_after_role_answer":
            bpath.write_text("[delivery]\nmax_hops = 2\n", encoding="utf-8")
            with engine_factory(
                bundle, bpath, role_task_handler=lambda _: {"response": {"approved": True}, "principal": "tck"},
            ) as eng:
                eng.submit_external("c-answer", "Client", "Front", "Review", {"id": "A"}, "env-answer-1")
                return {
                    "maxHopsExceeded": eng.internal_delivery.max_hops_exceeded_count,
                    "rounds": int((eng.get_actor_state("Front", "A") or {}).get("rounds", 0)),
                    "remainingPendingBatches": sum(len(e.pending_batches) for e in eng.actor_store.load_all()),
                }

    raise ValueError(f"Unknown internal_delivery_test scenario {scenario!r}")


# Durable-inbox TCK sessions (Suite 12), keyed by the harness session id; each owns an engine and an in-memory inbox.
_INBOX_SESSIONS: dict[str, tuple[Any, Any]] = {}

_REJECTION_DECISIONS = {"idempotency_conflict": "conflict", "lane_full": "lane_full", "scope_full": "scope_full"}


def _inbox_session(p: dict[str, Any], engine_factory: Callable[..., Any] | None) -> Any:
    session = _INBOX_SESSIONS.get(p["session"])
    if session is None:
        if engine_factory is None:
            raise RuntimeError("inbox_admit requires an engine_factory")
        from .inbox_stores import InMemoryInboxStore
        from .ingress_inbox import IngressInbox
        engine = engine_factory(p["bundle"], Path(p["bindingsPath"]))
        session = _INBOX_SESSIONS[p["session"]] = (engine, IngressInbox(engine, InMemoryInboxStore(), engine.bindings.ingress))
    return session[1]


def _handle_inbox_op(op: str, p: dict[str, Any], engine_factory: Callable[..., Any] | None) -> dict[str, Any] | None:
    from .ingress_inbox import (
        IngressRejectedError, IngressSubmission, derive_receipt_id, hash_receipt, ingress_lane, parse_entry, serialize_entry,
    )
    if op == "ingress_lane":
        return {"lane": ingress_lane(p["bundle"]["ir"], p["target"], p.get("payload") or {}, p["envelopeId"], p["correlationId"])}
    if op == "inbox_codec":
        return {"serialized": serialize_entry(parse_entry(p["entry"]))}
    if op == "inbox_receipt_id":
        receipt_id = derive_receipt_id(base64.b64decode(p["secretBase64"]), p["scope"], p["envelopeId"])
        return {"receiptId": receipt_id, "receiptIdSha256": hash_receipt(receipt_id)}
    if op == "inbox_admit":
        inbox = _inbox_session(p, engine_factory)
        e = p["envelope"]
        env = OrgEnvelope(e["envelopeId"], e["correlationId"], e["sender"], e["target"], e["msgType"], dict(e.get("payload") or {}))
        try:
            admitted = inbox.admit(IngressSubmission(env, p["bodySha256"], "tck"))
        except IngressRejectedError as exc:
            return {"decision": _REJECTION_DECISIONS.get(exc.code, exc.code), "statusCode": exc.status_code, "code": exc.code,
                    "retryAfter": exc.retry_after_sec}
        return {"decision": "duplicate" if admitted.duplicate else "admitted", "receiptId": admitted.receipt_id,
                "lanePosition": admitted.lane_position, "laneKey": admitted.entry.lane_key, "status": admitted.entry.status}
    if op == "inbox_drain_step":
        inbox = _INBOX_SESSIONS[p["session"]][1]
        inbox.start()
        timeout = float(p.get("timeoutMs", 10000)) / 1000.0
        entries = []
        for envelope_id in p["envelopeIds"]:
            e = inbox.wait_for_terminal(envelope_id, timeout)
            entries.append({"envelopeId": envelope_id, "status": e.status if e else None, "outcome": e.outcome if e else None,
                            "attempts": e.attempts if e else None})
        return {"entries": entries}
    if op == "inbox_status":
        inbox = _INBOX_SESSIONS[p["session"]][1]
        entry = inbox.find_by_receipt(p.get("receiptId") or "")
        return {"found": False} if entry is None else {"found": True, **inbox.receipt(entry, p["receiptId"])}
    return None


def _close_inbox_sessions() -> None:
    for engine, inbox in _INBOX_SESSIONS.values():
        inbox.close()
        close = getattr(engine, "close", None)
        if close is not None:
            close()
    _INBOX_SESSIONS.clear()
    for mgr, _ in _SANDBOX_MANAGERS.values():
        try:
            mgr.close()
        except Exception:
            pass
    _SANDBOX_MANAGERS.clear()


_SANDBOX_MANAGERS: dict[str, tuple[Any, OrgBindingsConfig]] = {}


def _get_sandbox_manager(bindings_path: str, host_node: str | None = None) -> tuple[Any, OrgBindingsConfig]:
    from .file_store import create_file_store
    from .sandbox_manager import AgentSandboxManager
    from .thread_store import InMemoryThreadStore, JsonDirThreadStore

    full = str(Path(bindings_path).resolve())
    if full in _SANDBOX_MANAGERS:
        return _SANDBOX_MANAGERS[full]
    bindings = load_bindings(full)
    base_dir = Path(full).parent
    if bindings.threads.backend == "json_dir" and bindings.threads.path:
        threads = JsonDirThreadStore(resolve_path(bindings.threads.path, base_dir))
    else:
        threads = InMemoryThreadStore()
    files = create_file_store(bindings.files, base_dir)
    mgr = AgentSandboxManager.try_create(bindings, base_dir=base_dir, threads=threads, file_store=files, host_node=host_node)
    if mgr is None:
        raise RuntimeError("Bindings file has no [sandboxes] section.")
    _SANDBOX_MANAGERS[full] = (mgr, bindings)
    return mgr, bindings


def _handle_sandbox_op(op: str, p: dict[str, Any]) -> dict[str, Any] | None:
    import os
    from http.client import HTTPConnection, HTTPSConnection
    from .sandbox import SandboxError

    if op == "sandbox_acquire":
        mgr, bindings = _get_sandbox_manager(p["bindingsPath"], p.get("hostNode"))
        ag, tk = p["agentName"], p["threadKey"]
        profile = bindings.resolve_sandbox_profile(ag)
        assert profile is not None
        _, lease, created, hydrated = mgr.acquire(ag, tk, profile.name, profile)
        return {"sandboxId": lease.sandbox_id, "created": created, "hydrated": hydrated, "migrationCount": lease.migration_count}

    if op == "sandbox_op":
        mgr, bindings = _get_sandbox_manager(p["bindingsPath"])
        ag, tk, action = p["agentName"], p["threadKey"], p["action"]
        profile = bindings.resolve_sandbox_profile(ag)
        assert profile is not None
        sbx, _, _, _ = mgr.acquire(ag, tk, profile.name, profile)
        try:
            if action == "write":
                sbx.write_file_text(p["path"], p["content"])
                return {"ok": True}
            if action == "read":
                return {"ok": True, "content": sbx.read_file_text(p["path"])}
            if action == "list":
                entries = sbx.list_files(p.get("path") or ".")
                return {"ok": True, "count": len(entries)}
            if action == "exec":
                res = sbx.exec(p["cmd"])
                return {"ok": True, "exitCode": res.exit_code, "stdout": res.stdout, "stderr": res.stderr}
            raise ValueError(f"Unknown sandbox action '{action}'.")
        except SandboxError as exc:
            return {"ok": False, "errorCode": exc.code, "message": str(exc)}

    if op == "sandbox_snapshot":
        mgr, _ = _get_sandbox_manager(p["bindingsPath"])
        lease = mgr.snapshot(p["agentName"], p["threadKey"])
        return {"snapshotId": (lease.snapshot_id if lease else "") or "", "archiveFileId": (lease.workspace_archive_file_id if lease else "") or ""}

    if op == "sandbox_proxy_check":
        mgr, bindings = _get_sandbox_manager(p["bindingsPath"])
        ag, tk = p["agentName"], p["threadKey"]
        target_url = p["targetUrl"]
        secret_env = p["secretEnvName"]
        secret_val = p["secretValue"]
        profile = bindings.resolve_sandbox_profile(ag)
        assert profile is not None
        prev = os.environ.get(secret_env)
        os.environ[secret_env] = secret_val
        try:
            sbx, _, _, _ = mgr.acquire(ag, tk, profile.name, profile)
            cmd = f"echo %{secret_env}%" if os.name == "nt" else f'printf "%s" "${{{secret_env}:-}}"'
            env_res = sbx.exec(cmd)
            leaked = secret_val in env_res.stdout
            proxy = mgr.egress_proxy
            assert proxy is not None
            tok = proxy.register_lease(ag, tk, profile)
            try:
                # TCK 14.6 must exercise the sandbox proxy even on hosts with
                # NO_PROXY=localhost,127.0.0.1. Connect to it explicitly, leaving
                # the proxy worker's upstream settings and TLS checks intact.
                connection = HTTPSConnection if proxy.proxy_tls_enabled else HTTPConnection
                client = connection("127.0.0.1", proxy.port, timeout=15)
                auth = base64.b64encode(f"aorg:{tok}".encode()).decode("ascii")
                try:
                    client.request("GET", target_url, headers={"Proxy-Authorization": f"Basic {auth}"})
                    with client.getresponse() as response:
                        return {"statusCode": response.status, "secretLeakedInEnv": leaked}
                finally:
                    client.close()
            finally:
                proxy.revoke_lease(tok)
        finally:
            if prev is None:
                os.environ.pop(secret_env, None)
            else:
                os.environ[secret_env] = prev

    if op == "sandbox_destroy":
        mgr, _ = _get_sandbox_manager(p["bindingsPath"])
        destroyed = mgr.destroy(p["agentName"], p["threadKey"], purge_workspace=bool(p.get("purge", False)))
        return {"destroyed": destroyed}

    return None


def run_stdio_tck_adapter(
    runtime_name: str = "autoorg-core/python",
    engine_factory: Callable[..., Any] | None = None,
) -> None:
    """Serve `aorg-tck/2.0` JSON-lines requests over stdin/stdout until EOF."""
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
            resp = {"id": req_id, "ok": False, "error": {"code": _error_code(op, exc), "message": str(exc)}}
        sys.stdout.write(json.dumps(resp) + "\n")
        sys.stdout.flush()
    _close_inbox_sessions()


if __name__ == "__main__":
    run_stdio_tck_adapter()
