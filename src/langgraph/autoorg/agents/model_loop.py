"""The LangGraph `StateGraph` that alternates between an agent's model and its tools."""
from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass
from functools import partial
import logging
from typing import Any, TypedDict

from autoorg_core.bindings import ModelTierEntry
from langgraph.graph import END, START, StateGraph

from ..model_drivers import ModelDriver, ModelTurnRequest
from .activation import AgentActivation
from .model_caller import ModelCaller
from .thread_compaction import ThreadCompaction
from .tool import AgentTool, AgentToolUse
from .tool_arguments import RECOVERABLE_TOOL_ERRORS, ToolCallError, parse_arguments

_log = logging.getLogger(__name__)


@dataclass(frozen=True)
class ModelRun:
    """How a model run ended: its last text, and whether it escalates. `cap_reason` is the limit or refusal that
    stopped it, and is empty when the agent just finished without emitting."""
    text: str = ""
    escalated: bool = False
    cap_reason: str = ""


class _State(TypedDict):
    messages: list[dict[str, Any]]
    turns_used: int
    tokens_used: int
    pending_tool_calls: list[dict[str, Any]]
    escalated: bool
    escalation_reason: str


class ModelLoop:
    """`agent` <-> `tools`, then `escalate` when the agent hits a ceiling or finishes without emitting."""

    def __init__(
        self,
        activation: AgentActivation,
        tier: ModelTierEntry,
        driver: ModelDriver,
        instructions: str,
        tools: list[AgentTool],
        use: AgentToolUse,
        models: ModelCaller,
        compaction: ThreadCompaction,
        record_usage: Callable[[int, int], None],
        record_flight: Callable[..., None],
    ):
        self._activation = activation
        self._tier = tier
        self._driver = driver
        self._instructions = instructions
        self._schemas = [tool.schema for tool in tools]
        self._handlers = {tool.name: tool.handler for tool in tools}
        self._use = use
        self._models = models
        self._compaction = compaction
        self._record_usage = record_usage
        self._record_flight = record_flight

    def run(self, messages: list[dict[str, Any]]) -> ModelRun:
        final = self._build_graph().invoke({
            "messages": messages,
            "turns_used": 0,
            "tokens_used": 0,
            "pending_tool_calls": [],
            "escalated": False,
            "escalation_reason": "",
        })
        answers = (m["content"] for m in reversed(final["messages"][len(messages):])
                   if m.get("role") == "assistant" and m.get("content"))
        return ModelRun(next(answers, ""), final["escalated"], final["escalation_reason"])

    def _build_graph(self) -> Any:
        graph = StateGraph(_State)
        graph.add_node("agent", self._call_model)
        graph.add_node("tools", self._call_tools)
        graph.add_node("escalate", self._escalate)
        graph.add_edge(START, "agent")
        graph.add_conditional_edges("agent", self._after_model, {"tools": "tools", "escalate": "escalate", "done": END})
        graph.add_conditional_edges("tools", self._after_tools, {"agent": "agent", "escalate": "escalate", "done": END})
        graph.add_edge("escalate", END)
        return graph.compile()

    def _call_model(self, state: _State) -> dict[str, Any]:
        max_turns, max_tokens = self._activation.max_turns, self._activation.max_tokens
        used = state["tokens_used"]
        if state["turns_used"] >= max_turns:
            return _stop(f"exceeded hard max_turns={max_turns}")
        if used >= max_tokens:
            return _stop(f"exceeded hard token budget={max_tokens} (used={used})")

        messages = list(state["messages"])
        if state["turns_used"] > 0:
            messages = self._compaction.compact(messages)
        turn_number = state["turns_used"] + 1
        instructions, schemas = self._steer(turn_number, used)
        turn = self._models.call(self._driver, self._tier.deployment, partial(self._driver.run_turn, ModelTurnRequest(
            tier=self._tier,
            agent_name=self._activation.agent_name,
            correlation_id=self._activation.correlation_id,
            instructions=instructions,
            messages=messages,
            tools=schemas,
            max_output_tokens=max(1, max_tokens - used),
        )))
        self._record_usage(turn.input_tokens, turn.output_tokens)
        used += turn.input_tokens + turn.output_tokens
        progress = {"turns_used": turn_number, "tokens_used": used}
        if turn.refusal is not None:
            return {**progress, **_stop(turn.refusal)}
        if used > max_tokens:
            return {**progress, **_stop(f"exceeded hard token budget={max_tokens} (used={used})")}
        return {**progress, "messages": state["messages"] + turn.messages, "pending_tool_calls": turn.tool_calls}

    def _steer(self, turn_number: int, tokens_used: int) -> tuple[str, list[dict[str, Any]]]:
        """The instructions and tools for this model call, which ask the agent to finish as it nears a ceiling."""
        max_turns, max_tokens = self._activation.max_turns, self._activation.max_tokens
        if max_turns >= 2 and turn_number == max_turns:
            terminal = [s for s in self._schemas if s["name"].startswith(("emit_", "escalate_"))]
            return (
                f"{self._instructions}\n\n"
                "[AutoOrg Harness] Final turn reached. Stop calling exploratory tools and emit your required output message now."
            ), terminal or self._schemas
        if (max_turns >= 3 and turn_number == max_turns - 1) or (max_tokens > 0 and tokens_used >= int(max_tokens * 0.80)):
            return (
                f"{self._instructions}\n\n"
                f"[AutoOrg Harness] Budget notice: {max_turns - turn_number} turn(s) remaining "
                f"({tokens_used}/{max_tokens} tokens used). Wrap up exploration and emit your output message soon."
            ), self._schemas
        return self._instructions, self._schemas

    def _call_tools(self, state: _State) -> dict[str, Any]:
        results = [
            {"role": "tool", "tool_call_id": call["id"], "content": self._call_tool(call)}
            for call in state["pending_tool_calls"]
        ]
        if state["turns_used"] >= self._activation.max_turns and not self._has_finished():
            return {"messages": state["messages"] + results, **_stop(f"exceeded hard max_turns={self._activation.max_turns}")}
        return {"messages": state["messages"] + results, "pending_tool_calls": []}

    def _call_tool(self, call: dict[str, Any]) -> str:
        try:
            handler = self._handlers.get(call["name"])
            if handler is None:
                raise ToolCallError(f"unknown tool '{call['name']}'")
            arguments = parse_arguments(call.get("arguments"))
            self._use.calls.append(call["name"])
            return self._compaction.truncate(handler(arguments))
        except RECOVERABLE_TOOL_ERRORS as exc:
            record_tool_error(self._activation, self._record_flight, call.get("name"), exc)
            return f"ERROR: tool call '{call.get('name')}' failed: {exc}"

    def _escalate(self, state: _State) -> dict[str, Any]:
        return {"escalated": True}

    def _after_model(self, state: _State) -> str:
        if state["escalated"]:
            return "escalate"
        if state["pending_tool_calls"]:
            return "tools"
        return "done" if self._has_finished() else "escalate"

    def _after_tools(self, state: _State) -> str:
        if state["turns_used"] < self._activation.max_turns:
            return "agent"
        return "escalate" if state["escalated"] else "done"

    def _has_finished(self) -> bool:
        return bool(self._use.emitted) or not self._activation.agent["emits"]


def _stop(reason: str) -> dict[str, Any]:
    return {"escalated": True, "escalation_reason": reason, "pending_tool_calls": []}


def record_tool_error(
    activation: AgentActivation, record_flight: Callable[..., None], tool_name: str | None, exc: Exception,
) -> None:
    _log.warning("Agent %s tool call %s failed: %s", activation.agent_name, tool_name, exc)
    record_flight(activation.correlation_id, f"Agent:{activation.agent_name}", "AGENT_TOOL_ERROR", f"{tool_name}: {exc}")


def record_harness_escalation(activation: AgentActivation, record_flight: Callable[..., None], reason: str) -> None:
    record_flight(activation.correlation_id, f"Harness:{activation.agent_name}", "MAX_TURNS_ESCALATE",
                  f"Deterministic harness escalation ({reason}) -> {activation.agent['escalatesToRole']}")
