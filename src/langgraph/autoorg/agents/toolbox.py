"""Builds an agent's capability-jailed tools. An agent can only do what a tool built here lets it do."""
from __future__ import annotations

from collections.abc import Callable, Mapping

from autoorg_core.memory_backends import ScopedMemoryBroker
from autoorg_core.sandbox import ActiveCallerSandbox

from ..budget_gate import BudgetGate, ToolAdapter
from ..correlation_files import CorrelationFiles
from .decision_tools import DecisionTools
from .emit_tools import EmitTools
from .external_tools import ExternalTools
from .file_tools import FileTools
from .memory_tools import PrivateMemoryTools, SharedMemoryTools
from .sandbox_tools import build_sandbox_tools
from .tool import AgentTool, AgentToolContext


class AgentToolbox:
    def __init__(
        self,
        adapters: Mapping[str, ToolAdapter],
        memory: ScopedMemoryBroker,
        files: CorrelationFiles,
        budget: BudgetGate,
        record_flight: Callable[..., None],
        *,
        pin_correlation_keys: bool = True,
    ):
        self._families = (
            EmitTools(files, record_flight, pin_correlation_keys),
            DecisionTools(record_flight),
            PrivateMemoryTools(memory, record_flight),
            SharedMemoryTools(memory, record_flight),
            ExternalTools(adapters, budget, files, record_flight),
            FileTools(budget, files, record_flight),
        )

    def build(self, turn: AgentToolContext) -> list[AgentTool]:
        return [tool for family in self._families for tool in family.build(turn)]

    @staticmethod
    def build_sandbox_tools(bound: ActiveCallerSandbox) -> list[AgentTool]:
        """The `sandbox_*` tools for a sandbox bound to this turn."""
        return build_sandbox_tools(bound.sandbox)
