from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, nullcontext
import threading
from types import SimpleNamespace

import pytest

from autoorg import AgentTurnResult
from autoorg.agents.emit_tools import EmitTools
from autoorg_core.thread_store import InMemoryThreadStore
from model_fakes import AgentTurns, foundry_drivers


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
        return AgentTurns(bundle, foundry_drivers(client), store=store, tools={"Probe": tool}, compactor=compact,
                          bindings={"threads": {"compaction": {"strategy": "sliding_window", "trigger_tokens": 1}}})
    first, second = runner(), runner()
    with ThreadPoolExecutor(2) as pool:
        futures = [pool.submit(instance.run, agent, {"key": "shared"}, corr=str(i))
                   for i, instance in enumerate((first, second))]
        for future in futures:
            future.result(timeout=10)
    assert model_inputs == [2, 3]
    assert len(InMemoryThreadStore.load(store, "Agent", "shared")) == 5
    assert {"load", "compact", "model", "tool", "save"} <= set(phases)
    fail = True
    assert first.run(agent, {"key": "shared"}, corr="fault") == AgentTurnResult([], "ModelError:RuntimeError")
    assert len(InMemoryThreadStore.load(store, "Agent", "shared")) == 5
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
        result = AgentTurns(bundle, foundry_drivers(client)).run(agent, {}, envelope_id=inbound)
        return result.emitted, result.escalation

    emitted, escalated = run("env-7")
    assert not escalated
    assert [e["payload"] for e in emitted] == [{"n": 1, "score": 2.5}, {"n": 2, "score": 0.5}]
    assert [e["envelope_id"] for e in emitted] == [EmitTools.envelope_id("Agent", "env-7", i) for i in (1, 2)]
    assert EmitTools.envelope_id("Agent", "env-7", 1) == "agt_" + __import__("hashlib").sha256(
        b"".join(len(p).to_bytes(4, "big") + p for p in (b"autoorg.agent_emit.v1", b"Agent", b"env-7", b"1"))
    ).hexdigest()[:32]
    assert all(f.startswith("ERROR:") for f in tool_feedback[:2]) and tool_feedback[5].startswith("Queued")
    assert "unknown tool" in tool_feedback[0] and "not valid JSON" in tool_feedback[1]
    assert tool_feedback[2:5] == ["Rejected: Note.score is declared Float: Missing required field.",
                                  "Rejected: Note.n is declared Int: Invalid field value.",
                                  "Rejected: Note.score is declared Float: Invalid field value."]

    tool_feedback.clear()
    redelivered, _ = run("env-7")
    assert [e["envelope_id"] for e in redelivered] == [e["envelope_id"] for e in emitted]
    no_inbound, _ = run(None)
    assert len({e["envelope_id"] for e in no_inbound}) == 2
    assert not any(e["envelope_id"].endswith("_1") for e in no_inbound)


def _pinning_run(script, pin=True):
    feedback = []

    def create(**kwargs):
        last = kwargs["messages"][-1]
        if last["role"] == "tool":
            feedback.append(last["content"])
        calls = next(steps, [])
        message = SimpleNamespace(content="", tool_calls=[
            SimpleNamespace(id=f"c{i}", function=SimpleNamespace(name=n, arguments=a)) for i, (n, a) in enumerate(calls)])
        return SimpleNamespace(choices=[SimpleNamespace(message=message)], usage=None)

    steps = iter(script)
    agent = {"name": "Agent", "modelTier": "tier", "maxTurns": 10, "directive": "test",
             "emits": [{"msgType": "Result", "targets": ["Sink"]}], "tools": [], "escalatesToRole": "Reviewer"}
    bundle = {"ir": {"agents": [agent], "decisions": [], "memories": [], "memoryGroups": [], "tools": [],
                     "messages": [{"name": "Result", "fields": [{"name": "id", "typeName": "Id"},
                                                                {"name": "ref", "typeName": "Id"},
                                                                {"name": "note", "typeName": "Str"}]}]}}
    client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=create)))
    turns = AgentTurns(bundle, foundry_drivers(client), pin=pin)
    result = turns.run(agent, {"id": "k", "note": "in"}, msg="Job", envelope_id="env-1")
    return result.emitted, result.escalation, feedback, turns.flights


def test_agent_emit_rejects_a_mismatched_correlation_key_and_does_not_enqueue():
    emitted, escalated, feedback, flights = _pinning_run(
        [[("emit_Result_to_Sink", '{"id": "other", "ref": "r", "note": "x"}')]])
    assert emitted == [] and escalated
    assert feedback == ["Rejected: field 'id' is pinned to the inbound correlation key 'k' (got 'other'). Re-emit with id='k'."]
    assert [f[2] for f in flights].count("AGENT_EMIT_REJECTED") == 1 and "AGENT_EMIT" not in [f[2] for f in flights]


def test_agent_emit_fills_an_omitted_correlation_key_and_leaves_other_fields_free():
    emitted, escalated, feedback, _ = _pinning_run([
        [("emit_Result_to_Sink", '{"id": "other", "ref": "r", "note": "x"}')],
        [("emit_Result_to_Sink", '{"ref": "free", "note": "x"}')],
    ])
    assert not escalated and feedback[0].startswith("Rejected:") and feedback[1].startswith("Queued")
    assert [e["payload"] for e in emitted] == [{"id": "k", "ref": "free", "note": "x"}]


def test_agent_emit_pinning_opt_out_restores_free_choice():
    emitted, escalated, _, flights = _pinning_run(
        [[("emit_Result_to_Sink", '{"id": "other", "ref": "r", "note": "x"}')]], pin=False)
    assert not escalated and [e["payload"]["id"] for e in emitted] == ["other"]
    assert "AGENT_EMIT_REJECTED" not in [f[2] for f in flights]


def test_a_sandbox_that_cannot_be_acquired_does_not_stay_in_use():
    active = []

    def acquire(owner, key, *_):
        assert active == [(owner, key)]
        raise RuntimeError("no capacity")

    sandboxes = SimpleNamespace(
        held_locks=frozenset(), holding_locks=lambda _: nullcontext(), lock_workspace=lambda *_: nullcontext(), acquire=acquire, begin_turn=lambda *claim: active.append(claim), end_turn=lambda *claim, **_: active.remove(claim))
    agent = {"name": "Agent", "modelTier": "tier", "maxTurns": 1, "directive": "test", "emits": [], "escalatesToRole": "Reviewer"}
    turns = AgentTurns({"ir": {}}, foundry_drivers(None), sandboxes=sandboxes, bindings={
        "agents": {"Agent": {"sandbox_profile": "small"}}, "sandboxes": {"profiles": {"small": {}}}})
    with pytest.raises(RuntimeError, match="no capacity"):
        turns.run(agent, {}, envelope_id="env-1")
    assert active == []
