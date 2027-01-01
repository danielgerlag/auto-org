"""Runs one agent turn, from budget admission to the messages it leaves for delivery."""
from __future__ import annotations

from collections.abc import Callable, Iterator
from contextlib import ExitStack, contextmanager
from dataclasses import dataclass, field
from functools import partial
import json
import logging
import time
from typing import Any
import uuid

from langgraph.errors import GraphBubbleUp

from autoorg_core.bindings import ModelTierEntry, OrgBindingsConfig, SandboxProfileEntry
from autoorg_core.budget import model_cost_usd
from autoorg_core.ingress_inbox import InboxOutcome
from autoorg_core.kernel import OrgAclDeniedError, OrgContractViolationError
from autoorg_core.sandbox import ActiveCallerSandbox
from autoorg_core.telemetry import OrgTelemetry
from autoorg_core.thread_store import ThreadStore
from autoorg_core.outbox_retry import mark_agent_turn

from .._provider_utils import TokenUsage
from ..budget_gate import BudgetGate
from ..model_drivers import AgentHarness, AgentHarnessRequest, ModelDriver, ModelDrivers
from ..model_failures import is_transient_model_failure, record_error_escalation, summarize_error
from ..receiver_wait_meter import ReceiverWaitMeter
from .activation import AgentActivation, AgentTurnResult
from .model_caller import ModelCaller
from .model_loop import ModelLoop, ModelRun, record_harness_escalation, record_tool_error
from .prompt_builder import PromptBuilder
from .thread_compaction import ThreadCompaction, ThreadCompactor
from .threads import AgentThread, AgentThreads
from .tool import AgentTool, AgentToolContext, AgentToolUse
from .toolbox import AgentToolbox

# Refusals by the org's own rules, never failures of the model.
_POLICY_ERRORS = (PermissionError, OrgAclDeniedError, OrgContractViolationError)

_log = logging.getLogger(__name__)


@dataclass(kw_only=True)
class _Turn:
    """One turn's inputs, and what running it produced."""
    activation: AgentActivation
    tier: ModelTierEntry
    driver: ModelDriver
    use: AgentToolUse
    tools: list[AgentTool]
    instructions: str
    user_prompt: str
    user_content: str | list[dict[str, Any]]
    models: ModelCaller
    compaction: ThreadCompaction
    usage: TokenUsage = field(default_factory=TokenUsage)
    run: ModelRun = ModelRun()
    error: Exception | None = None


@dataclass(frozen=True)
class _SandboxClaim:
    owner: str
    key: str
    profile: SandboxProfileEntry


class AgentTurnRunner:
    """Admits a turn, serializes and deduplicates it, binds its sandbox, runs the model, saves the conversation and
    settles failures and escalations. The caller delivers the messages it returns."""

    def __init__(
        self,
        *,
        org_name: str,
        bindings: OrgBindingsConfig,
        drivers: ModelDrivers,
        thread_store: ThreadStore,
        sandboxes: Any,
        toolbox: AgentToolbox,
        prompts: PromptBuilder,
        budget: BudgetGate,
        waits: ReceiverWaitMeter,
        telemetry: OrgTelemetry,
        record_flight: Callable[..., None],
        record_escalation: Callable[[str], None],
        thread_compactor: ThreadCompactor | None = None,
    ):
        self._org_name = org_name
        self._bindings = bindings
        self._drivers = drivers
        self._threads = AgentThreads(thread_store, waits)
        self._sandboxes = sandboxes
        self._toolbox = toolbox
        self._prompts = prompts
        self._budget = budget
        self._telemetry = telemetry
        self._record_flight = record_flight
        self._record_escalation = record_escalation
        self._thread_compactor = thread_compactor

    def find_conversation_lock(self, activation: AgentActivation) -> tuple[str, bool] | None:
        """The conversation lock this activation will wait for and whether it is busy, so ingress can shed it before any
        budget or model work."""
        return self._threads.find_conversation_lock(activation)

    def run(
        self, activation: AgentActivation, *, retries_failed_turn: bool = False, ingress_wait: Any = None,
        before_turn: Callable[[], None] | None = None,
    ) -> AgentTurnResult:
        """`retries_failed_turn` says the caller redelivers the message after a failure: a transient model failure that
        had no side effects is then raised instead of escalated. `ingress_wait` is given up once the conversation lock
        is held. `before_turn` runs once all locks are held. If it raises, the model doesn't run."""
        corr_id = activation.correlation_id
        with self._telemetry.start_span("org.agent", {
            "org.name": self._org_name,
            "org.law_sha256": activation.binding.law_sha256,
            "org.correlation_id": corr_id,
            "org.agent": activation.agent_name,
            "org.msg_type": activation.msg_type,
        }) as span:
            started = time.monotonic()
            with self._threads.enter(activation, ingress_wait) as thread:
                # A replay comes first: it costs nothing, and must work even if the agent's budget is used up or its current
                # tools and bindings no longer work.
                replayed = self._find_replay(activation, thread)
                if replayed is not None:
                    return AgentTurnResult(replayed, outcome=InboxOutcome.DUPLICATE_IGNORED)
                allowed, spent = self._budget.authorize(corr_id)
                span.set_attribute("org.budget.usd", spent.total_usd)
                span.set_attribute("org.budget.tokens", spent.total_tokens)
                if not allowed:
                    return AgentTurnResult(outcome=InboxOutcome.BUDGET_EXCEEDED)
                turn = self._prepare(activation)
                with self._sandbox(turn, thread):
                    if before_turn is not None:
                        before_turn()
                    self._run_and_save(turn, thread)
            if not turn.use.budget_breach_recorded:
                self._budget.authorize(corr_id)
            self._record_run(turn, int((time.monotonic() - started) * 1000))
            escalation = self._settle(turn, span, retries_failed_turn)
        if escalation and not turn.use.emitted:
            self._record_escalation(f"{activation.agent['escalatesToRole']}:{corr_id}:{escalation}")
        return AgentTurnResult(turn.use.emitted, escalation)

    def _find_replay(self, activation: AgentActivation, thread: AgentThread) -> list[dict[str, Any]] | None:
        """The messages of an earlier turn for the same envelope, or None when there was none."""
        replayed = thread.find_replay()
        if replayed is not None:
            self._record_flight(
                activation.correlation_id, f"Agent:{activation.agent_name}", "AGENT_DUPLICATE_IGNORED",
                f"env={activation.envelope_id} thread={activation.thread_key or 'stateless'} replayed={len(replayed)}")
        return replayed

    def _prepare(self, activation: AgentActivation) -> _Turn:
        tier = self._bindings.require_model_tier(activation.agent["modelTier"])
        driver = self._drivers[tier.provider]
        use = AgentToolUse()
        tools = self._toolbox.build(AgentToolContext(activation, use))
        instructions = self._prompts.build_instructions(activation)
        user_prompt = self._prompts.build_user_prompt(activation)
        user_content = self._prompts.build_user_content(activation, user_prompt)
        models = ModelCaller(activation, self._record_flight)
        policy = self._bindings.resolve_compaction(activation.agent_name)
        return _Turn(
            activation=activation, tier=tier, driver=driver, use=use, tools=tools, instructions=instructions,
            user_prompt=user_prompt, user_content=user_content, models=models,
            compaction=ThreadCompaction(activation, policy, tier, self._bindings, self._drivers, models,
                                        self._thread_compactor, self._record_flight),
        )

    @contextmanager
    def _sandbox(self, turn: _Turn, thread: AgentThread) -> Iterator[None]:
        """Binds the agent's sandbox to the turn, if the bindings give it one, and holds its workspace until the turn ends.
        The lock always comes after the conversation's, so turns that share both can't deadlock."""
        if self._sandboxes is None:
            yield
            return
        claim = self._find_sandbox(turn.activation)
        with ExitStack() as held:
            held.enter_context(self._sandboxes.holding_locks(thread.locks))
            if claim is not None:
                held.enter_context(self._sandboxes.lock_workspace(claim.owner, claim.key))
            turn.use.holding_locks = partial(self._sandboxes.holding_locks, self._sandboxes.held_locks)
            if claim is not None:
                held.enter_context(self._bind_sandbox(turn, claim))
            yield

    @contextmanager
    def _bind_sandbox(self, turn: _Turn, claim: _SandboxClaim) -> Iterator[None]:
        self._sandboxes.begin_turn(claim.owner, claim.key)
        try:
            sandbox, *_ = self._sandboxes.acquire(claim.owner, claim.key, claim.profile.name, claim.profile)
            bound = ActiveCallerSandbox(
                sandbox=sandbox, owner_name=claim.owner, lease_key=claim.key, profile=claim.profile)
            turn.use.caller_sandbox = bound
            turn.instructions += self._prompts.sandbox_instructions(bound)
            turn.tools.extend(self._toolbox.build_sandbox_tools(bound))
            yield
        finally:
            self._sandboxes.end_turn(claim.owner, claim.key, touch_lease=turn.use.caller_sandbox is not None)

    def _find_sandbox(self, activation: AgentActivation) -> _SandboxClaim | None:
        profile = self._bindings.resolve_sandbox_profile(activation.agent_name) if self._sandboxes is not None else None
        if profile is None:
            return None
        workspace = self._bindings.agent_sandboxes[activation.agent_name].sandbox_workspace
        # Stateless agents get a sandbox per envelope, so concurrent envelopes in one correlation never race. A named
        # workspace is keyed by thread or correlation, so the agents that share it resolve the same lease.
        key = (activation.thread_key
               or (activation.correlation_id if workspace else activation.envelope_id)
               or f"{activation.correlation_id}:{uuid.uuid4().hex[:12]}")
        return _SandboxClaim(workspace or activation.agent_name, key, profile)

    def _run_and_save(self, turn: _Turn, thread: AgentThread) -> None:
        saved = thread.history
        try:
            history = turn.compaction.compact(list(saved)) if saved is not None else []
            run = self._run_model(turn, history)
            # Compaction may call a summarizer model, so it can fail like the run itself.
            next_history = self._next_history(turn, history, run.text) if turn.activation.thread_key is not None else None
        except (*_POLICY_ERRORS, GraphBubbleUp):
            raise
        except Exception as exc:
            turn.error = exc
            # The partial conversation is never saved. Messages already emitted are, so a redelivery replays
            # them instead of repeating the turn. Without any, the same message can be submitted again.
            if turn.use.emitted:
                self._save(turn, thread, None)
            return
        turn.run = run
        self._save(turn, thread, next_history)

    def _run_model(self, turn: _Turn, history: list[dict[str, Any]]) -> ModelRun:
        if isinstance(turn.driver, AgentHarness):
            return self._run_harness(turn, turn.driver, history)
        messages = turn.compaction.compact([*history, {"role": "user", "content": turn.user_content}])
        return ModelLoop(
            turn.activation, turn.tier, turn.driver, turn.instructions, turn.tools, turn.use, turn.models,
            turn.compaction, partial(self._record_usage, turn), self._record_flight,
        ).run(messages)

    def _run_harness(self, turn: _Turn, harness: AgentHarness, history: list[dict[str, Any]]) -> ModelRun:
        activation = turn.activation
        result = harness.run_agent(AgentHarnessRequest(
            agent_name=activation.agent_name,
            tier=turn.tier,
            drivers=self._drivers,
            instructions=turn.instructions,
            history=list(history),
            user_content=turn.user_content,
            tools=[tool.schema for tool in turn.tools],
            tool_handlers={tool.name: tool.handler for tool in turn.tools},
            max_turns=activation.max_turns,
            max_tokens=activation.max_tokens,
            compaction=turn.compaction.policy,
            summarizer_tier=turn.compaction.summarizer_tier,
            sandbox=turn.use.caller_sandbox.sandbox if turn.use.caller_sandbox is not None else None,
            on_tool_call=turn.use.calls.append,
            on_tool_error=partial(record_tool_error, activation, self._record_flight),
            on_usage=partial(self._record_usage, turn),
        ))
        reason = result.escalation_reason
        if reason is not None:
            record_harness_escalation(activation, self._record_flight, reason)
        return ModelRun(result.text, reason is not None or (not turn.use.emitted and bool(activation.agent["emits"])), reason or "")

    def _record_usage(self, turn: _Turn, input_tokens: int, output_tokens: int) -> None:
        turn.usage.add(input_tokens, output_tokens)
        if input_tokens > 0 or output_tokens > 0:
            self._budget.record_model_usage(
                turn.activation.correlation_id, turn.activation.agent["modelTier"], input_tokens, output_tokens)

    @staticmethod
    def _next_history(turn: _Turn, history: list[dict[str, Any]], answer: str) -> list[dict[str, Any]]:
        emitted = "; ".join(f"{e['msg_type']}({json.dumps(e['payload'])})" for e in turn.use.emitted)
        return turn.compaction.compact([
            *history,
            {"role": "user", "content": turn.user_prompt},
            {"role": "assistant", "content": answer or emitted},
        ])

    def _save(self, turn: _Turn, thread: AgentThread, history: list[dict[str, Any]] | None) -> None:
        bound = turn.use.caller_sandbox
        try:
            # With filestore workspace archiving, the checkpoint must succeed before the turn is marked processed.
            if bound is not None and self._sandboxes.binding.workspace_archive == "filestore":
                bound.sandbox.snapshot()
            thread.save(history, turn.use.emitted)
        except Exception as exc:
            mark_agent_turn(exc)  # Nothing records that the model ran, so a redelivery runs it again.
            raise

    def _record_run(self, turn: _Turn, elapsed_ms: int) -> None:
        activation, usage = turn.activation, turn.usage
        thread = "fresh" if activation.thread_key is None else f"thread:{activation.thread_key}"
        outcome = f"thread={thread}, toolCalls={len(turn.use.calls)}, emitted={bool(turn.use.emitted)}"
        if turn.error is not None:
            outcome += f", error={summarize_error(turn.error)}"
        elif turn.run.cap_reason:
            outcome += f", cap={turn.run.cap_reason}"
        self._record_flight(
            activation.correlation_id,
            f"Agent:{activation.agent_name}({turn.tier.deployment})",
            "AGENT_RUN" if turn.error is None else "AGENT_ERROR",
            f"on {activation.msg_type} [{outcome}]",
            latency_ms=elapsed_ms,
            input_tokens=usage.input_tokens,
            output_tokens=usage.output_tokens,
            cost_usd=model_cost_usd(turn.tier, usage.input_tokens, usage.output_tokens),
        )

    def _settle(self, turn: _Turn, span: Any, retries_failed_turn: bool) -> str | None:
        """Returns why the turn escalates, if it does. Raises its error when the caller can safely retry it."""
        if turn.error is None:
            if turn.run.escalated and not turn.run.cap_reason:
                self._record_flight(turn.activation.correlation_id, f"Harness:{turn.activation.agent_name}",
                                    "MAX_TURNS_ESCALATE", "Deterministic harness escalation (AgentDidNotEmit) -> "
                                    + turn.activation.agent["escalatesToRole"])
                return "AgentDidNotEmit"
            return "AgentEscalated" if turn.run.escalated else None
        activation = turn.activation
        _log.error("Agent %s (%s) failed on %s [corr=%s]: %s", activation.agent_name, turn.tier.deployment,
                   activation.msg_type, activation.correlation_id, summarize_error(turn.error))
        if (retries_failed_turn and not turn.use.emitted and not turn.use.calls
                and is_transient_model_failure(turn.error)):
            mark_agent_turn(turn.error)
            raise turn.error
        self._telemetry.record_error(span, turn.error)
        if turn.use.emitted:
            return None
        return record_error_escalation(self._record_flight, activation.correlation_id, activation.agent, turn.error)
