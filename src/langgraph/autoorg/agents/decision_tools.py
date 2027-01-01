"""Pure `decide_<Decision>` tools, which let an agent try a decision table without side effects."""
from __future__ import annotations

from collections.abc import Callable
from functools import partial
from typing import Any

from autoorg_core.kernel import eval_decision
from autoorg_core.value_types import to_json_value

from .activation import AgentActivation
from .tool import AgentTool, AgentToolContext
from .tool_arguments import coerce_arguments, json_type, object_schema


class DecisionTools:
    def __init__(self, record_flight: Callable[..., None]):
        self._record_flight = record_flight

    def build(self, turn: AgentToolContext) -> list[AgentTool]:
        activation = turn.activation
        tools = []
        for name in activation.agent.get("decisions", []):
            decision = activation.binding.decisions[name]
            tools.append(AgentTool(
                name=f"decide_{name}",
                description=f"Evaluate pure decision table '{name}'.",
                parameters=object_schema(
                    {p["name"]: {"type": json_type(p["typeName"])} for p in decision["params"]},
                    [p["name"] for p in decision["params"]],
                ),
                handler=partial(self._decide, activation, decision),
            ))
        return tools

    def _decide(self, activation: AgentActivation, decision: dict[str, Any], args: dict[str, Any]) -> str:
        binding = activation.binding
        result = eval_decision(decision, coerce_arguments(args, decision["params"]), binding.decisions, binding.tunables)
        text = str(to_json_value(result)) if isinstance(result, set) else str(result)
        self._record_flight(activation.correlation_id, f"Agent:{activation.agent_name}", "AGENT_DECIDE_SIM",
                            f"{decision['name']} => {text}")
        return text
