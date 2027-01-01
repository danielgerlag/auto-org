"""The external tools an agent is bound to, limited to its allowed operations."""
from __future__ import annotations

from collections.abc import Callable, Mapping
from functools import partial
import json
import time
from typing import Any

from autoorg_core.budget import ToolBudgetExceededError
from autoorg_core.file_store import contains_file_type
from autoorg_core.sandbox import push_caller_sandbox
from autoorg_core.value_types import coerce_return_value

from ..budget_gate import BudgetGate, ToolAdapter
from ..correlation_files import CorrelationFiles
from .tool import AgentTool, AgentToolContext
from .tool_arguments import coerce_arguments, declared_schema


class ExternalTools:
    def __init__(
        self, adapters: Mapping[str, ToolAdapter], budget: BudgetGate, files: CorrelationFiles, record_flight: Callable[..., None],
    ):
        self._adapters = adapters
        self._budget = budget
        self._files = files
        self._record_flight = record_flight

    def build(self, turn: AgentToolContext) -> list[AgentTool]:
        activation = turn.activation
        tools = []
        for bound in activation.agent.get("tools", []):
            tool_name = bound["toolName"]
            if tool_name in activation.binding.denied_tools:
                raise PermissionError(f"Policy firewall denies agent '{activation.agent_name}' binding tool '{tool_name}'")
            for op in activation.binding.tools[tool_name]["opDecls"]:
                if bound.get("allowedOps") and op["name"] not in bound["allowedOps"]:
                    continue
                tools.append(AgentTool(
                    name=f"{tool_name.replace('.', '_')}_{op['name']}",
                    description=f"Invoke '{tool_name}.{op['name']}' -> {op['returnType']}.",
                    parameters=declared_schema(op["params"]),
                    handler=partial(self._invoke, turn, tool_name, op),
                ))
        return tools

    def _invoke(self, turn: AgentToolContext, tool_name: str, op: dict[str, Any], args: dict[str, Any]) -> str:
        activation = turn.activation
        corr_id = activation.correlation_id
        args = dict(args)
        for param in op["params"]:
            if contains_file_type(param["typeName"]):
                resolved, error = self._files.resolve_argument(corr_id, param["name"], param["typeName"], args.get(param["name"]))
                if error is not None:
                    return error
                args[param["name"]] = resolved
        coerced = coerce_arguments(args, op["params"])
        ctx = {
            "correlation_id": corr_id,
            "caller_principal": activation.agent_name,
            "idempotency_key": None,
            "caller_key": activation.thread_key,
        }
        adapter = self._adapters[tool_name]
        started = time.monotonic()
        try:
            with push_caller_sandbox(turn.use.caller_sandbox), turn.use.holding_locks():
                result, cost = self._budget.invoke_tool(adapter, tool_name, op["name"], ctx, coerced)
        except ToolBudgetExceededError as exc:
            turn.use.budget_breach_recorded = True
            return f"BUDGET_EXCEEDED: {exc}"
        latency_ms = int((time.monotonic() - started) * 1000)
        returns_file = contains_file_type(op["returnType"])
        if returns_file:
            result = coerce_return_value(f"{tool_name}.{op['name']}", op["returnType"], result)
            self._files.register_returned(corr_id, op["returnType"], result)
        self._record_flight(corr_id, f"Tool:{tool_name}.{op['name']}", "AGENT_TOOL_CALL", f"caller={activation.agent_name}",
                            latency_ms=latency_ms, cost_usd=cost)
        return json.dumps(result) if returns_file and result is not None else str(result)
