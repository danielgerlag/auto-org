"""What an actor turn records."""
from __future__ import annotations

from collections.abc import Callable
from copy import deepcopy
from typing import Any

from autoorg_core.kernel import OrgEnvelope

EmitSignal = Callable[[str, str, dict[str, Any]], None]


class ActorTurnLog:
    def __init__(self, record_flight: Callable[..., None], emit_signal: EmitSignal):
        self._record_flight = record_flight
        self._emit_signal = emit_signal

    def decisions_evaluated(self, correlation_id: str, step: dict[str, Any]) -> None:
        for made in step["decisions_evaluated"]:
            self._record_flight(correlation_id, f"Decision:{made['decision']}", "DECISION_EVAL", f"=> {made['result']}")

    def finished(self, env: OrgEnvelope, principal: str, step: dict[str, Any], latency_ms: int) -> None:
        outcome = step["outcome"]
        corr_id = env.correlation_id
        if outcome == "committed":
            self._record_flight(corr_id, principal, "ACTOR_TURN", f"on {env.msg_type} from {env.sender}", latency_ms=latency_ms)
        elif outcome == "stashed":
            self._record_flight(corr_id, principal, "ACTOR_STASHED", f"stash_until deferred {env.msg_type} on {principal}",
                                latency_ms=latency_ms)
        elif outcome == "guard_blocked":
            self._record_flight(corr_id, principal, "ACTOR_GUARD_BLOCK", f"on {env.msg_type}", latency_ms=latency_ms)
        elif outcome == "duplicate":
            self._record_flight(corr_id, principal, "ACTOR_DEDUP", f"ignored duplicate envelope {env.envelope_id}")
        elif outcome == "contract_violation":
            self._record_flight(corr_id, principal, "CONTRACT_VIOLATION", violation_detail(step), latency_ms=latency_ms)

    def committed(self, env: OrgEnvelope, key: str, step: dict[str, Any]) -> None:
        """Tells live observers about the new state, once the actor is free again."""
        self._emit_signal("actor_state", env.correlation_id, {
            "actorName": env.target, "key": key,
            "state": {k: sorted(v) if isinstance(v, set) else deepcopy(v) for k, v in step["state"].fields.items()},
        })
        self._emit_signal("packet", env.correlation_id, {
            "from": env.sender, "to": env.target, "label": env.msg_type, "category": "message"})

    def shadow_diverged(self, correlation_id: str, actor_name: str, key: str, record: dict[str, Any]) -> None:
        self._record_flight(correlation_id, f"Shadow:{actor_name}[{key}]", "SHADOW_DIVERGED",
                            f"primary={record['PrimaryOutcome']} shadow={record['ShadowOutcome']}")


def violation_detail(step: dict[str, Any]) -> str:
    return f"{step.get('code')}: {step.get('detail') or step.get('invariant') or step.get('extern')}"
