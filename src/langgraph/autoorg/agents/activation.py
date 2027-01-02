"""What an agent turn is given, and what it returns."""
from __future__ import annotations

from collections.abc import Callable, Iterable, Mapping
from dataclasses import dataclass, field
from typing import Any

from autoorg_core.ingress_inbox import InboxOutcome, agent_thread_key

_DEFAULT_MAX_TOKENS = 250_000

Declarations = Mapping[str, dict[str, Any]]


@dataclass(frozen=True)
class AgentBinding:
    """An agent with the declarations of the bundle that published it.

    A turn can span a hot swap, so it reads these instead of the engine's current bundle."""
    agent: dict[str, Any]
    law_sha256: str | None
    messages: Declarations
    decisions: Declarations
    tools: Declarations
    skills: Declarations
    memories: Declarations
    memory_groups: Declarations
    denied_tools: frozenset[str]
    tunables: dict[str, float] | None
    enums: Mapping[str, list[str]] = field(default_factory=dict)

    @classmethod
    def bind(cls, agent: dict[str, Any], bundle: dict[str, Any], tunables: dict[str, float] | None = None) -> AgentBinding:
        ir = bundle["ir"]
        return cls(
            agent=agent,
            law_sha256=bundle.get("lawSha256"),
            messages=_by_name(ir.get("messages")),
            decisions=_by_name(ir.get("decisions")),
            tools=_by_name(ir.get("tools")),
            skills=_by_name(ir.get("skills")),
            memories=_by_name(ir.get("memories")),
            memory_groups=_by_name(ir.get("memoryGroups")),
            denied_tools=frozenset(
                rule["toolName"]
                for policy in ir.get("policies") or []
                for rule in policy.get("rules", [])
                if rule.get("$type") == "deny_agent_tool"
            ),
            tunables=tunables or None,
            enums={e["name"]: list(e.get("values") or []) for e in ir.get("enums") or []},
        )

    @classmethod
    def bind_all(cls, bundle: dict[str, Any], tunables: dict[str, float] | None = None) -> dict[str, AgentBinding]:
        return {agent["name"]: cls.bind(agent, bundle, tunables) for agent in bundle["ir"].get("agents") or []}


@dataclass(frozen=True)
class AgentActivation:
    """One message delivered to one agent: everything a turn is given.

    `envelope_id` makes the ids of the agent's own messages repeatable, so a redelivered message sends the same ids and
    receivers ignore them. Without one, the turn is neither deduplicated nor replayed."""
    binding: AgentBinding
    correlation_id: str
    envelope_id: str | None
    sender: str
    msg_type: str
    payload: dict[str, Any]
    on_emit: Callable[[dict[str, Any]], None] | None = None

    @property
    def agent(self) -> dict[str, Any]:
        return self.binding.agent

    @property
    def agent_name(self) -> str:
        return self.agent["name"]

    @property
    def thread_key(self) -> str | None:
        """The conversation this activation continues, or None for an agent without `agent Name[field]`."""
        return agent_thread_key(self.agent.get("threadByField"), self.payload, self.correlation_id, str)

    @property
    def max_turns(self) -> int:
        return int(self.agent["maxTurns"])

    @property
    def max_tokens(self) -> int:
        return int(self.agent.get("maxTokens") or _DEFAULT_MAX_TOKENS)


@dataclass(frozen=True)
class AgentTurnResult:
    """The messages to deliver after a turn, and why the turn escalated, if it did."""
    emitted: list[dict[str, Any]] = field(default_factory=list)
    escalation: str | None = None
    outcome: str = InboxOutcome.AGENT_COMPLETED


def _by_name(declarations: Iterable[dict[str, Any]] | None) -> Declarations:
    return {declaration["name"]: declaration for declaration in declarations or []}
