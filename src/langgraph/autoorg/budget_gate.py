"""Authorizes and records one organization's budget use. Every denial is recorded and escalated here, once."""
from __future__ import annotations

from collections.abc import Callable
from typing import Any

from autoorg_core.bindings import OrgBindingsConfig
from autoorg_core.budget import BudgetSnapshot, CorrelationBudgetTracker, ToolBudgetExceededError

ToolAdapter = Callable[[str, dict[str, Any], dict[str, Any]], Any]


class BudgetGate:
    """`tracker` holds the spend of each correlation. It reports nothing itself."""

    def __init__(
        self,
        ir: dict[str, Any],
        bindings: OrgBindingsConfig,
        record_flight: Callable[..., None],
        record_escalation: Callable[[str], None],
        clock: Callable[[], float] | None = None,
    ):
        self._bindings = bindings
        self._record_flight = record_flight
        self._record_escalation = record_escalation
        self.tracker = CorrelationBudgetTracker(ir.get("budgetDecls"), bindings, ir_tools=ir.get("tools"), clock=clock)

    def update_rules(self, ir: dict[str, Any]) -> None:
        """Applies a hot-swapped bundle's budgets and prices without resetting accumulated spend."""
        self.tracker.update_rules(ir.get("budgetDecls"), self._bindings, ir_tools=ir.get("tools"))

    def authorize(self, correlation_id: str) -> tuple[bool, BudgetSnapshot]:
        """Checks the correlation's accumulated spend."""
        allowed, spent = self.tracker.try_authorize_step(correlation_id)
        if not allowed:
            self._record_breach(spent, spent.breach_reason or "budget exceeded")
        return allowed, spent

    def invoke_tool(
        self, adapter: ToolAdapter, tool_name: str, op_name: str, ctx: dict[str, Any], args: dict[str, Any],
    ) -> tuple[Any, float | None]:
        """Calls a tool at its price. Returns its result and what the call cost, or None when it was free.

        Raises `ToolBudgetExceededError` when the correlation can't afford the call."""
        try:
            with self.tracker.reserve_tool_call(ctx["correlation_id"], tool_name, ctx["idempotency_key"], op_name=op_name) as cost:
                return adapter(op_name, ctx, args), cost or None
        except ToolBudgetExceededError as exc:
            self._record_breach(exc.snapshot, str(exc))
            raise

    def record_model_usage(
        self, correlation_id: str, tier: str, input_tokens: int, output_tokens: int, *, explicit_usd: float | None = None,
    ) -> None:
        self.tracker.record_model_usage(correlation_id, tier, input_tokens, output_tokens, explicit_usd=explicit_usd)

    def complete_turn(self, correlation_id: str, breach_recorded: bool) -> None:
        """Check accrued spend and elapsed time after all callbacks, without charging or retrying the turn."""
        allowed, spent = self.tracker.try_authorize_step(correlation_id)
        if not allowed and not breach_recorded:
            self._record_breach(spent, spent.breach_reason or "budget exceeded")

    def _record_breach(self, spent: BudgetSnapshot, reason: str) -> None:
        self._record_flight(spent.correlation_id, f"Budget:{spent.breached_budget_name}", "BUDGET_EXCEEDED", reason)
        if spent.on_exceeded_action == "escalate" and spent.escalate_role:
            self._record_escalation(f"{spent.escalate_role}:{spent.correlation_id}:BudgetExceeded")
