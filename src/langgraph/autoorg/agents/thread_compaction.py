"""Keeps a turn's conversation within its compaction policy (.NET `CompactingChatClient`)."""
from __future__ import annotations

from collections.abc import Callable
from typing import Any

from autoorg_core.bindings import resolve_model_provider, resolve_model_tier
from autoorg_core.compaction import compact_messages, truncate_tool_result

from ..model_drivers import ModelDrivers
from .activation import AgentActivation
from .model_caller import ModelCaller

ThreadCompactor = Callable[[str, list[dict[str, Any]], dict[str, Any]], list[dict[str, Any]]]


class ThreadCompaction:
    """`policy` is the agent's `[threads.compaction]`, or None when it has none. `tier` is the agent's own model tier,
    which summarizes when the policy names no other."""

    def __init__(
        self,
        activation: AgentActivation,
        policy: dict[str, Any] | None,
        tier: dict[str, Any],
        model_tiers: dict[str, dict[str, Any]],
        drivers: ModelDrivers,
        models: ModelCaller,
        custom_compactor: ThreadCompactor | None,
        record_flight: Callable[..., None],
    ):
        self.policy = policy
        self._activation = activation
        self._tier = tier
        self._model_tiers = model_tiers
        self._drivers = drivers
        self._models = models
        self._custom_compactor = custom_compactor
        self._record_flight = record_flight

    @property
    def summarizer_tier(self) -> dict[str, Any] | None:
        name = (self.policy or {}).get("summarizer_tier")
        return resolve_model_tier(self._model_tiers, name) if name else None

    def compact(self, messages: list[dict[str, Any]]) -> list[dict[str, Any]]:
        if not self.policy or self.policy.get("strategy") == "none":
            return messages
        compacted, detail = compact_messages(
            self._activation.agent_name,
            messages,
            self.policy,
            summarize_fn=self._find_summarizer() if self.policy.get("strategy") == "summarize" else None,
            custom_compactor=self._custom_compactor,
        )
        if detail:
            self._record_flight(self._activation.correlation_id, f"Compactor:{self._activation.agent_name}",
                                "THREAD_COMPACTED", detail)
        return compacted

    def truncate(self, tool_result: str) -> str:
        limit = (self.policy or {}).get("max_tool_result_chars")
        if isinstance(limit, int) and limit > 0 and isinstance(tool_result, str):
            return truncate_tool_result(tool_result, limit)
        return tool_result

    def _find_summarizer(self) -> Callable[[str, int], str] | None:
        # A summarizer tier must not inherit the agent's provider.
        tier = {"deployment": self._tier["deployment"], **(self.summarizer_tier or self._tier)}
        driver = self._drivers.get(resolve_model_provider(tier))
        if driver is None or not driver.ready:
            return None
        return lambda transcript, count: self._models.call(
            driver, tier["deployment"], lambda: driver.summarize(tier, transcript, count))
