from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import threading
from types import SimpleNamespace

import pytest

from autoorg.foundry_drivers import LangGraphFoundryAgentRunner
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
        return LangGraphFoundryAgentRunner(bundle, client, {"tier": {"deployment": "fake"}},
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
