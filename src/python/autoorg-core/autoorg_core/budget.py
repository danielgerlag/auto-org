"""
Thread-safe per-correlation cost, token, and latency budget enforcement (`budget` blocks)
for `autoorg-core` (shared by `autoorg-langgraph` and future Python runtime targets).
"""
from __future__ import annotations

from collections.abc import Callable, Iterator
from contextlib import contextmanager
from dataclasses import dataclass
import math
import threading
import time
from typing import Any

from .bindings import DecisionTierEntry, ModelTierEntry, OrgBindingsConfig


@dataclass
class BudgetSnapshot:
    correlation_id: str
    total_usd: float
    total_tokens: int
    elapsed_ms: int
    breached: bool
    breached_budget_name: str | None = None
    on_exceeded_action: str | None = None
    escalate_role: str | None = None
    breach_reason: str | None = None
    reserved_usd: float = 0.0


@dataclass(frozen=True)
class ToolHistoryStats:
    """Aggregate tool replay state in this tracker, including retained ledger rows."""

    correlations: int
    finalized_correlations: int
    replay_keys: int
    active_reservations: int


def model_cost_usd(tier: ModelTierEntry | DecisionTierEntry, input_tokens: int, output_tokens: int) -> float | None:
    """USD cost of one model or judge call. None when the tier has no price or no usage was reported."""
    input_rate, output_rate = tier.input_usd_per_1m, tier.output_usd_per_1m
    if (input_tokens <= 0 and output_tokens <= 0) or (input_rate <= 0 and output_rate <= 0):
        return None
    return round((max(0, input_tokens) * input_rate + max(0, output_tokens) * output_rate) / 1_000_000.0, 8)


class ToolBudgetExceededError(PermissionError):
    """A permanent refusal. No adapter was invoked for the denied call."""

    def __init__(self, snapshot: BudgetSnapshot, tool_name: str) -> None:
        super().__init__(f"Budget '{snapshot.breached_budget_name}' exceeded before tool '{tool_name}': {snapshot.breach_reason}")
        self.snapshot = snapshot


class _CorrelationLedger:
    def __init__(self, clock: Callable[[], float]) -> None:
        self.clock = clock
        self.started_ns = round(clock() * 1_000_000_000)
        self.total_usd: float = 0.0
        self.reserved_usd: float = 0.0
        # An empty set is still open for new tools. None permanently closes this row
        # and frees even the empty set's storage when many correlations retire.
        self.priced_effects: set[str] | None = set()
        self.active_reservations = 0
        self.total_tokens: int = 0
        self.breached: bool = False
        self.breached_budget_name: str | None = None
        self.on_exceeded_action: str | None = None
        self.escalate_role: str | None = None
        self.breach_reason: str | None = None

    def elapsed_ms(self) -> int:
        return (round(self.clock() * 1_000_000_000) - self.started_ns) // 1_000_000


class CorrelationBudgetTracker:
    def __init__(
        self,
        budgets: list[dict[str, Any]] | None = None,
        bindings: OrgBindingsConfig | None = None,
        ir_tools: list[dict[str, Any]] | None = None,
        clock: Callable[[], float] | None = None,
    ) -> None:
        self._clock = clock or time.monotonic
        self._budgets = list(budgets or [])
        self._lock = threading.Lock()
        self._ledgers: dict[str, _CorrelationLedger] = {}
        self._tier_pricing: dict[str, tuple[float, float]] = {}
        self._tool_pricing: dict[str, float] = {}
        self._apply_pricing(bindings, ir_tools)

    def _apply_pricing(
        self,
        bindings: OrgBindingsConfig | None,
        ir_tools: list[dict[str, Any]] | None,
    ) -> None:
        self._tier_pricing.clear()
        self._tool_pricing.clear()
        for t in (ir_tools or []):
            if isinstance(t, dict) and t.get("costUsd") is not None and float(t["costUsd"]) > 0.0:
                self._tool_pricing[str(t["name"])] = float(t["costUsd"])
        if bindings is not None:
            for name, tier in bindings.model_tiers.items():
                self._tier_pricing[name] = (tier.input_usd_per_1m, tier.output_usd_per_1m)
            for name, tool in bindings.tools.items():
                if tool.cost_usd_per_call is not None:
                    self._tool_pricing[name] = tool.cost_usd_per_call

    def update_rules(
        self,
        budgets: list[dict[str, Any]] | None = None,
        bindings: OrgBindingsConfig | None = None,
        ir_tools: list[dict[str, Any]] | None = None,
    ) -> None:
        """Update budget caps and pricing across hot-swap/upgrade WITHOUT resetting in-flight correlation ledgers."""
        with self._lock:
            self._budgets = list(budgets or [])
            self._apply_pricing(bindings, ir_tools)
            for ledger in self._ledgers.values():
                self._evaluate_locked(ledger)

    @property
    def has_budgets(self) -> bool:
        return len(self._budgets) > 0

    def try_authorize_step(self, correlation_id: str) -> tuple[bool, BudgetSnapshot]:
        with self._lock:
            ledger = self._ledgers.setdefault(correlation_id, _CorrelationLedger(self._clock))
            self._evaluate_locked(ledger)
            snap = self._to_snapshot(correlation_id, ledger)
            return (not ledger.breached), snap

    def _resolve_tier_pricing(self, model_tier: str) -> tuple[float, float] | None:
        if model_tier in self._tier_pricing:
            return self._tier_pricing[model_tier]
        for fb in ("*", "default", "default-llm"):
            if fb in self._tier_pricing:
                return self._tier_pricing[fb]
        return None

    def record_model_usage(
        self,
        correlation_id: str,
        model_tier: str,
        input_tokens: int,
        output_tokens: int,
        explicit_usd: float | None = None,
    ) -> tuple[bool, BudgetSnapshot]:
        usd = explicit_usd if explicit_usd is not None else 0.0
        if explicit_usd is None:
            pricing = self._resolve_tier_pricing(model_tier)
            if pricing is not None:
                in_p, out_p = pricing
                usd = (max(0, input_tokens) / 1_000_000.0) * in_p + (max(0, output_tokens) / 1_000_000.0) * out_p
        return self.record_usage(correlation_id, max(0, input_tokens) + max(0, output_tokens), usd)

    def _tool_price(self, tool_name: str) -> float:
        cost = self._tool_pricing.get(tool_name, 0.0)
        if not math.isfinite(cost) or cost < 0:
            raise ValueError(f"Invalid USD price for tool '{tool_name}'.")
        return cost

    def tool_history_stats(self) -> ToolHistoryStats:
        """Return a consistent snapshot without exposing correlation or operation IDs."""
        with self._lock:
            finalized = keys = active = 0
            for ledger in self._ledgers.values():
                if ledger.priced_effects is None:
                    finalized += 1
                else:
                    keys += len(ledger.priced_effects)
                active += ledger.active_reservations
            return ToolHistoryStats(
                correlations=len(self._ledgers), finalized_correlations=finalized,
                replay_keys=keys, active_reservations=active,
            )

    def try_finalize_tool_history(self, correlation_id: str) -> bool:
        """Discard replay keys only after the host has permanently fenced all reuse.

        The host must drain outstanding work and rule out retries across all replicas
        and restarts. This tracker can only check local reservations. The ledger,
        including its breach status, remains terminal for tools in this tracker.
        """
        with self._lock:
            ledger = self._ledgers.get(correlation_id)
            if ledger is None or ledger.active_reservations:
                return False
            ledger.priced_effects = None
            return True

    def _tool_ledger_locked(self, correlation_id: str) -> tuple[_CorrelationLedger, set[str]]:
        ledger = self._ledgers.get(correlation_id)
        if ledger is None:
            ledger = _CorrelationLedger(self._clock)
            self._ledgers[correlation_id] = ledger
        if ledger.priced_effects is None:
            raise RuntimeError("Tool history has been finalized for this correlation.")
        return ledger, ledger.priced_effects

    @contextmanager
    def reserve_tool_call(
        self, correlation_id: str, tool_name: str, idempotency_key: str | None = None,
        *, op_name: str | None = None,
    ) -> Iterator[float]:
        """Reserve a fixed price atomically and settle once, even on an ambiguous adapter failure.

        Yields the USD charged for this call. An outbox retry reuses its original charge. No ledger lock is held during I/O.
        """
        with self._lock:
            ledger, effects = self._tool_ledger_locked(correlation_id)
            replay = idempotency_key is not None and idempotency_key in effects
            cost = 0.0 if replay else self._tool_price(tool_name)
            self._evaluate_locked(ledger, projected_usd=cost)
            if ledger.breached:
                operation = f"{tool_name}.{op_name}" if op_name else tool_name
                raise ToolBudgetExceededError(self._to_snapshot(correlation_id, ledger), operation)
            # Even a free effect can be retried after a hot swap introduces a price or a cap.
            if not replay and idempotency_key is not None:
                effects.add(idempotency_key)
            # A free call or replay holds no dollars but can still be in flight.
            ledger.active_reservations += 1
            ledger.reserved_usd += cost
        try:
            yield cost
        finally:
            with self._lock:
                ledger.active_reservations -= 1
                ledger.reserved_usd = max(0.0, ledger.reserved_usd - cost)
                ledger.total_usd += cost
                self._evaluate_locked(ledger)

    def restore_tool_charge(self, correlation_id: str, tool_name: str, idempotency_key: str) -> None:
        """Rebuild known spend from the completed prefix of an unacknowledged batch."""
        with self._lock:
            ledger, effects = self._tool_ledger_locked(correlation_id)
            if idempotency_key in effects:
                return
            cost = self._tool_price(tool_name)
            effects.add(idempotency_key)
            ledger.total_usd += cost
            self._evaluate_locked(ledger)

    def record_tool_call(
        self,
        correlation_id: str,
        tool_name: str,
        explicit_usd: float | None = None,
    ) -> tuple[bool, BudgetSnapshot]:
        with self._lock:
            ledger, _ = self._tool_ledger_locked(correlation_id)
            usd = explicit_usd if explicit_usd is not None else self._tool_pricing.get(tool_name, 0.0)
            return self._record_usage_locked(correlation_id, ledger, 0, usd)

    def record_usage(self, correlation_id: str, tokens: int, usd: float) -> tuple[bool, BudgetSnapshot]:
        with self._lock:
            ledger = self._ledgers.setdefault(correlation_id, _CorrelationLedger(self._clock))
            return self._record_usage_locked(correlation_id, ledger, tokens, usd)

    def _record_usage_locked(
        self, correlation_id: str, ledger: _CorrelationLedger, tokens: int, usd: float,
    ) -> tuple[bool, BudgetSnapshot]:
        ledger.total_tokens += max(0, int(tokens))
        ledger.total_usd += max(0.0, float(usd))
        self._evaluate_locked(ledger)
        snap = self._to_snapshot(correlation_id, ledger)
        return (not ledger.breached), snap

    def get_snapshot(self, correlation_id: str) -> BudgetSnapshot:
        with self._lock:
            ledger = self._ledgers.setdefault(correlation_id, _CorrelationLedger(self._clock))
            return self._to_snapshot(correlation_id, ledger)

    def peek_snapshot(self, correlation_id: str) -> BudgetSnapshot:
        """Observe spend without starting the latency clock for an unused correlation."""
        with self._lock:
            ledger = self._ledgers.get(correlation_id)
            if ledger is None:
                return BudgetSnapshot(correlation_id, 0.0, 0, 0, False)
            return self._to_snapshot(correlation_id, ledger)

    def _evaluate_locked(self, ledger: _CorrelationLedger, projected_usd: float = 0.0) -> None:
        if ledger.breached or not self._budgets:
            return
        elapsed_ms = ledger.elapsed_ms()
        check_usd = ledger.total_usd + ledger.reserved_usd + projected_usd
        for b in self._budgets:
            max_usd = b.get("maxUsdPerCorrelation")
            if max_usd is not None and check_usd > float(max_usd) + float(max_usd) * 1e-12:
                kind = "Projected USD cost" if projected_usd > 0 or ledger.reserved_usd > 0 else "USD cost"
                self._mark_breached(ledger, b, f"{kind} ${check_usd:.12g} exceeded max_usd_per_correlation ${float(max_usd):.12g}")
                return
            max_tok = b.get("maxTokensPerCorrelation")
            if max_tok is not None and ledger.total_tokens > int(max_tok):
                self._mark_breached(ledger, b, f"Tokens {ledger.total_tokens} exceeded max_tokens_per_correlation {int(max_tok)}")
                return
            max_lat = b.get("maxLatencyMs")
            if max_lat is not None and elapsed_ms > int(max_lat):
                self._mark_breached(ledger, b, f"Latency {elapsed_ms}ms exceeded max_latency_ms {int(max_lat)}ms")
                return

    @staticmethod
    def _mark_breached(ledger: _CorrelationLedger, b: dict[str, Any], reason: str) -> None:
        ledger.breached = True
        ledger.breached_budget_name = str(b.get("name", ""))
        ledger.on_exceeded_action = str(b.get("onExceededAction", "halt"))
        ledger.escalate_role = b.get("escalateRole")
        ledger.breach_reason = reason

    @staticmethod
    def _to_snapshot(corr_id: str, l: _CorrelationLedger) -> BudgetSnapshot:
        return BudgetSnapshot(
            correlation_id=corr_id,
            total_usd=round(l.total_usd, 6),
            reserved_usd=l.reserved_usd,
            total_tokens=l.total_tokens,
            elapsed_ms=l.elapsed_ms(),
            breached=l.breached,
            breached_budget_name=l.breached_budget_name,
            on_exceeded_action=l.on_exceeded_action,
            escalate_role=l.escalate_role,
            breach_reason=l.breach_reason,
        )
