"""Runs the judges, read-only tools and externs an actor turn waits for before it commits, and records them."""
from __future__ import annotations

from collections.abc import Callable
import time
from typing import Any

from autoorg_core.bindings import DecisionTierEntry, OrgBindingsConfig
from autoorg_core.budget import model_cost_usd
from autoorg_core.telemetry import OrgTelemetry
from autoorg_core.value_types import decode_text_result

from .._provider_utils import JudgeResult
from ..budget_gate import BudgetGate, ToolAdapter
from ..correlation_files import CorrelationFiles
from .actor_instances import BundleVersion


class PreCommitEffects:
    """`judges` evaluates a judge declaration. Tests replace it."""

    def __init__(
        self,
        *,
        bindings: OrgBindingsConfig,
        judges: Any,
        tools: dict[str, ToolAdapter],
        externs: dict[str, Callable[[dict[str, Any]], Any]],
        budget: BudgetGate,
        files: CorrelationFiles,
        telemetry: OrgTelemetry,
        record_flight: Callable[..., None],
    ):
        self._bindings = bindings
        self.judges = judges
        self._tools = tools
        self._externs = externs
        self._budget = budget
        self._files = files
        self._telemetry = telemetry
        self._record_flight = record_flight

    def execute(
        self, version: BundleVersion, correlation_id: str, actor_name: str, caller_key: str | None, effect: dict[str, Any],
    ) -> Any:
        """`caller_key` is the actor key, or None when the actor declares none."""
        kind = effect["kind"]
        if kind == "judge":
            return self._evaluate_judge(version, correlation_id, actor_name, effect)
        if kind == "tool":
            return self._invoke_tool(version, correlation_id, actor_name, caller_key, effect)
        if kind == "extern":
            return self._invoke_extern(version, correlation_id, effect)
        raise ValueError(f"Unsupported pre-commit effect {effect}")

    def _evaluate_judge(self, version: BundleVersion, corr_id: str, actor_name: str, effect: dict[str, Any]) -> Any:
        judge = version.kernel.judges[effect["judgeName"]]
        with self._telemetry.start_span("org.judge", {
            "org.name": version.ir.get("name"),
            "org.correlation_id": corr_id,
            "org.actor": actor_name,
            "org.judge": judge["name"],
        }) as span:
            result = JudgeResult(*self.judges.evaluate(judge, effect["evidence"]))
            span.set_attribute("org.latency_ms", result.latency_ms)
            span.set_attribute("org.summary", result.summary)
        tier = self._bindings.find_decision_tier(judge["decisionTier"]) or DecisionTierEntry()
        cost = model_cost_usd(tier, result.input_tokens, result.output_tokens)
        self._budget.record_model_usage(
            corr_id, judge["decisionTier"], result.input_tokens, result.output_tokens, explicit_usd=cost or 0.0)
        self._record_flight(
            corr_id, f"Judge:{judge['name']}", "JUDGE_EVAL", result.summary, latency_ms=result.latency_ms,
            input_tokens=result.input_tokens, output_tokens=result.output_tokens, cost_usd=cost)
        return result.value

    def _invoke_tool(
        self, version: BundleVersion, corr_id: str, actor_name: str, caller_key: str | None, effect: dict[str, Any],
    ) -> Any:
        tool_name, op_name = effect["tool"], effect["op"]
        started = time.monotonic()
        adapter = self._tools[tool_name]
        result, cost = self._budget.invoke_tool(adapter, tool_name, op_name, {
            "correlation_id": corr_id,
            "caller_principal": actor_name,
            "idempotency_key": None,
            "caller_key": caller_key,
        }, effect["args"])
        latency_ms = elapsed_ms(started)
        ops = (version.kernel.tools.get(tool_name) or {}).get("opDecls") or []
        op = next((op for op in ops if op["name"] == op_name), None)
        if op is not None:
            return_type = str(op.get("returnType") or "")
            self._files.register_returned(corr_id, return_type, result)
            if getattr(adapter, "returns_text", False) is True:
                result = decode_text_result(return_type, result)
        self._record_flight(corr_id, f"Tool:{tool_name}.{op_name}", "ACTOR_TOOL_CALL", f"caller={actor_name} => {result}",
                            latency_ms=latency_ms, cost_usd=cost)
        return result

    def _invoke_extern(self, version: BundleVersion, corr_id: str, effect: dict[str, Any]) -> Any:
        name = effect["externName"]
        started = time.monotonic()
        result = self._externs[name](effect["args"])
        latency_ms = elapsed_ms(started)
        declared = version.kernel.externs.get(name) or {}
        self._files.register_returned(corr_id, str(declared.get("returnType") or ""), result)
        self._record_flight(corr_id, f"Extern:{name}", "EXTERN_FN_CALL", f"=> {result}", latency_ms=latency_ms)
        return result


def elapsed_ms(started: float) -> int:
    return int((time.monotonic() - started) * 1000)
