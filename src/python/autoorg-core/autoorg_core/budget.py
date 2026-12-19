"""
Thread-safe per-correlation cost, token, and latency budget enforcement (`budget` blocks)
for `autoorg-core` (shared by `autoorg-langgraph` and future Python runtime targets).
"""
from __future__ import annotations

from dataclasses import dataclass
import threading
import time
from typing import Any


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


class _CorrelationLedger:
    def __init__(self) -> None:
        self.started = time.monotonic()
        self.total_usd: float = 0.0
        self.total_tokens: int = 0
        self.breached: bool = False
        self.breached_budget_name: str | None = None
        self.on_exceeded_action: str | None = None
        self.escalate_role: str | None = None
        self.breach_reason: str | None = None


class CorrelationBudgetTracker:
    def __init__(
        self,
        budgets: list[dict[str, Any]] | None = None,
        bindings: dict[str, Any] | None = None,
        ir_tools: list[dict[str, Any]] | None = None,
    ) -> None:
        self._budgets = list(budgets or [])
        self._lock = threading.Lock()
        self._ledgers: dict[str, _CorrelationLedger] = {}
        self._tier_pricing: dict[str, tuple[float, float]] = {}
        self._tool_pricing: dict[str, float] = {}
        self._apply_pricing(bindings, ir_tools)

    def _apply_pricing(
        self,
        bindings: dict[str, Any] | None,
        ir_tools: list[dict[str, Any]] | None,
    ) -> None:
        self._tier_pricing.clear()
        self._tool_pricing.clear()
        for t in (ir_tools or []):
            if isinstance(t, dict) and t.get("costUsd") is not None and float(t["costUsd"]) > 0.0:
                self._tool_pricing[str(t["name"])] = float(t["costUsd"])
        if bindings:
            tiers = (bindings.get("models") or {}).get("tiers") or {}
            for name, cfg in tiers.items():
                if isinstance(cfg, dict):
                    inp = float(cfg.get("input_usd_per_1m") or 0.0)
                    out = float(cfg.get("output_usd_per_1m") or 0.0)
                    if inp > 0.0 or out > 0.0:
                        self._tier_pricing[name] = (inp, out)
            for name, cfg in (bindings.get("tools") or {}).items():
                if isinstance(cfg, dict) and cfg.get("cost_usd_per_call") is not None:
                    self._tool_pricing[name] = float(cfg["cost_usd_per_call"])

    def update_rules(
        self,
        budgets: list[dict[str, Any]] | None = None,
        bindings: dict[str, Any] | None = None,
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
            ledger = self._ledgers.setdefault(correlation_id, _CorrelationLedger())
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

    def record_tool_call(
        self,
        correlation_id: str,
        tool_name: str,
        explicit_usd: float | None = None,
    ) -> tuple[bool, BudgetSnapshot]:
        usd = explicit_usd if explicit_usd is not None else self._tool_pricing.get(tool_name, 0.0)
        return self.record_usage(correlation_id, 0, usd)

    def record_usage(self, correlation_id: str, tokens: int, usd: float) -> tuple[bool, BudgetSnapshot]:
        with self._lock:
            ledger = self._ledgers.setdefault(correlation_id, _CorrelationLedger())
            ledger.total_tokens += max(0, int(tokens))
            ledger.total_usd += max(0.0, float(usd))
            self._evaluate_locked(ledger)
            snap = self._to_snapshot(correlation_id, ledger)
            return (not ledger.breached), snap

    def get_snapshot(self, correlation_id: str) -> BudgetSnapshot:
        with self._lock:
            ledger = self._ledgers.setdefault(correlation_id, _CorrelationLedger())
            return self._to_snapshot(correlation_id, ledger)

    def _evaluate_locked(self, ledger: _CorrelationLedger) -> None:
        if ledger.breached or not self._budgets:
            return
        elapsed_ms = int((time.monotonic() - ledger.started) * 1000)
        for b in self._budgets:
            max_usd = b.get("maxUsdPerCorrelation")
            if max_usd is not None and ledger.total_usd > float(max_usd) + 1e-9:
                self._mark_breached(ledger, b, f"USD cost ${ledger.total_usd:.4f} exceeded max_usd_per_correlation ${float(max_usd):.2f}")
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
            total_tokens=l.total_tokens,
            elapsed_ms=int((time.monotonic() - l.started) * 1000),
            breached=l.breached,
            breached_budget_name=l.breached_budget_name,
            on_exceeded_action=l.on_exceeded_action,
            escalate_role=l.escalate_role,
            breach_reason=l.breach_reason,
        )
