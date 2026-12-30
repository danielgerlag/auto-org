"""Registers `provider = "deepagents"`. Kept apart from `deepagents_driver`, which imports the optional packages."""
from __future__ import annotations

from autoorg_core.bindings import OrgBindingsConfig

from .model_drivers import AgentHarnessRequest, AgentHarnessResult, ModelDriver, register_model_driver


class DeepAgentsModelDriver(ModelDriver):
    """Runs the whole agent in LangChain Deep Agents, on the model of the tier's `backend_provider`."""

    name = "deepagents"

    def __init__(self, bindings: OrgBindingsConfig):
        pass

    def run_agent(self, request: AgentHarnessRequest) -> AgentHarnessResult:
        from .deepagents_driver import run_deep_agent

        escalated, reason, _turns, text = run_deep_agent(
            agent_name=request.agent_name,
            tier=request.tier,
            drivers=request.drivers,
            instructions=request.instructions,
            prior_history=request.history,
            user_prompt=request.user_content,
            tool_schemas=request.tools,
            tool_handlers=request.tool_handlers,
            max_turns=request.max_turns,
            max_tokens=request.max_tokens,
            compaction_policy=request.compaction,
            summarizer_tier=request.summarizer_tier,
            sandbox=request.sandbox,
            on_tool_call=request.on_tool_call,
            on_tool_error=request.on_tool_error,
            on_usage=request.on_usage,
        )
        return AgentHarnessResult(text, (reason or "DeepAgent escalated") if escalated else None)


register_model_driver(DeepAgentsModelDriver.name, DeepAgentsModelDriver)
