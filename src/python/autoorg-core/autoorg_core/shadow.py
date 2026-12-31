"""
Zero-side-effect Canary & Shadow Evaluation Runner for `AutoOrgLangGraphEngine`.
Mirrors `.NET` `ShadowEvaluationRunner`: replays each actor turn's pre-turn state, envelope, and
already-recorded pre-commit `effect_results` through a candidate bundle or `[tunables]` profile
with ZERO extra LLM/judge calls and ZERO shadow side effects, emits `org.shadow` OTel spans,
and logs divergence diffs to JSONL.
"""
from __future__ import annotations

from collections.abc import Sequence
from datetime import datetime, timezone
import json
from pathlib import Path
import random
import threading
from typing import Any

from .bindings import ShadowBindingEntry, load_bindings, resolve_path, validate_tunables
from .bundle import ProofPolicy, verify_bundle_integrity
from .kernel import ActorInstanceState, OrgEnvelope, PythonOrgStepKernel
from .telemetry import OrgTelemetry


def _format_intent(ob: dict[str, Any]) -> str:
    k = ob.get("kind", "")
    if k == "irreversible_tool":
        return f"irreversible_tool:{ob['tool']}.{ob['op']}"
    if k == "emit":
        return f"emit:{ob['target']}:{ob['msg_type']}"
    if k == "assign_role_task":
        return f"assign_role_task:{ob['role']}:{ob['task']}:{ob.get('bound_hash', '')}"
    if k == "escalate":
        return f"escalate:{ob['role']}"
    if k == "append_memory":
        return f"append_memory:{ob['memory']}"
    if k == "curate_memory":
        return f"curate_memory:{ob['memory']}"
    return k


class ShadowEvaluationRunner:
    def __init__(
        self,
        primary_bundle: dict[str, Any],
        binding: ShadowBindingEntry,
        base_dir: Path,
        telemetry: OrgTelemetry,
        proof_policy: ProofPolicy | str = ProofPolicy.DEV_BFS,
        proof_trusted_keys: list[Any] | None = None,
        proof_min_verifier_version: str | None = None,
    ) -> None:
        self._telemetry = telemetry
        self._lock = threading.Lock()
        self.records: list[dict[str, Any]] = []

        if binding.bundle_path:
            self.candidate_bundle = json.loads(resolve_path(binding.bundle_path, base_dir).read_text(encoding="utf-8"))
            verify_bundle_integrity(
                self.candidate_bundle, proof_policy, proof_trusted_keys,
                min_verifier_version=proof_min_verifier_version,
            )
        else:
            self.candidate_bundle = primary_bundle

        shadow_tunables: dict[str, float] | None = None
        if binding.tunables_file:
            overrides = load_bindings(resolve_path(binding.tunables_file, base_dir))
            shadow_tunables = validate_tunables(overrides, self.candidate_bundle)

        self._kernel = PythonOrgStepKernel(self.candidate_bundle, shadow_tunables)
        self._sample_rate = binding.sample_rate
        self._log_path: Path | None = None
        if binding.divergence_log_path:
            self._log_path = resolve_path(binding.divergence_log_path, base_dir)
            self._log_path.parent.mkdir(parents=True, exist_ok=True)

    def evaluate_turn(
        self,
        primary_law_sha256: str,
        actor_name: str,
        key: str,
        pre_turn_state: ActorInstanceState,
        env: OrgEnvelope,
        recorded_effects: list[Any],
        primary_step: dict[str, Any],
        rebased_states: Sequence[ActorInstanceState] = (),
    ) -> dict[str, Any] | None:
        """`rebased_states` holds the state a reentrant turn continued from after each effect. Turns that interleaved may
        have changed it, and the candidate has to see the same."""
        if self._sample_rate <= 0.0:
            return None
        if self._sample_rate < 1.0 and random.random() > self._sample_rate:
            return None
        if actor_name not in self._kernel.actors:
            return None

        cand_law = str(self.candidate_bundle.get("lawSha256", ""))
        with self._telemetry.start_span("org.shadow", {
            "org.correlation_id": env.correlation_id,
            "org.actor": actor_name,
            "org.shadow.primary_law": primary_law_sha256,
            "org.shadow.candidate_law": cand_law,
        }) as span:
            try:
                sess = self._kernel.begin_turn(actor_name, key, pre_turn_state.clone(), env)
                step = sess.advance()
                ei = 0
                while step["outcome"] == "need_effect":
                    if ei >= len(recorded_effects):
                        step = {
                            "outcome": "contract_violation",
                            "code": "SHADOW_MISSING_EFFECT",
                            "detail": f"Candidate requested extra pre-commit effect #{ei + 1} ({step['effect'].get('kind')}) not recorded on primary turn.",
                        }
                        break
                    if ei < len(rebased_states):
                        sess.rebase_state(rebased_states[ei].clone())
                    val = recorded_effects[ei]
                    ei += 1
                    step = sess.resume(step["continuation_id"], val)
                shadow_step = step
            except Exception as exc:
                shadow_step = {"outcome": "contract_violation", "code": "SHADOW_ERR", "detail": str(exc)}

            p_out = str(primary_step.get("outcome", ""))
            s_out = str(shadow_step.get("outcome", ""))
            p_decs = [f"{d['decision']}={d['result']}" for d in (primary_step.get("decisions_evaluated") or [])]
            s_decs = [f"{d['decision']}={d['result']}" for d in (shadow_step.get("decisions_evaluated") or [])]
            p_intents = [_format_intent(o) for o in (primary_step.get("outbox") or [])]
            s_intents = [_format_intent(o) for o in (shadow_step.get("outbox") or [])]
            diverged = (p_out != s_out) or (p_decs != s_decs) or (p_intents != s_intents)

            span.set_attribute("org.shadow.diverged", diverged)
            span.set_attribute("org.shadow.primary_outcome", p_out)
            span.set_attribute("org.shadow.candidate_outcome", s_out)

        rec = {
            "TimestampUtc": datetime.now(timezone.utc).isoformat(),
            "CorrelationId": env.correlation_id,
            "EnvelopeId": env.envelope_id,
            "ActorName": actor_name,
            "Key": key,
            "MsgType": env.msg_type,
            "PrimaryLawSha256": primary_law_sha256,
            "CandidateLawSha256": cand_law,
            "PrimaryOutcome": p_out,
            "ShadowOutcome": s_out,
            "PrimaryDecisions": p_decs,
            "ShadowDecisions": s_decs,
            "PrimaryOutboxIntents": p_intents,
            "ShadowOutboxIntents": s_intents,
            "Diverged": diverged,
        }
        with self._lock:
            self.records.append(rec)
            if self._log_path is not None:
                with open(self._log_path, "a", encoding="utf-8") as f:
                    f.write(json.dumps(rec) + "\n")
        return rec
