"""A redelivered message gets what the agent already emitted for it: same envelope ids, no second model run."""
import json
import os
from pathlib import Path
import subprocess
import uuid

import pytest

from autoorg import AutoOrgLangGraphEngine
from autoorg.model_drivers import ModelDriver, ModelTurn
from autoorg_core.actor_store import InMemoryActorStateStore
from autoorg_core.backends import _THREAD_REGISTRY, register_thread_store
from autoorg_core.outbox_retry import OutboxRetryPolicy
from autoorg_core.thread_store import InMemoryThreadStore, JsonDirThreadStore

SOURCE = """
org AgentReplay version "1.0.0"
msg Ask(id: Id, body: Str)
msg Question(id: Id, body: Str)
msg Answer(id: Id, text: Str)
role Lead sla 1h timeout expire
actor Desk[id: Id] {
  state { asked: Int = 0 }
  on a: Ask from Client { asked = asked + 1 emit Question(a.id, a.body) -> Helper }
}
actor Inbox[id: Id] {
  state { answers: Int = 0 text: Str = "" }
  on a: Answer from Helper { answers = answers + 1 text = a.text }
}
agent Helper[id] {
  model "m" turns 3
  receives Question
  emits Answer -> Inbox
  escalates Lead
  "Answer."
}
"""
BUDGET = "budget Cap { max_tokens_per_correlation: 100 on_exceeded: escalate(Lead) }\nmsg Ask("


@pytest.fixture(scope="module")
def build(tmp_path_factory):
    root = Path(__file__).resolve().parents[3]

    def compile_source(source):
        folder = tmp_path_factory.mktemp("replay")
        path, output = folder / "replay.aorg", folder / "replay.orgir.json"
        path.write_text(source, encoding="utf-8")
        subprocess.run(["dotnet", "run", "--no-build", "--project", str(root / "src/core/AutoOrg.Cli"),
                        "--", "build", str(path), "-o", str(output)], check=True, timeout=90)
        return json.loads(output.read_bytes())

    return compile_source


@pytest.fixture(scope="module")
def bundle(build):
    return build(SOURCE)


class Model(ModelDriver):
    """Answers each message once, then says it is done. `requests` holds the messages of every call."""
    name = "fake"

    def __init__(self):
        self.requests = []

    def run_turn(self, request):
        self.requests.append(list(request.messages))
        if request.messages[-1]["role"] == "tool":
            return ModelTurn(text="done", messages=[{"role": "assistant", "content": "done"}], input_tokens=100)
        call = {"id": "c1", "name": "emit_Answer_to_Inbox", "arguments": {"id": "A", "text": f"answer {len(self.requests)}"}}
        return ModelTurn(messages=[{"role": "assistant", "content": "", "tool_calls": [call]}], tool_calls=[call], input_tokens=100)


class Deliveries:
    """Records the envelope id of each attempt to deliver an answer. The first attempt fails."""

    def __init__(self):
        self.ids = []

    def __call__(self, actor, key, envelope):
        if actor == "Inbox":
            self.ids.append(envelope["envelope_id"])
            if len(self.ids) == 1:
                raise OSError("receiver down")
        return False


@pytest.fixture
def start(bundle, tmp_path):
    engines = []

    def create(model, *, law=bundle, threads="", actors="", **options):
        config = tmp_path / f"bindings-{len(engines)}.toml"
        config.write_text(f'[models.tiers.m]\nprovider = "fake"\ndeployment = "m"\n{threads}\n{actors}', encoding="utf-8")
        engine = AutoOrgLangGraphEngine(law, config, proof_policy="unsafe_unverified", model_drivers=[model], **options)
        engines.append(engine)
        return engine

    yield create
    for engine in engines:
        engine.close()


def _ask(engine, envelope_id="ask-1", body="help"):
    engine.submit_external("run", "Client", "Desk", "Ask", {"id": "A", "body": body}, envelope_id)


def _kinds(engine):
    return [event["eventKind"] for event in engine.flight_log]


def _pending(engine):
    return [batch for entry in engine.actor_store.load_all() for batch in entry.pending_batches]


@pytest.mark.usefixtures("retries_without_waiting")
def test_saved_messages_are_sent_although_their_turn_used_up_the_budget(start, build):
    model, deliveries = Model(), Deliveries()
    engine = start(model, law=build(SOURCE.replace("msg Ask(", BUDGET, 1)))
    engine.cluster_actor_forwarder = deliveries
    with pytest.raises(OSError, match="receiver down"):
        _ask(engine)
    engine.recover_pending_outboxes()

    assert engine.get_actor_state("Inbox", "A") == {"answers": 1, "text": "answer 1"}
    assert len(model.requests) == 2 and len(deliveries.ids) == 2 and len(set(deliveries.ids)) == 1
    # Settlement reports the breach once. Replaying the saved answer doesn't check admission again.
    assert _kinds(engine).count("BUDGET_EXCEEDED") == 1
    assert len(engine.escalations) == 1 and not _pending(engine)

    # A new message still needs budget.
    _ask(engine, "ask-2")
    assert len(model.requests) == 2
    assert _kinds(engine).count("BUDGET_EXCEEDED") == 2


class CrashingThreads:
    """Loses the given writes of the processed list, counted from 1. Conversations are written."""

    def __init__(self, inner, *lost):
        self.writes, self.lost = 0, lost
        save = inner.save

        def crash(agent_name, thread_key, history):
            if agent_name.startswith("__agent_processed__:"):
                self.writes += 1
                if self.writes in self.lost:
                    raise OSError("process stopped")
            save(agent_name, thread_key, history)

        inner.save = crash
        register_thread_store("crashing-test", lambda *_: inner)


@pytest.fixture(params=["in_memory", "json_dir"])
def threads(request, tmp_path):
    yield InMemoryThreadStore() if request.param == "in_memory" else JsonDirThreadStore(tmp_path / "threads")
    _THREAD_REGISTRY.pop("crashing-test", None)


@pytest.mark.usefixtures("retries_without_waiting")
def test_replayed_agent_emit_rechecks_hop_limit_without_rerunning_model(start, build, threads):
    law = build(SOURCE.replace("actor Inbox[id: Id] {", "actor Receiver[id: Id] {")
                .replace("agent Helper[id] {", """
agent Inbox {
  model "m" turns 3
  receives Answer
  escalates Lead
  "Read."
}
agent Helper[id] {"""))
    CrashingThreads(threads, 1)
    model = Model()
    engine = start(model, law=law, threads='[threads]\nbackend = "crashing-test"\n[delivery]\nmax_hops = 1')
    with pytest.raises(OSError, match="process stopped"):
        _ask(engine)
    engine.recover_pending_outboxes()
    assert len(model.requests) == 2
    assert _kinds(engine).count("AGENT_EMIT") == 1
    assert _kinds(engine).count("AGENT_DUPLICATE_IGNORED") == 1
    assert _kinds(engine).count("DELIVERY_MAX_HOPS_EXCEEDED") == 2
    assert not _pending(engine)


@pytest.mark.usefixtures("retries_without_waiting")
def test_a_crash_between_the_conversation_and_the_processed_list_keeps_the_turn(start, threads):
    CrashingThreads(threads, 1)
    model, binding = Model(), '[threads]\nbackend = "crashing-test"'
    engine = start(model, threads=binding, actor_store=InMemoryActorStateStore())
    with pytest.raises(OSError, match="process stopped"):
        _ask(engine)
    assert engine.get_actor_state("Inbox", "A") is None
    engine.recover_pending_outboxes()

    assert len(model.requests) == 2
    assert engine.get_actor_state("Inbox", "A") == {"answers": 1, "text": "answer 1"}
    question = next(event for event in engine.flight_log if event["eventKind"] == "AGENT_DUPLICATE_IGNORED")["detail"].split()[0][4:]

    # The next turn continues a conversation that has the first exchange exactly once, and nothing but messages.
    _ask(engine, "ask-2", "again")
    history = model.requests[2]
    assert all("role" in message for message in history)
    assert sum("help" in str(message["content"]) for message in history) == 1

    # The first message is still known, although the second turn replaced the conversation it was found in.
    calls = len(model.requests)
    engine.submit_external("run", "Desk", "Helper", "Question", {"id": "A", "body": "help"}, question)
    assert len(model.requests) == calls


@pytest.mark.usefixtures("retries_without_waiting")
def test_two_crashes_in_a_row_keep_both_turns(start, threads):
    # The second write lists the first turn again, before the second turn replaces the conversation.
    CrashingThreads(threads, 1, 3)
    model = Model()
    engine = start(model, threads='[threads]\nbackend = "crashing-test"')
    for envelope_id in ("ask-1", "ask-2"):
        with pytest.raises(OSError, match="process stopped"):
            _ask(engine, envelope_id)
    engine.recover_pending_outboxes()
    assert len(model.requests) == 4
    assert engine.get_actor_state("Inbox", "A")["answers"] == 2
    assert not _pending(engine)


@pytest.mark.usefixtures("retries_without_waiting")
def test_a_turn_that_waited_for_its_conversation_is_not_repeated_after_the_retry_window(start):
    """Its first run may have called tools, although nothing about it could be saved."""
    store = InMemoryThreadStore()
    save, lock = store.save, store.acquire_distributed_lock
    register_thread_store("crashing-test", lambda *_: store)

    def crash(*_):
        raise OSError("process stopped")

    def wait(*args):
        engine.outbox_retry = OutboxRetryPolicy(0.0, 0.0, window_seconds=0.0)
        return lock(*args)

    try:
        store.save = crash
        model = Model()
        engine = start(model, threads='[threads]\nbackend = "crashing-test"')
        with pytest.raises(OSError, match="process stopped"):
            _ask(engine)
        calls = len(model.requests)
        store.save, store.acquire_distributed_lock = save, wait
        engine.recover_pending_outboxes()
        assert len(model.requests) == calls
        assert engine.list_dead_outbox_batches()[0]["needsConfirmation"]
    finally:
        _THREAD_REGISTRY.pop("crashing-test", None)


@pytest.fixture
def postgres():
    """A connection string to a schema of its own, so that other contracts' rows can't be recovered here."""
    server = os.environ.get("AUTOORG_PERSISTENCE_POSTGRES_DSN")
    if not server:
        if os.environ.get("AUTOORG_RUN_PERSISTENCE") == "1":
            pytest.fail("AUTOORG_PERSISTENCE_POSTGRES_DSN must be configured when AUTOORG_RUN_PERSISTENCE=1")
        pytest.skip("Provider not configured: AUTOORG_PERSISTENCE_POSTGRES_DSN")
    import psycopg
    schema = f"replay_{uuid.uuid4().hex}"
    with psycopg.connect(server, autocommit=True) as admin:
        admin.execute(f"CREATE SCHEMA {schema}")
        try:
            yield psycopg.conninfo.make_conninfo(server, options=f"-csearch_path={schema}")
        finally:
            admin.execute(f"DROP SCHEMA {schema} CASCADE")


@pytest.mark.usefixtures("retries_without_waiting")
def test_postgres_redelivery_sends_the_saved_messages_from_a_new_process(start, postgres):
    model, deliveries = Model(), Deliveries()
    stores = {name: f'[{name}]\nbackend = "postgres"\nconnection_string = {json.dumps(postgres)}' for name in ("threads", "actors")}
    first = start(model, **stores)
    first.cluster_actor_forwarder = deliveries
    with pytest.raises(OSError, match="receiver down"):
        _ask(first)
    assert len(_pending(first)) == 1
    first.close()

    restarted = start(model, **stores)
    restarted.cluster_actor_forwarder = deliveries
    restarted.recover_pending_outboxes()
    assert len(model.requests) == 2
    assert len(deliveries.ids) == 2 and len(set(deliveries.ids)) == 1
    inbox = restarted.actor_store.load_one("Inbox", "A").state
    assert (inbox.fields["answers"], inbox.fields["text"]) == (1, "answer 1")
    assert inbox.processed_envelope_ids == set(deliveries.ids)
    assert _kinds(restarted).count("AGENT_DUPLICATE_IGNORED") == 1 and not _pending(restarted)
