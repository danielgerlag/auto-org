from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import threading
from types import SimpleNamespace

import pytest

from autoorg.agent_runner import LangGraphAgentRunner
from autoorg_core.memory_backends import ScopedMemoryBroker
from autoorg_core.thread_store import InMemoryThreadStore


def test_thread_context_covers_fresh_load_compaction_model_tools_and_save():
    local = threading.local()
    phases = []
    gate = threading.Lock()
    class Store(InMemoryThreadStore):
        @contextmanager
        def acquire_distributed_lock(self, agent_name, key):
            with gate:
                local.held = True
                try:
                    yield
                finally:
                    local.held = False
        def load(self, *args):
            assert local.held
            phases.append("load")
            return super().load(*args)
        def save(self, *args):
            assert local.held
            phases.append("save")
            return super().save(*args)
    store = Store()
    InMemoryThreadStore.save(store, "Agent", "shared", [{"role": "user", "content": "seed"}])
    model_inputs = []
    fail = False
    def create(**kwargs):
        assert local.held
        phases.append("model")
        if fail:
            raise RuntimeError("model fault")
        messages = kwargs["messages"]
        if messages[-1]["role"] == "tool":
            message = SimpleNamespace(content="done", tool_calls=[])
        else:
            model_inputs.append(sum(m["role"] == "user" for m in messages))
            message = SimpleNamespace(content="", tool_calls=[
                SimpleNamespace(id="call", function=SimpleNamespace(name="Probe_apply", arguments="{}"))])
        return SimpleNamespace(choices=[SimpleNamespace(message=message)], usage=None)
    def tool(*args):
        assert local.held
        phases.append("tool")
        return "ok"
    def compact(agent, messages, policy):
        assert local.held
        phases.append("compact")
        return messages
    agent = {"name": "Agent", "modelTier": "tier", "maxTurns": 3, "directive": "test",
             "threadByField": "key", "emits": [], "tools": [{"toolName": "Probe"}],
             "escalatesToRole": "Reviewer"}
    bundle = {"ir": {"agents": [agent], "messages": [], "decisions": [], "memories": [], "memoryGroups": [],
                     "tools": [{"name": "Probe", "opDecls": [{"name": "apply", "params": [], "returnType": "Str"}]}]}}
    client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=create)))
    def runner():
        return LangGraphAgentRunner(bundle, client, {"tier": {"deployment": "fake"}},
            ScopedMemoryBroker(bundle), store, {"Probe": tool}, None, lambda *args: None,
            bindings={"threads": {"compaction": {"strategy": "sliding_window", "trigger_tokens": 1}}},
            custom_compactor=compact)
    first, second = runner(), runner()
    with ThreadPoolExecutor(2) as pool:
        futures = [pool.submit(instance.run_agent, str(i), "Caller", agent, "Start", {"key": "shared"})
                   for i, instance in enumerate((first, second))]
        for future in futures:
            future.result(timeout=10)
    assert model_inputs == [2, 3]
    assert len(InMemoryThreadStore.load(store, "Agent", "shared")) == 5
    assert {"load", "compact", "model", "tool", "save"} <= set(phases)
    fail = True
    with pytest.raises(RuntimeError, match="model fault"):
        first.run_agent("fault", "Caller", agent, "Start", {"key": "shared"})
    assert gate.acquire(timeout=1)
    gate.release()


def test_bad_tool_calls_return_errors_and_emit_ids_derive_from_inbound_envelope():
    script = [
        [("ghost_tool", "{}")],
        [("emit_Note_to_Sink", "{not json")],
        [("emit_Note_to_Sink", '{"n": 1}')],
        [("emit_Note_to_Sink", '{"n": "x", "score": 1.0}')],
        [("emit_Note_to_Sink", '{"n": 1, "score": "NaN"}')],
        [("emit_Note_to_Sink", '{"n": 1, "score": 2.5}'), ("emit_Note_to_Sink", '{"n": 2, "score": 0.5}')],
    ]
    tool_feedback = []

    def make_create():
        steps = iter(script)

        def create(**kwargs):
            last = kwargs["messages"][-1]
            if last["role"] == "tool":
                tool_feedback.append(last["content"])
            calls = next(steps, [])
            message = SimpleNamespace(content="", tool_calls=[
                SimpleNamespace(id=f"c{i}", function=SimpleNamespace(name=n, arguments=a)) for i, (n, a) in enumerate(calls)])
            return SimpleNamespace(choices=[SimpleNamespace(message=message)], usage=None)
        return create

    agent = {"name": "Agent", "modelTier": "tier", "maxTurns": 10, "directive": "test",
             "emits": [{"msgType": "Note", "targets": ["Sink"]}], "tools": [], "escalatesToRole": "Reviewer"}
    bundle = {"ir": {"agents": [agent], "decisions": [], "memories": [], "memoryGroups": [], "tools": [],
                     "messages": [{"name": "Note", "fields": [{"name": "n", "typeName": "Int"}, {"name": "score", "typeName": "Float"}]}]}}

    def run(inbound):
        client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=make_create())))
        runner = LangGraphAgentRunner(bundle, client, {"tier": {"deployment": "fake"}},
                                      ScopedMemoryBroker(bundle), InMemoryThreadStore(), {}, None, lambda *args: None)
        return runner.run_agent("corr", "Caller", agent, "Start", {}, inbound_envelope_id=inbound)

    emitted, escalated = run("env-7")
    assert not escalated
    assert [e["payload"] for e in emitted] == [{"n": 1, "score": 2.5}, {"n": 2, "score": 0.5}]
    from autoorg.agent_runner import agent_emit_envelope_id
    assert [e["envelope_id"] for e in emitted] == [agent_emit_envelope_id("Agent", "env-7", i) for i in (1, 2)]
    assert agent_emit_envelope_id("Agent", "env-7", 1) == "agt_" + __import__("hashlib").sha256(
        b"".join(len(p).to_bytes(4, "big") + p for p in (b"autoorg.agent_emit.v1", b"Agent", b"env-7", b"1"))
    ).hexdigest()[:32]
    assert all(f.startswith("ERROR:") for f in tool_feedback[:5]) and tool_feedback[5].startswith("Queued")
    assert "unknown tool" in tool_feedback[0] and "not valid JSON" in tool_feedback[1]
    assert "missing required" in tool_feedback[2] and "Non-finite" in tool_feedback[4]

    tool_feedback.clear()
    redelivered, _ = run("env-7")
    assert [e["envelope_id"] for e in redelivered] == [e["envelope_id"] for e in emitted]
    no_inbound, _ = run(None)
    assert len({e["envelope_id"] for e in no_inbound}) == 2
    assert not any(e["envelope_id"].endswith("_1") for e in no_inbound)
