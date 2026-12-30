import json
from pathlib import Path
from types import SimpleNamespace

import httpx
from openai import OpenAI
import pytest

from autoorg import ModelDrivers
from autoorg.agent_runner import LangGraphAgentRunner
from autoorg.foundry_drivers import FoundryModelDriver
from autoorg.github_copilot_drivers import (
    GitHubCopilotModelDriver,
    GitHubCopilotSettings,
    create_github_copilot_openai_client,
    resolve_github_copilot_settings,
    validate_github_copilot_bindings,
)
from autoorg_core.bindings import OrgBindingsValidationError
from autoorg_core.budget import CorrelationBudgetTracker
from autoorg_core.memory_backends import ScopedMemoryBroker
from autoorg_core.thread_store import InMemoryThreadStore


def _client(monkeypatch, handler):
    monkeypatch.setattr(
        "autoorg.github_copilot_drivers.OpenAI",
        lambda **kw: OpenAI(**kw, http_client=httpx.Client(transport=httpx.MockTransport(handler)), max_retries=0),
    )
    return create_github_copilot_openai_client(GitHubCopilotSettings(api_key="test-copilot-token"))


def _chat(tool=False):
    msg = {"role": "assistant", "content": "done"}
    if tool:
        msg["tool_calls"] = [{"id": "call_1", "type": "function",
                             "function": {"name": "Probe_apply", "arguments": "{}"}}]
    return {"id": "chat_1", "object": "chat.completion", "created": 1, "model": "test-model",
            "choices": [{"index": 0, "finish_reason": "tool_calls" if tool else "stop", "message": msg}],
            "usage": {"prompt_tokens": 10, "completion_tokens": 2, "total_tokens": 12}}


def _response(tool=False):
    output = [{"type": "function_call", "id": "fc_1", "call_id": "call_1",
               "name": "Probe_apply", "arguments": "{}", "status": "completed"}] if tool else [
        {"type": "message", "id": "msg_1", "role": "assistant", "status": "completed",
         "content": [{"type": "output_text", "text": "done", "annotations": []}]}]
    if tool:
        output.insert(0, {"type": "reasoning", "id": "rs_1", "summary": [], "encrypted_content": "opaque-test-state"})
    return {"id": "resp_1", "object": "response", "created_at": 1, "model": "test-model",
            "status": "completed", "output": output,
            "usage": {"input_tokens": 10, "output_tokens": 2, "total_tokens": 12}}


def _runner(client, protocol="chat_completions", max_tokens=100, bindings=None):
    agent = {"name": "Agent", "modelTier": "tier", "maxTurns": 3, "maxTokens": max_tokens,
             "directive": "test", "threadByField": "key", "emits": [],
             "tools": [{"toolName": "Probe"}], "escalatesToRole": "Reviewer"}
    bundle = {"ir": {"agents": [agent], "messages": [], "decisions": [], "memories": [], "memoryGroups": [],
                     "tools": [{"name": "Probe", "opDecls": [{"name": "apply", "params": [], "returnType": "Str"}]}]}}
    tools = []
    budgets = CorrelationBudgetTracker([], {})
    store = InMemoryThreadStore()
    copilot, foundry = GitHubCopilotModelDriver({}), FoundryModelDriver({})
    copilot.client = copilot.turn_client = client
    runner = LangGraphAgentRunner(
        bundle, ModelDrivers([copilot, foundry]), {"tier": {"provider": " github_copilot ", "deployment": "test-model",
                               "protocol": protocol, "reasoning_effort": "medium"}},
        ScopedMemoryBroker(bundle), store,
        {"Probe": lambda *args: tools.append(args) or "ok"}, None, lambda *args, **fields: None,
        budgets=budgets, bindings=bindings,
    )
    return runner, agent, tools, budgets, store


@pytest.mark.parametrize("protocol", ["chat_completions", "responses"])
@pytest.mark.parametrize("max_tokens", [100, 10])
def test_native_http_tool_calls_remain_in_langgraph(monkeypatch, protocol, max_tokens):
    requests = []

    def handle(request):
        requests.append(json.loads(request.content))
        assert str(request.url) == f"https://api.githubcopilot.com/{'responses' if protocol == 'responses' else 'chat/completions'}"
        assert request.headers["authorization"] == "Bearer test-copilot-token"
        assert request.headers["copilot-integration-id"] == "copilot-developer-cli"
        assert request.headers["x-initiator"] == "agent"
        payload = _response(len(requests) == 1) if protocol == "responses" else _chat(len(requests) == 1)
        return httpx.Response(200, json=payload)

    with _client(monkeypatch, handle) as client:
        runner, agent, tools, budgets, store = _runner(client, protocol, max_tokens)
        emitted, escalated = runner.run_agent("corr", "Caller", agent, "Start", {"key": "thread"})
    assert emitted == []
    assert bool(escalated) == (max_tokens == 10)
    assert len(tools) == (0 if escalated else 1)
    assert budgets.get_snapshot("corr").total_tokens == (12 if escalated else 24)
    assert requests[0]["model"] == "test-model"
    if protocol == "responses":
        assert requests[0]["tools"][0]["name"] == "Probe_apply"
        assert requests[0]["reasoning"] == {"effort": "medium"}
        assert requests[0]["store"] is False
        assert requests[0]["include"] == ["reasoning.encrypted_content"]
        if not escalated:
            assert requests[1]["input"][-1] == {"type": "function_call_output", "call_id": "call_1", "output": "ok"}
            assert requests[1]["input"][1] == {
                "type": "reasoning", "id": "rs_1", "summary": [], "encrypted_content": "opaque-test-state",
            }
    else:
        assert requests[0]["tools"][0]["function"]["name"] == "Probe_apply"
        assert requests[0]["reasoning_effort"] == "medium"
        if not escalated:
            assert requests[1]["messages"][-1]["role"] == "tool"
    if not escalated:
        assert store.load("Agent", "thread")[-1]["content"] == "done"


def test_responses_preserves_runtime_thread_summary_policy(monkeypatch):
    requests = []

    def handle(request):
        requests.append(json.loads(request.content))
        return httpx.Response(200, json=_response(len(requests) == 1))

    with _client(monkeypatch, handle) as client:
        runner, agent, _, _, _ = _runner(client, "responses")
        for corr in ("first", "next"):
            runner.run_agent(corr, "Caller", agent, "Start", {"key": "thread"})
    assert len(requests) == 3
    assert [item["role"] for item in requests[2]["input"]] == ["user", "assistant", "user"]
    assert requests[2]["input"][1]["content"] == "done"
    assert "previous_response_id" not in requests[2]


def test_authentication_errors_escalate_without_fallback(monkeypatch):
    with _client(monkeypatch, lambda req: httpx.Response(401, json={"error": {"message": "unauthorized"}})) as client:
        runner, agent, tools, _, _ = _runner(client)
        assert runner.run_agent("corr", "Caller", agent, "Start", {}) == ([], "ModelError:AuthenticationError")
        assert tools == []


@pytest.mark.parametrize("protocol", ["chat_completions", "responses"])
def test_independent_copilot_summarizer_tier(monkeypatch, protocol):
    requests = []

    def handle(request):
        requests.append(json.loads(request.content))
        return httpx.Response(200, json=_response() if protocol == "responses" else _chat())

    with _client(monkeypatch, handle) as client:
        bindings = {"threads": {"compaction": {"strategy": "summarize", "trigger_tokens": 1,
                                              "keep_last_turns": 1, "summarizer_tier": "summary"}}}
        runner, agent, _, _, store = _runner(client, bindings=bindings)
        runner._model_tiers["tier"]["provider"] = "foundry"
        runner._model_tiers["summary"] = {"provider": "github_copilot", "protocol": protocol, "deployment": "summary-model"}
        runner._drivers["foundry"].turn_client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(
            create=lambda **kw: SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(content="answer", tool_calls=[]))]))))
        store.save("Agent", "thread", [
            {"role": "user", "content": "first " + protocol}, {"role": "assistant", "content": "one"},
            {"role": "user", "content": "second"}, {"role": "assistant", "content": "two"},
        ])
        runner.run_agent("corr", "Caller", agent, "Start", {"key": "thread"})
    assert requests
    assert all(request["model"] == "summary-model" for request in requests)
    assert store.load("Agent", "thread")[-1]["content"] == "answer"


def test_settings_validation_and_harness_separation(monkeypatch):
    monkeypatch.setenv("GITHUB_COPILOT_TOKEN", "test-token")
    b = {"models": {"tiers": {"t": {"provider": "deepagents", "backend_provider": "github_copilot", "deployment": "model"}}}}
    assert validate_github_copilot_bindings(b)
    b["models"]["tiers"]["t"]["allow_builtin_tools"] = []
    assert validate_github_copilot_bindings(b)
    assert resolve_github_copilot_settings(b).api_key == "test-token"
    assert not validate_github_copilot_bindings({"models": {"tiers": {"t": {"provider": "copilot_sdk"}}}})
    for update in ({"protocol": "converse"}, {"deployment": ""}, {"allow_builtin_tools": []}, {"system_message_mode": "replace"}):
        invalid = {"models": {"tiers": {"t": {"provider": "github_copilot", "deployment": "model", **update}}}}
        with pytest.raises(OrgBindingsValidationError):
            validate_github_copilot_bindings(invalid)
    with pytest.raises(OrgBindingsValidationError, match="decision tier"):
        validate_github_copilot_bindings({"judges": {"decision_tiers": {"t": {"provider": "github_copilot"}}}})
    with pytest.raises(OrgBindingsValidationError, match="endpoint"):
        validate_github_copilot_bindings({**b, "github_copilot": {"endpoint": "not-a-url"}})
    monkeypatch.delenv("GITHUB_COPILOT_TOKEN")
    with pytest.raises(OrgBindingsValidationError, match="bearer token"):
        validate_github_copilot_bindings({**b, "github_copilot": {"api_key": "${MISSING}"}})


@pytest.mark.parametrize("protocol", ["chat_completions", "responses"])
def test_deepagents_uses_model_client_not_copilot_harness(monkeypatch, protocol):
    from autoorg.deepagents_driver import build_deepagents_model
    from langchain_openai import ChatOpenAI

    def handle(request):
        assert request.headers["authorization"] == "Bearer test-token"
        assert request.headers["x-initiator"] == "agent"
        assert json.loads(request.content)["model"] == "test-model"
        return httpx.Response(200, json=_response(True) if protocol == "responses" else _chat(True))

    transport = httpx.Client(transport=httpx.MockTransport(handle))
    monkeypatch.setattr("langchain_openai.ChatOpenAI", lambda **kw: ChatOpenAI(**kw, http_client=transport, max_retries=0))
    model = build_deepagents_model(
        {"provider": "deepagents", "backend_provider": "github_copilot", "deployment": "test-model", "protocol": protocol},
        ModelDrivers([GitHubCopilotModelDriver({"github_copilot": {"api_key": "test-token"}})]),
    )
    with transport:
        reply = model.bind_tools([{"name": "Probe_apply", "description": "test",
                                   "parameters": {"type": "object", "properties": {}}}]).invoke("test")
    assert reply.tool_calls[0]["name"] == "Probe_apply"
    assert reply.tool_calls[0]["args"] == {}


def test_engine_wires_direct_provider_without_foundry(tmp_path, monkeypatch):
    from autoorg import AutoOrgLangGraphEngine

    monkeypatch.delenv("FOUNDRY_ENDPOINT", raising=False)
    path = tmp_path / "bindings.toml"
    path.write_text('[github_copilot]\napi_key="test-token"\n[models.tiers.support-llm]\nprovider="github_copilot"\ndeployment="test-model"\n')
    bundle_path = Path(__file__).parents[3] / "examples/SimpleSupportDesk/langgraph/desk.orgir.json"
    bundle = json.loads(bundle_path.read_text())
    with _client(monkeypatch, lambda req: httpx.Response(200, json=_chat())) as client:
        monkeypatch.setattr("autoorg.github_copilot_drivers.create_github_copilot_openai_client", lambda settings: client)
        with AutoOrgLangGraphEngine(bundle, path) as engine:
            assert not engine.model_drivers["foundry"].ready
            assert engine.model_drivers["github_copilot"].client is client
