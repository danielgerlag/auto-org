"""The contract between the runtime and its model providers (.NET `IOrgModelDriver` and `OrgModelDriverRegistry`).

Each provider module implements `ModelDriver` and calls `register_model_driver`. The engine and the agent runner only
use this module, so a new provider needs no change in either.
"""
from __future__ import annotations

from collections.abc import Callable, Iterable, Iterator
import contextlib
from dataclasses import dataclass, field
from typing import Any, Protocol, runtime_checkable

from autoorg_core.bindings import (
    CompactionBindingEntry,
    DecisionTierEntry,
    ModelTierEntry,
    OrgBindingsConfig,
    OrgBindingsValidationError,
)
from ._provider_utils import JudgeResult

_SUMMARY_INSTRUCTIONS = (
    "You are a precise conversation compactor. Summarize earlier messages concisely, "
    "preserving goals, decisions, verified hashes/IDs, tool outcomes, and open tasks."
)
_SUMMARY_MAX_TOKENS = 2048

Embedder = Callable[[str], "list[float] | None"]


@dataclass(frozen=True)
class RetryPolicy:
    """How the runtime repeats a failed model call. It always covers HTTP 429 and 503.

    Set `all_transient` when the provider's SDK does not retry agent turns at all, so lost connections and other
    server errors are repeated here too. A driver must keep its SDK from retrying anything this policy covers."""
    max_retries: int = 3
    all_transient: bool = False
    wait: Callable[[float], None] | None = None


@dataclass(frozen=True)
class ModelTurnRequest:
    """One model call. Messages use the Chat Completions shape, with these differences:

    - Attached files are `{"type": "file_bytes", "media_type", "filename", "bytes"}` content blocks.
    - Records a driver returned in `ModelTurn.messages` come back unchanged."""
    tier: ModelTierEntry
    instructions: str
    messages: list[dict[str, Any]]
    tools: list[dict[str, Any]]
    max_output_tokens: int
    temperature: float | None = None
    agent_name: str | None = None
    correlation_id: str | None = None


@dataclass(frozen=True)
class ModelTurn:
    """`tool_calls` are `{"id", "name", "arguments"}`. A `refusal` is a content filter or guardrail stop, which
    escalates the agent instead of counting as a failed call."""
    messages: list[dict[str, Any]] = field(default_factory=list)
    tool_calls: list[dict[str, Any]] = field(default_factory=list)
    text: str = ""
    input_tokens: int = 0
    output_tokens: int = 0
    refusal: str | None = None


class ModelDriver(Protocol):
    """One provider. Subclass it to inherit the defaults, which support agent turns and summaries only."""

    name: str
    retry: RetryPolicy = RetryPolicy()
    supports_judges: bool = False

    @property
    def ready(self) -> bool:
        """False when the bindings call no model through this driver, so it has no client."""
        return True

    def validate(self, bindings: OrgBindingsConfig) -> None:
        """Raises for bindings this provider rejects. Opens its client, so a missing SDK or credential fails here."""

    def run_turn(self, request: ModelTurnRequest) -> ModelTurn:
        raise NotImplementedError(f"Provider '{self.name}' does not run agent turns.")

    def summarize(self, tier: ModelTierEntry, transcript: str, message_count: int) -> str:
        """Condenses earlier messages for thread compaction."""
        turn = self.run_turn(ModelTurnRequest(
            tier=tier,
            instructions=_SUMMARY_INSTRUCTIONS,
            messages=[{"role": "user", "content": f"Summarize these {message_count} earlier messages:\n\n{transcript}"}],
            tools=[],
            max_output_tokens=_SUMMARY_MAX_TOKENS,
            temperature=0,
        ))
        if turn.refusal and not turn.text:
            raise RuntimeError(f"The summarizer refused the conversation: {turn.refusal}")
        return turn.text

    def evaluate_judge(self, judge_ir: dict[str, Any], evidence: list[Any]) -> JudgeResult:
        raise NotImplementedError(f"Provider '{self.name}' does not evaluate judges.")

    def embedding_rank(self) -> int | None:
        """The place of this provider among those that can embed memory text. The lowest wins, None can't embed."""
        return None

    def embedder(self, deployment: str) -> Embedder:
        raise NotImplementedError(f"Provider '{self.name}' does not embed text.")

    def close(self) -> None:
        pass


@dataclass(frozen=True)
class AgentHarnessRequest:
    """One whole agent activation, for a driver that runs its own tool loop."""
    agent_name: str
    tier: ModelTierEntry
    drivers: ModelDrivers
    instructions: str
    history: list[dict[str, Any]]
    user_content: str | list[dict[str, Any]]
    tools: list[dict[str, Any]]
    tool_handlers: dict[str, Callable[[dict[str, Any]], str]]
    max_turns: int
    max_tokens: int
    compaction: CompactionBindingEntry | None
    summarizer_tier: ModelTierEntry | None
    sandbox: Any
    on_tool_call: Callable[[str], None]
    on_tool_error: Callable[[str, Exception], None]
    on_usage: Callable[[int, int], None]


@dataclass(frozen=True)
class AgentHarnessResult:
    text: str = ""
    escalation_reason: str | None = None


@runtime_checkable
class AgentHarness(Protocol):
    """A driver that replaces the LangGraph tool loop. Its own SDKs own all retries."""

    def run_agent(self, request: AgentHarnessRequest) -> AgentHarnessResult: ...


@runtime_checkable
class LangChainBackend(Protocol):
    """A driver that can serve as the `backend_provider` of a Deep Agents tier."""

    def langchain_model(self, tier: ModelTierEntry) -> Any: ...


ModelDriverFactory = Callable[[OrgBindingsConfig], ModelDriver]
_FACTORIES: dict[str, ModelDriverFactory] = {}


def register_model_driver(name: str, factory: ModelDriverFactory) -> None:
    """Serves `provider = "<name>"`. `factory` gets the bindings: the provider's own section is in `providers`, and keys
    of a tier that only this provider knows are in the tier's `extra`. A second registration replaces the first."""
    _FACTORIES[_normalize(name)] = factory


def _normalize(name: str) -> str:
    return name.strip().lower()


class ModelDrivers:
    """The drivers of one engine, by provider name."""

    def __init__(self, drivers: Iterable[ModelDriver]):
        self._drivers = {_normalize(driver.name): driver for driver in drivers}

    @classmethod
    def from_bindings(cls, bindings: OrgBindingsConfig) -> ModelDrivers:
        return cls(factory(bindings) for factory in _FACTORIES.values())

    def __iter__(self) -> Iterator[ModelDriver]:
        return iter(self._drivers.values())

    def get(self, provider: str) -> ModelDriver | None:
        return self._drivers.get(provider)

    def __getitem__(self, provider: str) -> ModelDriver:
        return self._require(provider, "")

    def _require(self, provider: str, used_by: str) -> ModelDriver:
        driver = self._drivers.get(provider)
        if driver is None:
            raise OrgBindingsValidationError(
                f"LangGraph: No model driver is registered for provider '{provider}'{used_by}. "
                f"Registered: {', '.join(sorted(self._drivers))}. "
                "Call autoorg.register_model_driver(name, factory) before creating the engine."
            )
        return driver

    def validate(self, bindings: OrgBindingsConfig, ir: dict[str, Any]) -> None:
        """Fails at startup, not at the first turn, for bad bindings or a tier of this org that no driver serves."""
        for driver in self:
            driver.validate(bindings)
        for agent in ir.get("agents") or []:
            tier = bindings.find_model_tier(agent.get("modelTier"))
            if tier is not None:
                used_by = f" (model tier '{agent['modelTier']}', agent '{agent['name']}')"
                # A harness can summarize with models that have no driver.
                if not isinstance(self._require(tier.provider, used_by), AgentHarness):
                    self._require_turns(tier.provider, used_by)
                    self._validate_summarizer(bindings, agent["name"])
        for judge in ir.get("judges") or []:
            tier = bindings.find_decision_tier(judge.get("decisionTier"))
            if tier is not None:
                self.for_judge(judge, tier)

    def _require_turns(self, provider: str, used_by: str) -> None:
        if type(self._require(provider, used_by)).run_turn is ModelDriver.run_turn:
            raise OrgBindingsValidationError(f"Provider '{provider}' does not run agent turns{used_by}.")

    def _validate_summarizer(self, bindings: OrgBindingsConfig, agent_name: str) -> None:
        policy = bindings.resolve_compaction(agent_name)
        if policy is None or policy.strategy != "summarize" or not policy.summarizer_tier:
            return
        tier = bindings.find_model_tier(policy.summarizer_tier)
        if tier is not None:
            self._require_turns(
                tier.model_provider, f" (summarizer tier '{policy.summarizer_tier}', agent '{agent_name}')")

    def for_judge(self, judge_ir: dict[str, Any], tier: DecisionTierEntry) -> ModelDriver:
        used_by = f" (decision tier '{judge_ir['decisionTier']}', judge '{judge_ir.get('name')}')"
        driver = self._require(tier.provider, used_by)
        if not driver.supports_judges:
            raise OrgBindingsValidationError(f"Provider '{driver.name}' does not evaluate judges{used_by}.")
        return driver

    def embed_factory(self, deployment: str) -> Embedder:
        ranked = [(rank, driver) for driver in self if (rank := driver.embedding_rank()) is not None]
        if ranked:
            return min(ranked, key=lambda item: item[0])[1].embedder(deployment)

        def unavailable(_text: str) -> list[float] | None:
            raise ValueError("An embedding deployment is configured but no model provider that can embed text is available")

        return unavailable

    def close(self) -> None:
        for driver in self:
            with contextlib.suppress(Exception):
                driver.close()


class RoutingJudgeDriver:
    """Sends each judge to the driver of its decision tier."""

    def __init__(self, bindings: OrgBindingsConfig, drivers: ModelDrivers):
        self._bindings = bindings
        self._drivers = drivers

    def evaluate(self, judge_ir: dict[str, Any], evidence_values: list[Any]) -> JudgeResult:
        tier = self._bindings.require_decision_tier(judge_ir["decisionTier"])
        return self._drivers.for_judge(judge_ir, tier).evaluate_judge(judge_ir, evidence_values)
