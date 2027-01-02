"""Offline behavioral contracts shared with real persistence adapters."""
from copy import deepcopy
from datetime import datetime, timedelta, timezone
import hashlib
import json
from pathlib import Path
import threading
import sys

import pytest

from autoorg_core.actor_store import (
    BatchLeaseTable, InMemoryActorStateStore, JsonDirActorStateStore, SqliteActorStateStore,
    _deserialize_entry, materialize_batch, serialize_actor_entry,
)
from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
from autoorg_core.memory_backends import (
    InMemoryStoreBackend, JsonFileKvMemoryBackend, ContentAddressedArtifactBackend,
    FoundrySemanticMemoryBackend, HashChainedJsonlLogBackend,
)
from autoorg_core.thread_store import InMemoryThreadStore, JsonDirThreadStore
from autoorg_core.backends.postgres import _deterministic_local_vector
from autoorg_core.outbox_retry import FAILURE_FIELDS, BatchFailure, format_utc, parse_utc


def batch_for(actor="Worker", key="key", input_id="input", correlation="original"):
    env = OrgEnvelope(input_id, correlation, "Caller", actor, "Start", {"key": key})
    state = ActorInstanceState({"count": 1, "labels": {"ready"}, "notes": ["ordinary"], "nested": {"value": [1]}})
    return materialize_batch("Org", actor, key, env, state,
                             [{"kind": "emit", "target": "External", "msg_type": "Ready", "payload": {"key": key}}],
                             [], "a" * 64, ["Shared"], "key")


def assert_actor_contract(store, actor="Worker", key="key"):
    first, second, third = (batch_for(actor, key, f"input-{i}", f"corr-{i}") for i in range(3))
    first["created_at_utc"] = (datetime.now(timezone.utc) - timedelta(minutes=2)).isoformat()
    original = ActorInstanceState({"count": 1, "nested": {"values": [1]}, "labels": {"x"}, "notes": ["array"]},
                                 {"seen"}, [OrgEnvelope("stash", "stash-corr", "Caller", actor, "Wait", {"v": [2]})],
                                 effect_ledger={"once:Pay.send", "gate:Manager:pending"})
    store.commit(actor, key, original, first)
    original.fields["nested"]["values"].append(999)
    original.stashed_envelopes[0].payload["v"].append(999)
    original.effect_ledger.clear()
    first["effects"][0]["envelope"]["payload"]["key"] = "mutated"
    loaded = store.load_one(actor, key)
    assert loaded.state.fields["nested"]["values"] == [1]
    assert loaded.state.fields["labels"] == {"x"}
    assert loaded.state.fields["notes"] == ["array"]
    assert loaded.state.stashed_envelopes[0].payload["v"] == [2]
    assert loaded.state.effect_ledger == {"once:Pay.send", "gate:Manager:pending"}
    loaded.pending_batches[0]["effects"][0]["envelope"]["payload"]["key"] = "detached"
    assert store.load_one(actor, key).pending_batches[0]["effects"][0]["envelope"]["payload"]["key"] == key
    store.commit(actor, key, ActorInstanceState({"count": 2}), second)
    stale = store.load_stale_pending_outboxes(30)
    own = next(e for e in stale if (e.actor_name, e.key) == (actor, key))
    assert [b["batch_id"] for b in own.pending_batches] == [first["batch_id"]]
    between = store.load_one(actor, key)
    store.acknowledge(actor, key, first["batch_id"])
    between.state.fields["count"] = 3
    store.commit(actor, key, between.state, third)
    store.save_state(actor, key, ActorInstanceState({"count": 4}))
    current = store.load_one(actor, key)
    assert current.state.fields == {"count": 4}
    assert [b["batch_id"] for b in current.pending_batches] == [second["batch_id"], third["batch_id"]]
    for batch in (third, first, third, second, second):
        store.acknowledge(actor, key, batch["batch_id"])
    current = store.load_one(actor, key)
    assert current.pending_batches == []
    assert current.state.fields == {"count": 4}


@pytest.fixture(params=["memory", "json", "sqlite"])
def actor_store(request, tmp_path):
    if request.param == "memory":
        return InMemoryActorStateStore()
    if request.param == "json":
        return JsonDirActorStateStore(tmp_path / "actors")
    return SqliteActorStateStore(tmp_path / "actors.db")


def test_actor_atomic_batches_and_current_record_ack(actor_store):
    assert_actor_contract(actor_store)


def test_actor_overlapping_append_ack_and_state_only_save(actor_store):
    old = batch_for(input_id="old")
    actor_store.commit("Worker", "key", ActorInstanceState({"count": 0}), old)
    start = threading.Barrier(3)
    errors = []
    def append():
        try:
            start.wait()
            actor_store.commit("Worker", "key", ActorInstanceState({"count": 1}), batch_for(input_id="new"))
        except BaseException as error:
            errors.append(error)
    def ack():
        try:
            start.wait()
            actor_store.acknowledge("Worker", "key", old["batch_id"])
        except BaseException as error:
            errors.append(error)
    threads = [threading.Thread(target=append), threading.Thread(target=ack)]
    for thread in threads:
        thread.start()
    start.wait()
    for thread in threads:
        thread.join(5)
        assert not thread.is_alive()
    assert not errors
    current = actor_store.load_one("Worker", "key")
    assert current.state.fields == {"count": 1}
    assert [b["input_envelope_id"] for b in current.pending_batches] == ["new"]


def test_json_actor_hashed_identity_and_shared_instance_mutations(tmp_path):
    first, second = JsonDirActorStateStore(tmp_path / "actors"), JsonDirActorStateStore(tmp_path / "actors")
    for actor, key in [("a/b", "k/x"), ("a_b", "k/x"), ("a/b", "k_x"), ("..", "../escape")]:
        first.commit(actor, key, ActorInstanceState({"actor": actor, "key": key}), batch_for(actor, key))
    assert len(first.load_all()) == 4
    second.acknowledge("a/b", "k/x", batch_for("a/b", "k/x")["batch_id"])
    first.save_state("a/b", "k/x", ActorInstanceState({"updated": True}))
    assert second.load_one("a/b", "k/x").pending_batches == []
    assert second.load_one("a_b", "k/x").pending_batches
    assert all(p.is_relative_to(tmp_path) for p in tmp_path.rglob("*.actor.json"))


def test_shared_actor_codec_fixture_and_strict_unknown_work():
    fixture = Path(__file__).resolve().parents[4] / "tests/fixtures/persistence/actor-v1.json"
    raw = json.loads(fixture.read_text())
    entry = _deserialize_entry(raw)
    assert entry.state.fields["labels"] == {"checked", "ready"}
    assert entry.state.fields["notes"] == ["plain", "array"]
    assert isinstance(entry.state.fields["metadata"]["__set__"], list)
    assert entry.state.fields["record_count"] == 9223372036854775806
    assert serialize_actor_entry(entry) == raw
    assert entry.state.effect_ledger == {"once:Pay.send", "gate:Manager:request"}
    for mutation in json.loads(fixture.with_name("actor-v1-invalid.json").read_text()):
        invalid = deepcopy(raw)
        record = invalid
        for part in mutation["path"]:
            record = record[part]
        if "remove" in mutation:
            del record[mutation["remove"]]
        record.update(mutation["add"])
        with pytest.raises(ValueError, match=mutation["error"]):
            _deserialize_entry(invalid)
    assert serialize_actor_entry(entry)["state"]["effect_ledger"] == ["gate:Manager:request", "once:Pay.send"]
    for malformed in ("once:Pay.send", [123], None):
        invalid = deepcopy(raw)
        invalid["state"]["effect_ledger"] = malformed
        with pytest.raises(ValueError, match="effect_ledger"):
            _deserialize_entry(invalid)
    invalid = deepcopy(raw)
    invalid["pending_batches"][0]["effects"][0]["kind"] = "unknown"
    with pytest.raises(ValueError, match="Unknown actor effect"):
        _deserialize_entry(invalid)
    invalid = deepcopy(raw)
    invalid["schema_version"] = 2
    with pytest.raises(ValueError, match="schema_version"):
        _deserialize_entry(invalid)

    dead_fixture = Path(__file__).resolve().parents[4] / "tests/fixtures/persistence/actor-v1-dead-batch.json"
    dead_raw = json.loads(dead_fixture.read_text())
    dead_entry = _deserialize_entry(dead_raw)
    assert dead_entry.pending_batches[0]["attempts"] == 5
    assert dead_entry.pending_batches[0]["limited_attempts"] == 4
    assert dead_entry.pending_batches[0]["first_failed_at_utc"] == "2026-01-02T03:04:06.123456Z"
    assert "RemovedReceiver" in dead_entry.pending_batches[0]["last_error"]
    assert dead_entry.pending_batches[0]["dead"] is True
    assert serialize_actor_entry(dead_entry) == dead_raw
    bad_attempts = deepcopy(dead_raw)
    bad_attempts["pending_batches"][0]["attempts"] = -1
    with pytest.raises(ValueError, match="attempts"):
        _deserialize_entry(bad_attempts)


def test_actor_dead_batch_lifecycle_and_stale_skip(actor_store):
    now = datetime.now(timezone.utc)
    batch = batch_for(input_id="poison-1")
    batch["created_at_utc"] = format_utc(now - timedelta(minutes=2))
    batch_id = batch["batch_id"]
    actor_store.commit("Worker", "k1", ActorInstanceState({"count": 1}), batch)

    u1 = actor_store.record_batch_failure("Worker", "k1", batch_id, BatchFailure("boom-1", now, now))
    assert u1 is not None and u1["attempts"] == 1 and not u1.get("dead")
    assert len(actor_store.load_stale_pending_outboxes(30)) == 1

    u2 = actor_store.record_batch_failure("Worker", "k1", batch_id, BatchFailure("boom-2", now, None))
    assert u2 is not None and u2["attempts"] == 2 and u2.get("dead") is True
    assert actor_store.load_stale_pending_outboxes(30) == []

    assert _requeue(actor_store, "k1", batch_id, dead=True)
    assert len(actor_store.load_stale_pending_outboxes(30)) == 1

    actor_store.record_batch_failure("Worker", "k1", batch_id, BatchFailure("perm", now, None))
    assert actor_store.discard_dead_batch("Worker", "k1", batch_id) is True
    assert actor_store.load_one("Worker", "k1").pending_batches == []


def _requeue(store, key, batch_id, *, dead, restart_window=False, owner="operator"):
    assert store.try_claim_batch("Worker", key, batch_id, "operator", 60)
    try:
        return store.requeue_batch("Worker", key, batch_id, owner, dead=dead, restart_window=restart_window)
    finally:
        store.release_batch_claim("Worker", key, batch_id, "operator")


def test_the_next_attempt_is_stored_with_the_batch(actor_store):
    assert_retry_times(actor_store)


def assert_retry_times(store):
    """Recovery on any replica waits for the stored time of the next attempt."""
    now = datetime.now(timezone.utc)
    state = ActorInstanceState({"count": 1})

    def write(name):
        batch = batch_for(input_id=name)
        batch["created_at_utc"] = format_utc(now - timedelta(hours=2))
        batch["effects"] = [{"effect_id": f"{name}{n}", "kind": "invoke_tool", "idempotency_key": f"{name}{n}",
                             "tool_name": "Log", "op_name": "write", "args": {}} for n in (1, 2)]
        store.commit("Worker", "retry", state, batch)
        return batch["batch_id"]

    def recoverable():
        return [b["batch_id"] for e in store.load_stale_pending_outboxes(3600) if e.key == "retry" for b in e.pending_batches]

    def stored(batch_id):
        return next(b for b in store.load_one("Worker", "retry").pending_batches if b["batch_id"] == batch_id)

    head, behind = write("retry-head"), write("retry-behind")
    assert recoverable() == [head, behind]

    first, following = now - timedelta(minutes=10), now + timedelta(hours=1)
    store.record_batch_failure("Worker", "retry", head, BatchFailure("down", first, following, limited=True))
    store.record_batch_failure("Worker", "retry", head, BatchFailure("still down", now, following))
    waiting = stored(head)
    assert (waiting["attempts"], waiting["limited_attempts"], waiting["last_error"]) == (2, 1, "still down")
    assert (parse_utc(waiting["first_failed_at_utc"]), parse_utc(waiting["next_attempt_at_utc"])) == (first, following)
    assert recoverable() == []

    assert not _requeue(store, "retry", behind, dead=False)
    assert not _requeue(store, "retry", head, dead=True)
    assert not _requeue(store, "retry", head, dead=False, owner="other")
    assert _requeue(store, "retry", head, dead=False)
    assert parse_utc(stored(head)["first_failed_at_utc"]) == first
    assert not {"attempts", "limited_attempts", "next_attempt_at_utc"} & stored(head).keys()
    assert recoverable() == [head, behind]

    # The failures were the first effect's. Once it is delivered, the second starts without any.
    store.record_batch_failure("Worker", "retry", head, BatchFailure("down", now, following, limited=True))
    assert store.try_claim_batch("Worker", "retry", head, "owner", 60)
    assert store.try_checkpoint_batch("Worker", "retry", head, "owner", 1)
    store.release_batch_claim("Worker", "retry", head, "owner")
    assert stored(head)["delivered_through"] == 1
    assert not set(FAILURE_FIELDS) & stored(head).keys()

    store.record_batch_failure("Worker", "retry", head, BatchFailure("refused", now, None))
    assert stored(head)["dead"]
    assert recoverable() == []
    assert _requeue(store, "retry", head, dead=True, restart_window=True)
    assert "first_failed_at_utc" not in stored(head)

    # The second effect failed, but the progress before it was lost. Storing that later doesn't make the failed call new.
    store.record_batch_failure("Worker", "retry", behind, BatchFailure("no answer", first, following, effect=1))
    assert store.try_claim_batch("Worker", "retry", behind, "owner", 60)
    for progress, failed_at in ((1, first), (2, None)):
        assert store.try_checkpoint_batch("Worker", "retry", behind, "owner", progress)
        kept = stored(behind).get("first_failed_at_utc")
        assert (kept and parse_utc(kept)) == failed_at
    assert not set(FAILURE_FIELDS) & stored(behind).keys()
    store.release_batch_claim("Worker", "retry", behind, "owner")
    store.acknowledge("Worker", "retry", head)
    store.acknowledge("Worker", "retry", behind)


def test_materialized_identity_ordinals_and_replay_context():
    env = OrgEnvelope("in:東京", "original", "Caller", "Worker", "Start", {})
    replay = OrgEnvelope("stashed-id", "old-correlation", "OldCaller", "Worker", "Wait", {"v": [1]})
    state = ActorInstanceState({"count": 1, "labels": {"x"}})
    emit = {"kind": "emit", "target": "External", "msg_type": "Ready", "payload": {"v": 1}}
    outbox = [emit, emit, {"kind": "assign_role_task", "role": "Reviewer", "task": "Approve", "context_args": {}, "bound_hash": "hash"}]
    batch = materialize_batch("Org", "Worker", "a/b", env, state, outbox, [replay], "a"*64, ["Shared"], "key")
    again = materialize_batch("Org", "Worker", "a/b", env, state, outbox, [replay], "a"*64, ["Shared"], "key")
    assert batch["effects"] == again["effects"]
    ids = [item["effect_id"] for item in batch["effects"]]
    assert len(set(ids)) == 3
    assert batch["effects"][0]["envelope"]["envelope_id"] != batch["effects"][1]["envelope"]["envelope_id"]
    parts = ["autoorg.batch.v1", "Org", "Worker", "a/b", "in:東京"]
    wire = b"".join(len(p.encode()).to_bytes(4, "big") + p.encode() for p in parts)
    assert batch["batch_id"] == "batch_" + hashlib.sha256(wire).hexdigest()
    state.fields["count"] = 9
    replay.payload["v"].append(9)
    assert batch["approval_fields"] == {"count": 1, "labels": ["x"]}
    assert batch["replay_envelopes"][0]["correlation_id"] == "old-correlation"
    assert batch["replay_envelopes"][0]["payload"]["v"] == [1]
    assert materialize_batch("Org", "Worker", "a/b", env, state, [], [replay], "a"*64, [], "key") is not None


def assert_memory_queries(store):
    store.write_or_append("first", "unrelated text", "author")
    store.write_or_append("second", "billing invoice", "author")
    assert len(store.query("", 1)) == 1
    assert "billing invoice" in store.query("invoice", 9)[0]
    assert store.query("invoice", 0) == []
    assert store.query("", -1) == []


@pytest.fixture(params=["memory", "json", "artifact", "semantic"])
def memory_store(request, tmp_path):
    if request.param == "memory":
        return InMemoryStoreBackend("Store", "Kv")
    if request.param == "json":
        return JsonFileKvMemoryBackend("Store", tmp_path / "kv.json")
    if request.param == "artifact":
        return ContentAddressedArtifactBackend("Store", tmp_path / "artifacts")
    return FoundrySemanticMemoryBackend("Store", tmp_path / "semantic.json")


def test_memory_query_bounds_and_rank_before_truncation(memory_store):
    assert_memory_queries(memory_store)


@pytest.mark.parametrize("kind", ["Kv", "Artifact", "Semantic"])
def test_local_memory_shared_wire_format_retains_quarantine(tmp_path, kind):
    fixture = Path(__file__).resolve().parents[4] / "tests/fixtures/persistence/memory-v1.json"
    path = tmp_path / ("index.json" if kind == "Artifact" else "memory.json")
    path.write_text(json.dumps(json.loads(fixture.read_text())[kind]))
    def open_store():
        if kind == "Kv":
            return JsonFileKvMemoryBackend("Store", path)
        if kind == "Artifact":
            return ContentAddressedArtifactBackend("Store", tmp_path)
        return FoundrySemanticMemoryBackend("Store", path)
    store = open_store()
    assert store.read_all() == []
    assert store.peek_staged() == [("writer", "promote"), ("writer", "discard")]
    assert store.curate_staged_at_index(0, True) == 1
    store.propose("new", "writer")
    if kind == "Semantic":
        assert json.loads(path.read_text())["Staged"][0]["Id"] == "proposal-2"
    reopened = open_store()
    assert len(reopened.read_all()) == 1
    assert "promote" in reopened.read_all()[0]
    assert reopened.peek_staged() == [("writer", "discard"), ("writer", "new")]
    assert reopened.curate_staged_at_index(0, False) == 0
    assert open_store().peek_staged() == [("writer", "new")]


def test_artifact_files_hold_the_exact_content_their_name_is_the_hash_of(tmp_path):
    # Text mode would change line endings: "\n" when Windows writes, and "\r\n" when any system reads.
    content = "one\ntwo\r\nthree\rfour \u6771"
    store = ContentAddressedArtifactBackend("Store", tmp_path)
    store.write_or_append("doc", content, "author")
    blob, = tmp_path.glob("*.txt")
    assert blob.read_bytes() == content.encode("utf-8")
    assert blob.stem == hashlib.sha256(blob.read_bytes()).hexdigest()
    assert ContentAddressedArtifactBackend("Store", tmp_path).read_all() == [f"[doc@{blob.stem[:8]}] {content}"]


def test_a_batch_cannot_be_taken_over_while_its_holder_changes_it():
    leases = BatchLeaseTable()
    assert leases.try_claim("A", "k", "b", "one", 1, 0)

    def change():
        # The lease runs out, or is given up, before the change is done.
        assert not leases.try_claim("A", "k", "b", "two", 1, 5)
        leases.release("A", "k", "b", "one")
        assert not leases.try_claim("A", "k", "b", "two", 1, 0)
        return True

    assert leases.run_if_held_by("A", "k", "b", "one", 0, change)
    assert leases.try_claim("A", "k", "b", "two", 1, 0)


def test_curation_filter_failure_retains_failed_and_unprocessed(memory_store):
    for entry in ["one", "failed", "later"]:
        memory_store.propose(entry, "author")
    def predicate(entry):
        if entry == "failed":
            raise RuntimeError("filter fault")
        return True
    with pytest.raises(RuntimeError, match="filter fault"):
        memory_store.curate_staged(predicate)
    assert memory_store.peek_staged() == [("author", "failed"), ("author", "later")]
    assert any("one" in item for item in memory_store.read_all())
    assert memory_store.curate_staged(lambda entry: False) == 0
    assert memory_store.peek_staged() == []


def test_curation_write_fault_retains_proposals(tmp_path, monkeypatch):
    store = JsonFileKvMemoryBackend("Store", tmp_path / "store.json")
    store.propose("one", "author")
    store.propose("later", "author")
    original = store._add_canonical
    def fail(*args):
        raise OSError("write fault")
    monkeypatch.setattr(store, "_add_canonical", fail)
    with pytest.raises(OSError, match="write fault"):
        store.curate_staged()
    assert len(store.peek_staged()) == 2
    monkeypatch.setattr(store, "_add_canonical", original)
    assert store.curate_staged() == 2


@pytest.mark.parametrize("kind", ["json", "artifact"])
def test_curation_atomic_replace_failure_retains_both_sides(tmp_path, monkeypatch, kind):
    store = (JsonFileKvMemoryBackend("Store", tmp_path / "store.json") if kind == "json"
             else ContentAddressedArtifactBackend("Store", tmp_path / "artifacts"))
    store.propose("one", "author")
    import autoorg_core.memory_backends as module
    original = module._atomic_write_text
    path = store.file_path if kind == "json" else store.index_path
    def fail(target, content):
        if target == path:
            raise OSError("replace fault")
        original(target, content)
    monkeypatch.setattr(module, "_atomic_write_text", fail)
    with pytest.raises(OSError, match="replace fault"):
        store.curate_staged()
    assert store.read_all() == []
    assert store.peek_staged() == [("author", "one")]
    monkeypatch.setattr(module, "_atomic_write_text", original)
    assert store.curate_staged() == 1
    assert len(store.read_all()) == 1


def test_kv_overwrites_explicit_key_and_exact_key_wins(tmp_path):
    for store in (InMemoryStoreBackend("Store", "Kv"), JsonFileKvMemoryBackend("Store", tmp_path / "kv.json")):
        store.write_or_append("id", "old", "author")
        store.write_or_append("other", "id id id", "author")
        store.write_or_append("id", "replacement", "author")
        assert len(store.read_all()) == 2
        assert "replacement" in store.query("id", 1)[0]
        store.write_or_append("id: nested", "punctuated", "author")
        store.write_or_append("id", "still separate", "author")
        assert len(store.read_all()) == 3
        assert "punctuated" in store.query("id: nested", 1)[0]


def test_hash_log_latest_chronological_and_no_proposals(tmp_path):
    store = HashChainedJsonlLogBackend("Audit", tmp_path / "audit.jsonl")
    for content in ("old invoice", "middle", "latest"):
        store.write_or_append(None, content, "author")
    assert [item.split("] ", 1)[1] for item in store.query("invoice", 2)] == ["middle", "latest"]
    with pytest.raises(ValueError, match="Append-only"):
        store.propose("quarantined", "author")
    assert len(store.read_all()) == 3
    assert store.query("", 0) == []
    assert store.verify_hash_chain()


@pytest.mark.parametrize("result", [None, [], [float("nan")], [float("inf")], [1, 2, 3], [0, 0]])
def test_configured_embedding_invalid_vector_fails_before_persistence(tmp_path, result):
    store = FoundrySemanticMemoryBackend("Store", tmp_path / "semantic.json", lambda _: result, dimensions=2)
    store.propose("one", "author")
    with pytest.raises(ValueError, match="embedding provider"):
        store.curate_staged()
    assert store.read_all() == []
    assert store.peek_staged() == [("author", "one")]


@pytest.mark.parametrize("kind,content", [
    ("kv", '{"auth-gateway":{"Value":"v","UpdatedBy":"a","UpdatedAt":"2026-12-10T00:00:00Z"}}'),
    ("kv", "not json"),
    ("artifact", '[{"Name":"doc_1","Sha256":"abc","Author":"seed","CreatedAt":"2026-12-10T00:00:00Z"}]'),
    ("artifact", "not json"),
    ("semantic", '{"Canonical":{},"Staged":[]}'),
    ("semantic", "not json"),
])
def test_file_memory_backends_reject_malformed_or_wrong_schema_with_clear_error(tmp_path, kind, content):
    dir_path = tmp_path / f"bad-{kind}"
    dir_path.mkdir()
    path = dir_path / ("index.json" if kind == "artifact" else "memory.json")
    path.write_text(content, encoding="utf-8")
    with pytest.raises(ValueError) as exc:
        if kind == "kv":
            JsonFileKvMemoryBackend("BadStore", path)
        elif kind == "artifact":
            ContentAddressedArtifactBackend("BadStore", dir_path)
        else:
            FoundrySemanticMemoryBackend("BadStore", path)
    assert "BadStore" in str(exc.value)
    assert str(path) in str(exc.value)


def test_configured_embedding_exception_never_becomes_offline_fallback(tmp_path):
    def fail(_):
        raise RuntimeError("provider unavailable")
    store = FoundrySemanticMemoryBackend("Store", tmp_path / "semantic.json", fail)
    with pytest.raises(RuntimeError, match="provider unavailable"):
        store.write_or_append(None, "one", "author")
    assert not store.file_path.exists()
    offline = FoundrySemanticMemoryBackend("Offline", tmp_path / "offline.json")
    assert_memory_queries(offline)


def test_offline_pgvector_token_boundaries_endianness_and_empty_input():
    vector = _deterministic_local_vector("INVOICE_ID invoice_id other", 11)
    expected = [0.0]*11
    for token in ("invoice_id", "invoice_id", "other"):
        expected[int.from_bytes(hashlib.sha256(token.encode()).digest()[:4], "little") % 11] += 1
    norm = sum(x*x for x in expected)**0.5
    assert vector == pytest.approx([x/norm for x in expected])
    assert _deterministic_local_vector("!?", 3) == [1, 0, 0]


def test_thread_nested_history_is_detached_and_hashed_names(tmp_path):
    store = InMemoryThreadStore()
    history = [{"role": "assistant", "tool_calls": [{"function": {"arguments": {"values": [1]}}}]}]
    store.save("Agent", "key", history)
    history[0]["tool_calls"][0]["function"]["arguments"]["values"].append(2)
    loaded = store.load("Agent", "key")
    loaded[0]["tool_calls"][0]["function"]["arguments"]["values"].append(3)
    assert store.load("Agent", "key")[0]["tool_calls"][0]["function"]["arguments"]["values"] == [1]
    files = JsonDirThreadStore(tmp_path / "threads")
    files.save("a/b", "key", [{"role": "user", "content": "first"}])
    files.save("a_b", "key", [{"role": "user", "content": "second"}])
    assert files.load("a/b", "key")[0]["content"] == "first"
    assert files.load("a_b", "key")[0]["content"] == "second"
    store.save("a::b", "c", [{"content": "one"}])
    store.save("a", "b::c", [{"content": "two"}])
    assert store.load("a::b", "c")[0]["content"] == "one"


def test_cloud_expected_exists_and_not_found_only(monkeypatch):
    pytest.importorskip("azure.storage.blob")
    from azure.core.exceptions import ResourceExistsError, ResourceNotFoundError
    from azure.storage.blob import BlobServiceClient
    from autoorg_core.backends.azure_storage import AzureBlobMemoryBackend, AzureTableThreadStore
    from types import SimpleNamespace
    class Container:
        error = OSError("authentication or transport fault")
        def create_container(self):
            raise self.error
    container = Container()
    monkeypatch.setattr(BlobServiceClient, "from_connection_string",
                        lambda _: SimpleNamespace(get_container_client=lambda _: container))
    with pytest.raises(OSError, match="authentication"):
        AzureBlobMemoryBackend("Store", "Artifact", "unused", "container")
    container.error = ResourceExistsError("already exists")
    AzureBlobMemoryBackend("Store", "Artifact", "unused", "container")
    class Table:
        error = OSError("authorization fault")
        def delete_entity(self, *args):
            raise self.error
    store = AzureTableThreadStore.__new__(AzureTableThreadStore)
    store._table = Table()
    with pytest.raises(OSError, match="authorization"):
        store.delete("Agent", "key")
    store._table.error = ResourceNotFoundError("missing")
    store.delete("Agent", "key")


def test_cosmos_thread_delete_propagates_unexpected_failures():
    pytest.importorskip("azure.cosmos")
    from azure.cosmos.exceptions import CosmosResourceNotFoundError
    from autoorg_core.backends.cosmos import CosmosThreadStore
    class Container:
        error = OSError("transport fault")
        def delete_item(self, **kwargs):
            raise self.error
    store = CosmosThreadStore.__new__(CosmosThreadStore)
    store._container = Container()
    with pytest.raises(OSError, match="transport"):
        store.delete("Agent", "key")
    store._container.error = CosmosResourceNotFoundError(message="missing", status_code=404)
    store.delete("Agent", "key")


def test_table_conditional_ack_reloads_current_record_on_conflict():
    pytest.importorskip("azure.data.tables")
    from azure.core.exceptions import ResourceModifiedError
    from autoorg_core.backends.azure_storage import AzureTableActorStateStore
    first, second = batch_for(input_id="first"), batch_for(input_id="second")
    old = serialize_actor_entry(_deserialize_entry({
        "schema_version": 1, "actor_name": "Worker", "key": "key",
        "state": {"fields": {"count": 1}, "set_fields": [], "processed_ids": [], "stashed_envelopes": []},
        "pending_batches": [first],
    }))
    newer = deepcopy(old)
    newer["state"]["fields"]["count"] = 2
    newer["pending_batches"].append(second)
    class Entity(dict):
        metadata = {"etag": "etag"}
    class Table:
        raw = old
        conflicted = False
        def get_entity(self, *args):
            return Entity(PayloadJson=json.dumps(self.raw))
        def update_entity(self, entity, **kwargs):
            if not self.conflicted:
                self.conflicted = True
                self.raw = newer
                raise ResourceModifiedError("concurrent commit")
            self.raw = json.loads(entity["PayloadJson"])
        def delete_entity(self, *args, **kwargs):
            pass
    store = AzureTableActorStateStore.__new__(AzureTableActorStateStore)
    store._table = Table()
    store.acknowledge("Worker", "key", first["batch_id"])
    entry = _deserialize_entry(store._table.raw)
    assert entry.state.fields == {"count": 2}
    assert [b["batch_id"] for b in entry.pending_batches] == [second["batch_id"]]


def test_cosmos_conditional_ack_reloads_current_record_on_conflict():
    pytest.importorskip("azure.cosmos")
    from azure.cosmos.exceptions import CosmosAccessConditionFailedError
    from autoorg_core.backends.cosmos import CosmosActorStateStore
    from autoorg_core.actor_store import PersistedActorEntry
    first, second = batch_for(input_id="first"), batch_for(input_id="second")
    old = serialize_actor_entry(PersistedActorEntry("Worker", "key", ActorInstanceState({"count": 1}), [first]))
    newer = serialize_actor_entry(PersistedActorEntry("Worker", "key", ActorInstanceState({"count": 2}), [first, second]))
    class Container:
        raw = old
        conflicted = False
        def read_item(self, **kwargs):
            return {"id": "key", "pk": "Worker", "payloadJson": json.dumps(self.raw), "_etag": "etag"}
        def replace_item(self, old, doc, **kwargs):
            if not self.conflicted:
                self.conflicted = True
                self.raw = newer
                raise CosmosAccessConditionFailedError(message="concurrent commit", status_code=412)
            self.raw = json.loads(doc["payloadJson"])
        def delete_item(self, **kwargs):
            pass
    store = CosmosActorStateStore.__new__(CosmosActorStateStore)
    store._container = Container()
    store.acknowledge("Worker", "key", first["batch_id"])
    entry = _deserialize_entry(store._container.raw)
    assert entry.state.fields == {"count": 2}
    assert [b["batch_id"] for b in entry.pending_batches] == [second["batch_id"]]


def test_graph_promotion_retry_reuses_operation_and_original_payload(tmp_path, monkeypatch):
    from autoorg_core.memory_graph_backend import GitMemoryGraphBackend
    import autoorg_core.memory_graph_backend as module
    root = tmp_path / "graph"
    store = GitMemoryGraphBackend("Store", root, python_exe=sys.executable, script_path="unused")
    store.propose("a durable claim", "author")
    operations = {}
    calls = []
    def cli(args, payload=None):
        operation = args[args.index("--operation")+1]
        if operation in operations:
            assert operations[operation] == payload
        operations[operation] = deepcopy(payload)
        calls.append(operation)
        return {"state": "committed", "receipt": {"node_ids": [operation]}, "commit": "a"*40}
    monkeypatch.setattr(store, "_ensure_initialized_locked", lambda: None)
    monkeypatch.setattr(store, "_run_cli", cli)
    save = module._save_staged_sidecar
    def fail(*args):
        raise OSError("delete fault")
    monkeypatch.setattr(module, "_save_staged_sidecar", fail)
    with pytest.raises(OSError, match="delete fault"):
        store.curate_staged()
    monkeypatch.setattr(module, "_save_staged_sidecar", save)
    restarted = GitMemoryGraphBackend("Store", root, python_exe=sys.executable, script_path="unused")
    monkeypatch.setattr(restarted, "_ensure_initialized_locked", lambda: None)
    monkeypatch.setattr(restarted, "_run_cli", cli)
    assert restarted.curate_staged() == 1
    assert restarted.peek_staged() == []
    assert len(operations) == 1
    assert len(calls) == 2
    assert calls[0] == calls[1]
    assert restarted.query("", -1) == []


@pytest.mark.parametrize("kind", ["memory", "json", "sqlite"])
def test_reminders_are_leased_until_dispatch_completes(tmp_path, kind):
    from autoorg_core.schedulers import (
        InMemoryReminderStore, JsonDirReminderStore, SqliteReminderStore, dispatch_reminder_tick,
    )
    now = [1000.0]
    clock = lambda: now[0]
    store = {"memory": lambda: InMemoryReminderStore(clock),
             "json": lambda: JsonDirReminderStore(tmp_path / "rem", clock),
             "sqlite": lambda: SqliteReminderStore(tmp_path / "rem.db", clock)}[kind]()
    store.lease_sec = 30.0
    store.schedule("Actor", "k", "once", "corr", 1.0)
    store.schedule("Actor", "k", "tick", "corr", 1.0, every_sec=10.0)
    now[0] += 2
    def fail(tick):
        raise RuntimeError("dispatch fault")
    first = sorted(store.claim_due(), key=lambda t: t.reminder_name)
    assert [(t.reminder_name, t.tick_seq) for t in first] == [("once", 1), ("tick", 1)]
    assert all(not dispatch_reminder_tick(store, fail, t) for t in first)
    assert store.claim_due() == []
    assert len(store.list_active()) == 2

    now[0] += 31
    again = sorted(store.claim_due(), key=lambda t: t.reminder_name)
    assert [(t.reminder_name, t.tick_seq) for t in again] == [("once", 1), ("tick", 1)]
    seen = []
    assert all(dispatch_reminder_tick(store, seen.append, t) for t in again)
    assert [r.reminder_name for r in store.list_active()] == ["tick"]
    store.complete(again[0])
    now[0] += 10
    assert [(t.reminder_name, t.tick_seq) for t in store.claim_due()] == [("tick", 2)]


def test_azure_keys_use_the_dotnet_utf16_prefix():
    import hashlib
    from autoorg_core.backends.azure_storage import encode_azure_key

    for key, prefix in [("A\U0001f600B", "A__B"), ("a" * 38 + "\U0001f600z", "a" * 38 + "__")]:
        assert encode_azure_key(key) == f"{prefix}_{hashlib.sha256(key.encode()).hexdigest()}"


def test_cosmos_reminder_doc_ids_do_not_alias():
    from autoorg_core.backends.cosmos import CosmosReminderStore
    assert CosmosReminderStore._doc_id("a__b", "c") != CosmosReminderStore._doc_id("a", "b__c")


def test_cosmos_actor_lock_is_an_exclusive_expiring_lease():
    pytest.importorskip("azure.cosmos")
    import itertools
    import time as _time
    from azure.cosmos.exceptions import (
        CosmosAccessConditionFailedError, CosmosResourceExistsError, CosmosResourceNotFoundError,
    )
    from autoorg_core.backends.cosmos import CosmosActorStateStore

    class Container:
        def __init__(self):
            self.docs, self.etags, self.guard = {}, itertools.count(), threading.Lock()
        def _store(self, body):
            body = {**body, "_etag": str(next(self.etags))}
            self.docs[body["id"]] = body
            return dict(body)
        def read_item(self, item, partition_key):
            with self.guard:
                if item not in self.docs:
                    raise CosmosResourceNotFoundError(message="missing", status_code=404)
                return dict(self.docs[item])
        def create_item(self, body):
            with self.guard:
                if body["id"] in self.docs:
                    raise CosmosResourceExistsError(message="exists", status_code=409)
                return self._store(body)
        def replace_item(self, item, body, etag, match_condition):
            with self.guard:
                if item not in self.docs or self.docs[item]["_etag"] != etag:
                    raise CosmosAccessConditionFailedError(message="etag", status_code=412)
                return self._store(body)
        def delete_item(self, item, partition_key, etag=None, match_condition=None):
            with self.guard:
                if item not in self.docs or (etag is not None and self.docs[item]["_etag"] != etag):
                    raise CosmosAccessConditionFailedError(message="etag", status_code=412)
                del self.docs[item]

    store = CosmosActorStateStore.__new__(CosmosActorStateStore)
    store._container = Container()
    store.lock_ttl_sec, store.lock_wait_sec = 0.3, 0.2
    order = []
    with store.acquire_distributed_lock("Actor", "k"):
        with pytest.raises(TimeoutError):
            with store.acquire_distributed_lock("Actor", "k"):
                pass
        _time.sleep(0.4)  # heartbeat keeps the lease alive past its ttl
        with pytest.raises(TimeoutError):
            with store.acquire_distributed_lock("Actor", "k"):
                pass
        with store.acquire_distributed_lock("Actor", "other-key"):
            order.append("independent")
    with store.acquire_distributed_lock("Actor", "k"):
        order.append("reacquired")
    assert order == ["independent", "reacquired"]
    assert store._container.docs == {}

    stale = CosmosActorStateStore.__new__(CosmosActorStateStore)
    stale._container = store._container
    stale.lock_ttl_sec, stale.lock_wait_sec = 0.05, 1.0
    abandoned = stale.acquire_distributed_lock("Actor", "k")
    abandoned.__enter__()
    abandoned._stop.set()  # simulate a crashed holder that stops renewing
    _time.sleep(0.1)
    with stale.acquire_distributed_lock("Actor", "k"):
        order.append("took-over-expired")
    assert order[-1] == "took-over-expired"


class _FakeCosmosContainer:
    """Single-partition-agnostic Cosmos container with `_etag` preconditions and atomic transactional batches."""

    def __init__(self):
        import itertools
        self.docs, self._etags, self.guard = {}, itertools.count(), threading.RLock()

    def _store(self, body):
        body = {**body, "_etag": f"e{next(self._etags)}"}
        self.docs[(body["pk"], body["id"])] = body
        return dict(body)

    def _check(self, pk, item, etag=None, must_exist=True):
        from azure.cosmos.exceptions import CosmosAccessConditionFailedError, CosmosResourceNotFoundError
        if (pk, item) not in self.docs:
            if must_exist:
                raise CosmosResourceNotFoundError(message="missing", status_code=404)
            return
        if etag is not None and self.docs[(pk, item)]["_etag"] != etag:
            raise CosmosAccessConditionFailedError(message="etag", status_code=412)

    def read_item(self, item, partition_key):
        with self.guard:
            self._check(partition_key, item)
            return dict(self.docs[(partition_key, item)])

    def create_item(self, body):
        from azure.cosmos.exceptions import CosmosResourceExistsError
        with self.guard:
            if (body["pk"], body["id"]) in self.docs:
                raise CosmosResourceExistsError(message="exists", status_code=409)
            return self._store(body)

    def replace_item(self, item, body, etag=None, match_condition=None):
        with self.guard:
            item_id = item["id"] if isinstance(item, dict) else item
            self._check(body["pk"], item_id, etag)
            return self._store(body)

    def delete_item(self, item, partition_key, etag=None, match_condition=None):
        with self.guard:
            self._check(partition_key, item, etag)
            del self.docs[(partition_key, item)]

    def query_items(self, query, enable_cross_partition_query=True, **kwargs):
        assert "IS_DEFINED(c.payloadJson)" in query
        with self.guard:
            return [dict(d) for d in self.docs.values() if "payloadJson" in d]

    def execute_item_batch(self, batch_operations, partition_key):
        from azure.cosmos.exceptions import CosmosBatchOperationError, CosmosHttpResponseError
        with self.guard:
            snapshot = dict(self.docs)
            results = []
            for index, (kind, args, *rest) in enumerate(batch_operations):
                options = rest[0] if rest else {}
                try:
                    if kind == "create":
                        stored = self.create_item(args[0])
                    else:
                        assert kind == "replace" and args[1]["pk"] == partition_key
                        stored = self.replace_item(args[0], args[1], etag=options.get("if_match_etag"))
                except CosmosHttpResponseError as error:
                    self.docs = snapshot
                    raise CosmosBatchOperationError(error_index=index, headers={}, status_code=error.status_code,
                                                    message="batch failed", operation_responses=[]) from None
                results.append({"statusCode": 200, "eTag": stored["_etag"], "resourceBody": stored})
            return results


def _cosmos_store(container, ttl=30.0):
    from autoorg_core.backends.cosmos import CosmosActorStateStore
    store = CosmosActorStateStore.__new__(CosmosActorStateStore)
    store._container = container
    store.lock_ttl_sec, store.lock_wait_sec = ttl, 0.2
    return store


def test_cosmos_batch_claims_are_persisted_and_shared_across_replicas():
    pytest.importorskip("azure.cosmos")
    container = _FakeCosmosContainer()
    one, two = _cosmos_store(container), _cosmos_store(container)
    batch = batch_for()
    batch["created_at_utc"] = (datetime.now(timezone.utc) - timedelta(minutes=1)).isoformat().replace("+00:00", "Z")
    one.commit("Worker", "key", ActorInstanceState({"count": 1}), batch)
    bid = batch["batch_id"]

    assert one.try_claim_batch("Worker", "key", bid, "a", 60)
    assert not two.try_claim_batch("Worker", "key", bid, "b", 60)
    assert two.try_claim_batch("Worker", "key", bid, "a", 60)  # renewal by the owner from any replica
    assert two.load_stale_pending_outboxes(0) == []  # the reaper skips live claims
    two.release_batch_claim("Worker", "key", bid, "b")  # release is owner-only
    assert not two.try_claim_batch("Worker", "key", bid, "b", 60)
    one.release_batch_claim("Worker", "key", bid, "a")
    assert two.try_claim_batch("Worker", "key", bid, "b", 60)

    claim = next(d for d in container.docs.values() if d.get("claimedBy") == "b")
    claim["claimedUntilMs"] = 0  # lease expired
    assert [e.key for e in one.load_stale_pending_outboxes(0)] == ["key"]
    assert one.try_claim_batch("Worker", "key", bid, "a", 60)

    two.acknowledge("Worker", "key", bid, owner="b")  # a deliverer that lost the lease keeps the holder's claim
    assert not two.try_claim_batch("Worker", "key", bid, "b", 60)
    assert [b["batch_id"] for b in one.load_one("Worker", "key").pending_batches] == [bid]
    one.acknowledge("Worker", "key", bid, owner="a")
    assert [d for d in container.docs.values() if "claimedBy" in d] == []
    assert one.load_one("Worker", "key").pending_batches == []


def test_cosmos_lock_and_claim_ids_never_collide_with_actor_ids():
    pytest.importorskip("azure.cosmos")
    container = _FakeCosmosContainer()
    store = _cosmos_store(container)
    tricky = ["\x1flock\x1fk", "actor-lock~k", "k~outbox-claim~b", "outbox-claim~k~b"]
    with store.acquire_distributed_lock("Worker", "k"):
        store.try_claim_batch("Worker", "k", "b", "owner", 60)
        for key in tricky:
            store.commit("Worker", key, ActorInstanceState({"key": key}), None)
        ids = [doc_id for _, doc_id in container.docs]
        assert len(ids) == len(set(ids)) == len(tricky) + 2
        assert sorted(e.key for e in store.load_all()) == sorted(tricky)


def test_cosmos_commit_is_fenced_by_the_actor_lease():
    pytest.importorskip("azure.cosmos")
    import time as _time
    from autoorg_core.actor_store import ActorLeaseLostError
    container = _FakeCosmosContainer()
    store = _cosmos_store(container, ttl=0.3)
    with store.acquire_distributed_lock("Worker", "k"):
        store.commit("Worker", "k", ActorInstanceState({"count": 1}), None)
        _time.sleep(0.4)  # the heartbeat keeps renewing after a fenced commit moved the lock's ETag
        with pytest.raises(TimeoutError):
            with _cosmos_store(container).acquire_distributed_lock("Worker", "k"):
                pass
        store.acknowledge("Worker", "k", "no-such-batch")  # unrelated writes still go through while fenced
    assert store.load_one("Worker", "k").state.fields == {"count": 1}

    stale = store.acquire_distributed_lock("Worker", "k")
    stale.__enter__()
    try:
        lock = next(d for d in container.docs.values() if d.get("kind") == "actor_lock")
        lock["expiresAtMs"] = 0
        lock["_etag"] = "stolen"
        with _cosmos_store(container).acquire_distributed_lock("Worker", "k"):
            _cosmos_store(container).commit("Worker", "k", ActorInstanceState({"count": 2}), None)
            with pytest.raises(ActorLeaseLostError):
                store.commit("Worker", "k", ActorInstanceState({"count": 99}), None)
            with pytest.raises(ActorLeaseLostError):
                store.commit("Worker", "k", ActorInstanceState({"count": 99}), None)
    finally:
        stale.__exit__(None, None, None)
    assert store.load_one("Worker", "k").state.fields == {"count": 2}


def test_table_threads_continue_long_documents_in_the_properties_dotnet_uses():
    pytest.importorskip("azure.data.tables")
    from azure.data.tables import UpdateMode
    from autoorg_core.backends.azure_storage import AzureTableThreadStore

    class Table:
        entity = {}

        def upsert_entity(self, entity, mode=UpdateMode.MERGE):
            self.entity = entity if mode == UpdateMode.REPLACE else {**self.entity, **entity}

        def get_entity(self, *_):
            return self.entity

    store = AzureTableThreadStore.__new__(AzureTableThreadStore)
    store._table, store._ttl = Table(), None
    long = [{"content": "a" * 70_000}]
    store.save("Agent", "k", long)
    parts = [store._table.entity[name] for name in ("SessionJson", "SessionJson__1", "SessionJson__2")]
    assert [len(part) for part in parts[:2]] == [30_000, 30_000] and json.loads("".join(parts)) == long
    assert store.load("Agent", "k") == long
    # A shorter document leaves nothing of the longer one behind.
    store.save("Agent", "k", [])
    assert store.load("Agent", "k") == [] and "SessionJson__1" not in store._table.entity


def test_dotnet_unsent_flag_does_not_follow_a_second_tool_across_handoff():
    from autoorg_core.actor_store import PersistedActorEntry
    from autoorg_core.outbox_retry import advance, apply_failure

    now = datetime.now(timezone.utc)
    batch = batch_for()
    batch["effects"] = [
        dict(kind="invoke_tool", tool_name="Pay", op_name="send", args={}, effect_id=k, idempotency_key=k)
        for k in ("first", "second")
    ]
    batch.update(never_sent=True, first_failed_at_utc=format_utc(now), attempts=1)
    state = ActorInstanceState({}, effect_ledger={"once:Pay.send"})
    original = serialize_actor_entry(PersistedActorEntry("Worker", "key", state, [batch]))
    entry = _deserialize_entry(original)
    pending = entry.pending_batches[0]
    advance(pending, 1)
    apply_failure(pending, BatchFailure("timeout after dispatch", now, None, effect=1))
    wire = serialize_actor_entry(entry)
    assert wire["state"] == original["state"]
    dead = wire["pending_batches"][0]
    assert dead["dead"] and dead["delivered_through"] == 1
    assert dead["effects"] == batch["effects"]
    assert "never_sent" not in dead  # ActorDeliveryBatch.FailedCall must expose the second call.


def test_dispatch_certainty_after_lost_checkpoint_and_requeue():
    from autoorg_core.outbox_retry import advance, apply_failure, clear_failure

    now = datetime.now(timezone.utc)
    batch = {}
    unsent = BatchFailure("before dispatch", now, now, effect=2, not_sent=True)
    apply_failure(batch, unsent)
    apply_failure(batch, BatchFailure("earlier replay", now, now, effect=1))
    advance(batch, 2)
    clear_failure(batch, keep_first=True)
    assert batch["never_sent"] and batch["first_failed_at_utc"] == format_utc(now)
    apply_failure(batch, BatchFailure("lost response", now, now, effect=2))
    apply_failure(batch, unsent)
    assert "never_sent" not in batch
    apply_failure(batch, BatchFailure("new effect", now, now, effect=3, not_sent=True))
    assert batch["never_sent"]
    clear_failure(batch)
    assert "never_sent" not in batch
