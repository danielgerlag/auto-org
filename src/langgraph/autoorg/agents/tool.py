"""What the tool families share: a tool, and the turn they build it for."""
from __future__ import annotations

from collections.abc import Callable
from contextlib import AbstractContextManager, nullcontext
from dataclasses import dataclass
import itertools
from typing import Any

from autoorg_core.sandbox import ActiveCallerSandbox

from .activation import AgentActivation


@dataclass(frozen=True)
class AgentTool:
    name: str
    description: str
    parameters: dict[str, Any]
    handler: Callable[[dict[str, Any]], str]

    @property
    def schema(self) -> dict[str, Any]:
        return {"name": self.name, "description": self.description, "parameters": self.parameters}


class AgentToolUse:
    """What an agent's tools did during one turn, and the sandbox they run in once it is bound."""

    def __init__(self) -> None:
        self.calls: list[str] = []
        self.emitted: list[dict[str, Any]] = []
        self.budget_breach_recorded = False
        self.caller_sandbox: ActiveCallerSandbox | None = None
        self.holding_locks: Callable[[], AbstractContextManager[None]] = nullcontext
        """Entered by each call of an external tool, so its sandbox doesn't wait for a lock this turn holds. A harness can
        call tools from its own threads, which can't tell."""
        self._emit_ordinals = itertools.count(1)

    def next_emit_ordinal(self) -> int:
        return next(self._emit_ordinals)


@dataclass(frozen=True)
class AgentToolContext:
    """What a tool family needs to build one turn's tools."""
    activation: AgentActivation
    use: AgentToolUse
