"""Durable ingress inbox: lane function, `autoorg.ingress.v1` codec, `[ingress]` bindings, local store contracts, and the
dispatcher (mirrors .NET `IngressInboxTests`)."""
from dataclasses import replace
import json
from pathlib import Path
import threading
import time

import pytest

from inbox_contract import assert_inbox_contract, entry
from autoorg_core.ingress_inbox import InboxAdmitDecision
from autoorg_core.bindings import (
    ActorStoreBindingEntry, IngressBindingEntry, IngressTargetEntry, OrgBindingsValidationError, parse_bindings,
    validate_against_bundle,
)
from autoorg_core.inbox_stores import (
    InMemoryInboxStore, JsonDirInboxStore, LocalInboxStore, SqliteInboxStore, create_inbox_store,
)
from autoorg_core.ingress_inbox import (
    IngressHandoff, IngressInbox, IngressInboxOptions, IngressRejectedError, IngressSubmission, InboxLimits, InboxOutcome,
    InboxOutput, InboxStatus, InboxTransition, decode_length_prefixed, derive_receipt_id, format_double_r, hash_receipt,
    agent_thread_key, ingress_lane, lane_target, now_ms, parse_entry, serialize_entry, sha256_hex, write_json,
)
from autoorg_core.kernel import OrgAclDeniedError, OrgEnvelope

ROOT = Path(__file__).resolve().parents[4]
VECTORS = json.loads((ROOT / "tests/fixtures/ingress/lane-vectors.json").read_text(encoding="utf-8"))


def vectors_ir():
    """The IR shape of the fixture's `aorg` source, from its `targets` description."""
    actors, agents = [], []
    for name, t in VECTORS["targets"].items():
        if t["kind"] in ("actor", "stateless_actor"):
            actors.append({"name": name, "isStateless": t["kind"] == "stateless_actor",
                           "keyBy": {"name": t["keyBy"]} if "keyBy" in t else None,
                           "handlers": [{"msgType": "Ping", "allowedSources": ["Client"]}]})
        else:
            agents.append({"name": name, "threadByField": t.get("threadBy"), "receives": ["Ask"]})
    return {"name": "LaneVectors", "actors": actors, "agents": agents, "roles": [{"name": "Ops"}]}


def ingress(table: dict) -> IngressBindingEntry:
    return parse_bindings({"ingress": table}).ingress


# ==================== lane function, codec, bindings ====================

def test_lane_function_matches_the_shared_golden_vectors():
    from autoorg_core.cluster import ClusterPeer, pick_owner
    from autoorg_core.kernel import actor_instance_key
    ir = vectors_ir()
    actors = {a["name"]: a for a in ir["actors"]}
    ring = [ClusterPeer("pod-a", "http://10.0.0.1:8080"), ClusterPeer("pod-b", "http://10.0.0.2:8080")]
    assert len(VECTORS["vectors"]) >= 25
    for v in VECTORS["vectors"]:
        def lane():
            return ingress_lane(ir, v["target"], v["payload"], v["envelopeId"], v["correlationId"])
        if v.get("error"):
            with pytest.raises(ValueError):
                lane()
        else:
            actual_lane = lane()
            assert actual_lane == v["lane"], v["name"]
            if "actorKey" in v:
                actual_key = actor_instance_key(actors[v["target"]], v["payload"])
                assert actual_key == v["actorKey"], v["name"]
                assert decode_length_prefixed(actual_lane)[2] == actual_key
                assert pick_owner(v["target"], actual_key, ring) == pick_owner(v["target"], v["actorKey"], ring)
    assert decode_length_prefixed("7:5:actor;1:x") == ["5:actor", "x"]
    assert lane_target("5:actor;5:Keyed;5:a;3:b") == "Keyed"
    assert lane_target("4:free;5:env-1") is None
    with pytest.raises(ValueError):
        decode_length_prefixed("9:short")


def test_agent_thread_key_falls_back_to_the_correlation_id_only_for_missing_or_blank_values():
    for value, expected in [(None, "corr"), ("", "corr"), (" \t", "corr"), ("\u00a0", "corr"),
                            (0, "0"), (False, "false"), (0.0, "0"), ("t-1", "t-1")]:
        assert agent_thread_key("t", {"t": value}, "corr") == expected
    assert agent_thread_key("t", {}, "corr") == "corr"
    assert agent_thread_key(None, {"t": 1}, "corr") is None and agent_thread_key(" ", {"t": 1}, "corr") is None
    assert [agent_thread_key("t", {"t": v}, "corr", str) for v in (0, False, 0.0, " ")] == ["0", "False", "0.0", "corr"]


@pytest.mark.parametrize("value,expected", [
    (1e20, "1E+20"), (1e-7, "1E-07"), (0.1, "0.1"), (1.0, "1"), (-0.0, "-0"), (1e15, "1000000000000000"),
    (1e16, "10000000000000000"), (1e17, "1E+17"), (1.2345678901234568e+20, "1.2345678901234568E+20"), (0.0001, "0.0001"),
    (1e-05, "1E-05"), (1.5e300, "1.5E+300"), (5e-324, "5E-324"), (123.456, "123.456"), (2.0 / 3 * 1e16, "6666666666666666"),
])
def test_floats_format_like_dotnet_round_trip(value, expected):
    assert format_double_r(value) == expected


def test_entry_codec_round_trips_the_canonical_fixture_and_rejects_unknown_schemas():
    raw = (ROOT / "tests/fixtures/persistence/ingress-v1.json").read_text(encoding="utf-8")
    e = parse_entry(raw)
    assert (e.scope, e.envelope.target, e.lane_key, e.lane_seq) == ("ExampleOrg", "Orders", "5:actor;6:Orders;4:o-17", 17)
    payload = e.envelope.payload
    assert type(payload["quantity"]) is int and type(payload["big"]) is int and type(payload["rounded"]) is float
    assert e.status == InboxStatus.HANDED_OFF
    assert e.admission.admitted_at_ms == 1797242400123
    assert json.loads(serialize_entry(e)) == json.loads(raw)
    assert parse_entry(serialize_entry(e)) == e
    assert '"rounded":3.0' in serialize_entry(e)
    with pytest.raises(ValueError, match="Unsupported inbox entry schema"):
        parse_entry(raw.replace("autoorg.ingress.v1", "autoorg.ingress.v2"))


def test_json_writer_escapes_exactly_like_system_text_json():
    text = "a\"b\\c<d>e&f'g+h`i\u00e9j\u6771k\n\t\r\b\f\u0001\u007f~\U0001F600 /"
    assert write_json({"s": text}) == (
        '{"s":"a\\u0022b\\\\c\\u003Cd\\u003Ee\\u0026f\\u0027g\\u002Bh\\u0060i\\u00E9j\\u6771k\\n\\t\\r\\b\\f\\u0001\\u007F~\\uD83D\\uDE00 /"}')
    ir = vectors_ir()
    key = '["a\\"b","<\u00e9>",1,1E+20,{"k":0.5}]'
    assert ingress_lane(ir, "Keyed", {"id": ["a\"b", "<\u00e9>", 1.0, 1e20, {"k": 0.5}]}, "e", "c") == \
        f"5:actor;5:Keyed;{len(key.encode('utf-8'))}:{key}"


def test_receipt_ids_are_a_truncated_hmac_under_the_scope_secret():
    rid = derive_receipt_id(bytes(range(32)), "Org", "env-1")
    assert rid.startswith("rcpt_") and len(rid) == 5 + 32
    assert rid == derive_receipt_id(bytes(range(32)), "Org", "env-1")
    assert rid != derive_receipt_id(bytes(range(32)), "Org2", "env-1")
    assert hash_receipt(rid) == sha256_hex(rid)


def test_ingress_bindings_validate_the_inbox_block_like_dotnet():
    full = {"ingress": {
        "inbox": "on", "mode": "async", "sync_wait_sec": 25, "max_prefer_wait_sec": 30, "lane_release": "completed",
        "max_lane_depth": 5, "max_depth": 50, "dispatch_concurrency": 4, "cascade_concurrency": 8, "lease_sec": 10,
        "max_attempts": 3, "retry_backoff_sec": [0.5, 20], "on_poison": "block_lane", "dedup_retention_hours": 2,
        "dead_retention_hours": 48, "require_idempotency_key": True, "accept_while_paused": True,
        "targets": {"Slow": {"max_concurrency": 2}},
    }}
    o = IngressInboxOptions.from_binding(ingress(full["ingress"]))
    assert (o.async_by_default, o.sync_wait_sec, o.max_prefer_wait_sec, o.release_at_handoff, o.max_lane_depth, o.max_depth) == \
        (True, 25.0, 30.0, False, 5, 50)
    assert (o.dispatch_concurrency, o.cascade_concurrency, o.lease_sec, o.max_attempts, o.retry_backoff_min_sec,
            o.retry_backoff_max_sec, o.block_lane_on_poison) == (4, 8, 10.0, 3, 0.5, 20.0, True)
    assert o.require_idempotency_key and o.target_max_concurrency == {"Slow": 2}
    assert o.dedup_retention_sec == 7200 and o.dead_retention_sec == 48 * 3600
    d = IngressInboxOptions.from_binding(IngressBindingEntry())
    assert (d.async_by_default, d.sync_wait_sec, d.release_at_handoff, d.max_lane_depth, d.max_depth, d.block_lane_on_poison) == \
        (False, None, True, 1000, 100_000, False)
    for bad in ({"inbox": "maybe"}, {"inbox": True}, {"mode": "fast"}, {"lane_release": "never"}, {"on_poison": "drop"},
                {"max_lane_depth": 0}, {"lease_sec": 0}, {"retry_backoff_sec": [5, 1]}, {"retry_backoff_sec": 3},
                {"require_idempotency_key": "yes"}, {"sync_wait_sec": -1}, {"bogus": 1},
                {"targets": {"X": {"lane_concurrency": 0}}}, {"targets": {"X": {"weight": 2}}}):
        with pytest.raises(OrgBindingsValidationError):
            ingress(bad)
    # lane_concurrency > 1 is allowed for reentrant actors and rejected for non-reentrant ones.
    reentrant_bundle = {"ir": {"decisions": [], "actors": [
        {"name": "Fast", "isReentrant": True, "keyBy": {"name": "id"}},
        {"name": "Serial", "isReentrant": False, "keyBy": {"name": "id"}},
    ]}}
    validate_against_bundle(parse_bindings({"ingress": {"targets": {"Fast": {"lane_concurrency": 4}}}}), reentrant_bundle)
    with pytest.raises(OrgBindingsValidationError):
        validate_against_bundle(parse_bindings({"ingress": {"targets": {"Serial": {"lane_concurrency": 2}}}}), reentrant_bundle)


def test_prefer_header_resolves_the_wait():
    sync = IngressInboxOptions.from_binding(ingress({"inbox": "on"}))
    assert sync.resolve_wait(None) == (None, None)
    assert sync.resolve_wait("respond-async") == (0.0, "respond-async")
    assert sync.resolve_wait("wait=5") == (5.0, "wait=5")
    assert sync.resolve_wait("wait=600") == (60.0, "wait=60")
    assert sync.resolve_wait("respond-async, wait=2") == (2.0, "respond-async, wait=2")
    assert sync.resolve_wait("wait=1.23456") == (1.23456, "wait=1.235")
    assert sync.resolve_wait("wait=abc") == (None, None)
    assert IngressInboxOptions.from_binding(ingress({"inbox": "on", "sync_wait_sec": 3})).resolve_wait("") == (3.0, None)
    assert IngressInboxOptions.from_binding(ingress({"inbox": "on", "mode": "async"})).resolve_wait(None) == (0.0, None)


def test_store_factory_follows_actors_and_fails_fast_for_unsupported_backends(tmp_path, caplog):
    from autoorg_core.inbox_stores import ensure_inbox_supported, inbox_enabled_for
    assert isinstance(create_inbox_store(ActorStoreBindingEntry(), tmp_path), InMemoryInboxStore)
    jd = create_inbox_store(ActorStoreBindingEntry("json_dir", "actors"), tmp_path)
    assert isinstance(jd, JsonDirInboxStore) and (tmp_path / "actors" / "_inbox" / "entries").is_dir()
    sq = create_inbox_store(ActorStoreBindingEntry("sqlite", "actors.db"), tmp_path)
    assert isinstance(sq, SqliteInboxStore)
    sq.close()
    for backend in ("postgres", "cosmos", "azure_table"):
        ensure_inbox_supported(ActorStoreBindingEntry(backend))
    plugin = ActorStoreBindingEntry("plugin_without_inbox")
    with pytest.raises(NotImplementedError, match="needs an inbox store"):
        create_inbox_store(plugin, tmp_path)
    with pytest.raises(NotImplementedError):
        inbox_enabled_for("on", plugin)
    assert not inbox_enabled_for("auto", plugin) and "synchronous ingress path" in caplog.text
    assert inbox_enabled_for("auto", ActorStoreBindingEntry()) and not inbox_enabled_for("off", ActorStoreBindingEntry())


def test_document_store_passes_the_inbox_contract_across_replicas():
    from autoorg_core.inbox_documents import DocumentInboxStore, InMemoryInboxDocumentStore
    docs = InMemoryInboxDocumentStore()
    assert_inbox_contract(DocumentInboxStore(docs), DocumentInboxStore(docs), "docs")
    a = DocumentInboxStore(docs)
    for scope in ("gone", "kept"):
        a.try_admit(entry(scope, "x1", "L"), InboxLimits(10, 10))
    assert a.delete_scope("gone") == 1 and a.get("gone", "x1") is None and a.get("kept", "x1") is not None


def test_document_store_holds_payloads_at_the_ingress_cap_within_one_table_entity():
    from autoorg_core.inbox_documents import DocumentInboxStore, InMemoryInboxDocumentStore
    from inbox_contract import assert_large_payloads
    docs = InMemoryInboxDocumentStore()
    assert_large_payloads(DocumentInboxStore(docs), DocumentInboxStore(docs), "big")
    assert docs.query() == []


def test_document_store_keeps_large_output_chunks_while_the_output_lives_and_purges_them_with_it():
    """.NET `DocumentStore_KeepsLargeOutputChunksWhileTheOutputLives_AndPurgesThemWithIt`."""
    from autoorg_core.inbox_documents import DocumentInboxStore, InMemoryInboxDocumentStore
    now = [1_700_000_000.0]
    docs = InMemoryInboxDocumentStore()
    store = DocumentInboxStore(docs, clock=lambda: now[0])
    text = "x" * (1024 * 1024 - 32)
    store.append_output("out", InboxOutput("o-1", "corr", "Echo", "Echoed", {"text": text}, int(now[0] * 1000), "root"))
    now[0] += 2 * 3600
    assert store.purge_expired(86400, 100) == 0
    assert store.list_outputs("out", "corr", 0)[0].payload["text"] == text
    now[0] += 2 * 86400
    assert store.purge_expired(86400, 100) == 1
    assert docs.query() == []


def _interleaving_docs(before_batch):
    from autoorg_core.inbox_documents import InMemoryInboxDocumentStore

    class Interleaving(InMemoryInboxDocumentStore):
        def try_batch(self, pk, ops):
            before_batch(ops)
            return super().try_batch(pk, ops)

    return Interleaving()


def test_document_store_capacity_rejection_keeps_the_index_of_a_concurrent_admission_of_the_same_envelope():
    """.NET `DocumentStore_CapacityRejection_KeepsTheIndexOfAConcurrentAdmissionOfTheSameEnvelope`."""
    from autoorg_core.inbox_documents import DocumentInboxStore
    e = entry("race", "dup-1", "L")
    rejected = []

    def before(ops):
        if not rejected and any(op[1] == DocumentInboxStore.entry_id("dup-1") for op in ops):
            rejected.append(second.try_admit(e, InboxLimits(0, 10)))

    docs = _interleaving_docs(before)
    first = DocumentInboxStore(docs)
    second = DocumentInboxStore(_plain_view(docs))
    assert first.try_admit(e, InboxLimits(10, 10)).decision == InboxAdmitDecision.ADMITTED
    assert rejected[0].decision == InboxAdmitDecision.LANE_FULL
    assert second.get("race", "dup-1") is not None
    assert second.find_by_receipt("race", e.receipt_id_sha256) is not None
    (claim,) = second.claim_lane_heads("race", "o", 1, 60)
    assert second.transition(claim, InboxTransition.HandOff(InboxOutcome.COMMITTED, "p"))
    assert second.complete("race", "dup-1", True, 3600)


def _plain_view(docs):
    """The same documents without the interleaving hook (another replica's connection)."""
    from autoorg_core.inbox_documents import InMemoryInboxDocumentStore

    class Plain:
        def read(self, pk, doc_id):
            return docs.read(pk, doc_id)

        def query(self, *args, **kwargs):
            return docs.query(*args, **kwargs)

        def try_batch(self, pk, ops):
            return InMemoryInboxDocumentStore.try_batch(docs, pk, ops)

    return Plain()


def test_document_store_capacity_rejection_drops_only_the_reservation_it_created():
    from autoorg_core.inbox_documents import DocumentInboxStore
    e = entry("own", "own-1", "L")
    lim = InboxLimits(1, 10)
    raced = []

    def before(ops):
        # Another lane entry lands between this admission's reservation and its lane write, filling the lane.
        if not raced and any(op[1] == DocumentInboxStore.entry_id("own-1") for op in ops):
            raced.append(DocumentInboxStore(_plain_view(docs)).try_admit(entry("own", "filler", "L"), lim))

    docs = _interleaving_docs(before)
    store = DocumentInboxStore(docs)
    assert store.try_admit(e, lim).decision == InboxAdmitDecision.LANE_FULL
    assert raced[0].decision == InboxAdmitDecision.ADMITTED
    assert docs.read(DocumentInboxStore.envelope_pk("own", "own-1"), "env") is None
    assert docs.read(DocumentInboxStore.receipt_pk("own", e.receipt_id_sha256), "rcpt") is None
    assert store.try_admit(entry("own", "own-1", "L", body="corrected"), InboxLimits(10, 10)).decision == InboxAdmitDecision.ADMITTED


@pytest.mark.parametrize("removal", ["delete", "purge"])
def test_document_store_delete_and_purge_keep_the_indexes_of_a_readmission_that_took_over_the_reservation(removal):
    """.NET `DocumentStore_DeleteAndPurge_KeepTheIndexesOfAReadmissionThatTookOverTheReservation`."""
    from autoorg_core.inbox_documents import DocumentInboxStore
    e = entry("readmit", "re-1", "L")
    readmitted = []
    hooked = []

    def before(ops):
        # The entry is gone, its indexes not yet: another replica admits the same envelope again in between.
        if hooked and not readmitted and any(op[0] == "delete" and op[1] == "env" for op in ops):
            readmitted.append(other.try_admit(e, InboxLimits(10, 10)))

    docs = _interleaving_docs(before)
    store = DocumentInboxStore(docs)
    other = DocumentInboxStore(_plain_view(docs))
    assert store.try_admit(e, InboxLimits(10, 10)).decision == InboxAdmitDecision.ADMITTED
    (claim,) = store.claim_lane_heads("readmit", "o", 1, 60)
    assert store.transition(claim, InboxTransition.HandOff(InboxOutcome.COMMITTED, "p"))
    assert store.complete("readmit", "re-1", True, 0)
    hooked.append(True)
    if removal == "delete":
        assert store.delete("readmit", "re-1")
    else:
        assert store.purge_expired(86400, 10) == 1
    assert readmitted[0].decision == InboxAdmitDecision.ADMITTED
    assert other.get("readmit", "re-1").status == InboxStatus.QUEUED
    assert other.find_by_receipt("readmit", e.receipt_id_sha256) is not None
    assert other.try_admit(e, InboxLimits(10, 10)).decision == InboxAdmitDecision.DUPLICATE


def test_entry_codec_keeps_non_ascii_and_html_characters_unescaped():
    e = entry("s", "u1", "L")
    e = replace(e, envelope=replace(e.envelope, payload={"t": "\u6771<&>'+\"\\\U0001F600\u0001"}))
    text = serialize_entry(e)
    assert '"t":"\u6771<&>\'+\\"\\\\\\uD83D\\uDE00\\u0001"' in text
    assert parse_entry(text) == e


def test_document_store_layout_matches_dotnet():
    """Golden layout shared with .NET `DocumentInboxStore` (`IngressInboxTests.DocumentStoreLayout_MatchesPython`)."""
    from autoorg_core.inbox_documents import DocumentInboxStore as D, split_utf16
    from autoorg_core.ingress_inbox import serialize_payload
    lk = "5:actor;5:Keyed;1:k"
    assert (D.lane_pk("Org", lk), D.lane_id(lk), D.slot_id(lk, 7), D.entry_id("env-1")) == (
        "b1ee7e9705a211e05e5433549e07f2b4|s07", "l:76245d6f720d664e636f7be8cecdc225",
        "q:76245d6f720d664e636f7be8cecdc225:9223372036854775800", "e:61ddabbff1eb14c794985b3ff77ff0b7")
    assert (D.envelope_pk("Org", "env-1"), D.receipt_pk("Org", "abc"), D.output_pk("Org", "corr"), D.secret_pk("Org")) == (
        "b1ee7e9705a211e05e5433549e07f2b4|e|61ddabbff1eb14c794985b3ff77ff0b7",
        "b1ee7e9705a211e05e5433549e07f2b4|r|ba7816bf8f01cfea414140de5dae2223",
        "b1ee7e9705a211e05e5433549e07f2b4|o|84bae4db933bb6e48e3de43849eab73c", "b1ee7e9705a211e05e5433549e07f2b4|k")
    assert D.slot_id(lk, 8) < D.slot_id(lk, 7)
    assert (D.payload_pk("Org", "env-1"), D.payload_chunk_id("ab", 3)) == (
        "b1ee7e9705a211e05e5433549e07f2b4|p|61ddabbff1eb14c794985b3ff77ff0b7", "p:ab:0003")
    assert D.output_payload_pk("Org", "env-1") == "b1ee7e9705a211e05e5433549e07f2b4|op|61ddabbff1eb14c794985b3ff77ff0b7"
    assert split_utf16("aaa\U0001F600b", 4) == ["aaa", "\U0001F600b"]
    payload_json = serialize_payload({"t": "\u6771<&>'+\"\\\U0001F600", "f": 1.0, "n": 2})
    assert payload_json == '{"t":"\u6771<&>\'+\\"\\\\\\uD83D\\uDE00","f":1.0,"n":2}'
    assert sha256_hex(payload_json)[:32] == "99e78cca028929cae68d16ecb2eacbde"


# ==================== store contracts ====================

def test_in_memory_store_passes_the_inbox_contract():
    store = InMemoryInboxStore()
    assert_inbox_contract(store, store, "mem")


def _assert_restart(store, reopen):
    scope = "restart"
    for i in ("r1", "r2", "r3"):
        store.try_admit(entry(scope, i, "L"), InboxLimits(10, 10))
    r1 = store.try_claim_lane(scope, "L", "o", 300)
    assert store.transition(r1, InboxTransition.HandOff(InboxOutcome.COMMITTED, "p"))
    store.try_claim_lane(scope, "L", "o", 300)
    secret = store.get_scope_secret(scope)
    store.append_output(scope, InboxOutput("o1", "corr-r1", "S", "Done", {}, 1))
    store.close()

    reopened = reopen()
    assert reopened.get(scope, "r1").status == InboxStatus.HANDED_OFF
    crashed = reopened.try_claim_lane(scope, "L", "o2", 300)
    assert (crashed.entry.envelope_id, crashed.entry.attempts) == ("r2", 2)
    assert reopened.lane_position(scope, "r3") == 1
    assert reopened.get_scope_secret(scope) == secret
    assert len(reopened.list_outputs(scope, "corr-r1", 0)) == 1
    assert reopened.get("contract-dead", "s1").status == InboxStatus.DEAD
    assert reopened.stats("contract-gc").lanes == 0
    assert reopened.stats(scope).lanes == 1
    assert reopened.try_admit(entry("contract-reuse", "k4", "K"), InboxLimits(10, 10)).entry.lane_seq == 4
    reopened.close()


def test_json_dir_store_passes_the_inbox_contract_and_survives_restart(tmp_path):
    store = JsonDirInboxStore(tmp_path / "_inbox")
    assert_inbox_contract(store, store, "contract")
    _assert_restart(store, lambda: JsonDirInboxStore(tmp_path / "_inbox"))


def test_sqlite_store_passes_the_inbox_contract_and_survives_restart(tmp_path):
    store = SqliteInboxStore(tmp_path / "actors.db")
    assert_inbox_contract(store, store, "contract")
    _assert_restart(store, lambda: SqliteInboxStore(tmp_path / "actors.db"))


def test_json_dir_store_files_match_the_dotnet_layout(tmp_path):
    store = JsonDirInboxStore(tmp_path)
    store.try_admit(entry("S", "e1", "L"), InboxLimits(10, 10))
    name = sha256_hex("1:S;2:e1")[:40] + ".json"
    assert parse_entry((tmp_path / "entries" / name).read_text(encoding="utf-8")).envelope_id == "e1"
    lane = json.loads((tmp_path / "lanes" / (sha256_hex("1:S;1:L")[:40] + ".json")).read_text(encoding="utf-8"))
    assert lane == {"scope": "S", "laneKey": "L", "head": 1, "tail": 1, "epoch": 0, "blocked": False}


class _FailingWrites(LocalInboxStore):
    capabilities = "durable;single-writer;push-wakeup;fifo:strict"

    def __init__(self):
        super().__init__()
        self.fail: set[str] = set()
        self.persisted_secret = None

    def _persist_entry(self, e):
        if "entry" in self.fail:
            raise OSError("disk full")

    def _persist_output(self, scope, output):
        if "output" in self.fail:
            raise OSError("disk full")

    def _persist_secret(self, scope, secret):
        if "secret" in self.fail:
            raise OSError("disk full")
        self.persisted_secret = secret


def test_local_store_caches_nothing_whose_write_failed():
    store = _FailingWrites()
    store.fail = {"entry"}
    with pytest.raises(OSError):
        store.try_admit(entry("S", "e1", "L"), InboxLimits(10, 10))
    assert store.get("S", "e1") is None
    assert (store.stats("S").depth, store.stats("S").lanes) == (0, 0)
    store.fail = set()
    assert store.try_admit(entry("S", "e1", "L"), InboxLimits(10, 10)).decision == InboxAdmitDecision.ADMITTED

    claim = store.try_claim_lane("S", "L", "o", 60)
    store.fail = {"entry"}
    with pytest.raises(OSError):
        store.transition(claim, InboxTransition.HandOff(InboxOutcome.COMMITTED, "p"))
    with pytest.raises(OSError):
        store.transition(claim, InboxTransition.Dead("x", True, 3600))
    assert store.get("S", "e1").status == InboxStatus.LEASED
    store.fail = set()
    assert store.transition(claim, InboxTransition.HandOff(InboxOutcome.COMMITTED, "p"))

    output = InboxOutput("o1", "corr", "S", "Done", {}, 1)
    store.fail = {"output"}
    with pytest.raises(OSError):
        store.append_output("S", output)
    assert store.list_outputs("S", "corr", 0) == []
    store.fail = set()
    store.append_output("S", output)
    assert len(store.list_outputs("S", "corr", 0)) == 1

    store.fail = {"secret"}
    with pytest.raises(OSError):
        store.get_scope_secret("S")
    store.fail = set()
    secret = store.get_scope_secret("S")
    assert secret == store.persisted_secret == store.get_scope_secret("S")


@pytest.mark.parametrize("crash_at", ["lane", "entry"])
def test_json_dir_block_lane_survives_a_crash_between_the_lane_and_entry_writes(tmp_path, crash_at):
    class CrashOnDeadEntry(JsonDirInboxStore):
        def _persist_entry(self, e):
            if crash_at == "entry" and e.status == InboxStatus.DEAD:
                raise OSError("crash")
            super()._persist_entry(e)

        def _persist_lane(self, lane):
            if crash_at == "lane" and lane.blocked:
                raise OSError("crash")
            super()._persist_lane(lane)

    store = JsonDirInboxStore(tmp_path)
    for i in ("p1", "p2"):
        store.try_admit(entry("S", i, "L"), InboxLimits(10, 10))
    claim = store.try_claim_lane("S", "L", "o", 300)
    assert store.transition(claim, InboxTransition.Dead("boom", True, 3600))
    assert JsonDirInboxStore(tmp_path).try_claim_lane("S", "L", "o2", 300) is None

    crash_dir = tmp_path / "crash"
    crashing = CrashOnDeadEntry(crash_dir)
    for i in ("p1", "p2"):
        crashing.try_admit(entry("S", i, "L"), InboxLimits(10, 10))
    claim = crashing.try_claim_lane("S", "L", "o", 300)
    with pytest.raises(OSError):
        crashing.transition(claim, InboxTransition.Dead("boom", True, 3600))
    again = JsonDirInboxStore(crash_dir).try_claim_lane("S", "L", "o2", 300)
    assert (again.entry.envelope_id, again.entry.attempts) == ("p1", 2)


class _FailingCommits:
    def __init__(self, inner):
        self.inner = inner
        self.fail = False

    def commit(self):
        if self.fail:
            import sqlite3
            raise sqlite3.OperationalError("disk I/O error")
        self.inner.commit()

    def __getattr__(self, name):
        return getattr(self.inner, name)


def test_sqlite_store_reloads_its_cache_when_a_transaction_rolls_back(tmp_path):
    store = SqliteInboxStore(tmp_path / "actors.db")
    conn = store._conn = _FailingCommits(store._conn)
    store.try_admit(entry("S", "e1", "L"), InboxLimits(10, 10))
    claim = store.try_claim_lane("S", "L", "o", 60)

    conn.fail = True
    for op in (lambda: store.try_admit(entry("S", "e2", "L"), InboxLimits(10, 10)),
               lambda: store.transition(claim, InboxTransition.HandOff(InboxOutcome.COMMITTED, "p")),
               lambda: store.append_output("S", InboxOutput("o1", "corr", "S", "Done", {}, 1)),
               lambda: store.get_scope_secret("other")):
        with pytest.raises(Exception):
            op()
    conn.fail = False
    assert store.get("S", "e2") is None
    assert store.get("S", "e1").status == InboxStatus.LEASED
    assert store.list_outputs("S", "corr", 0) == []
    assert store.transition(claim, InboxTransition.HandOff(InboxOutcome.COMMITTED, "p"))
    secret = store.get_scope_secret("other")
    store.close()
    reopened = SqliteInboxStore(tmp_path / "actors.db")
    assert reopened.get("S", "e1").status == InboxStatus.HANDED_OFF and reopened.get("S", "e2") is None
    assert reopened.get_scope_secret("other") == secret
    reopened.close()


# ==================== dispatcher ====================

class FakeEngine:
    def __init__(self, handler=None):
        self.ir = vectors_ir()
        self.bundle = {"orgName": "LaneVectors", "lawSha256": "law", "contractSha256": "contract"}
        self.on_external_output = None
        self.handler = handler or (lambda env: IngressHandoff(InboxOutcome.COMMITTED))
        self.events: list[str] = []
        self.submits: list[tuple[str, bool]] = []
        self.delivered: list[IngressHandoff] = []
        self.deliver = None
        self._lock = threading.Lock()

    def submit_external_with_handoff(self, env, await_forwarded_cascade=False):
        with self._lock:
            self.submits.append((env.envelope_id, await_forwarded_cascade))
        return self.handler(env)

    def deliver_pending(self, handoff, await_forwarded_cascade=False):
        self.delivered.append(handoff)
        if self.deliver is not None:
            self.deliver(handoff)
        return []

    def record_ingress_event(self, correlation_id, kind, detail):
        with self._lock:
            self.events.append(kind)


def admit(inbox, envelope_id, key, body="b", target="Keyed", msg_type="Ping", sender="Client"):
    env = OrgEnvelope(envelope_id, f"c-{envelope_id}", sender, target, msg_type, {"id": key})
    return inbox.admit(IngressSubmission(env, sha256_hex(body), "pod"))


def eventually(condition, what, timeout=10.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if condition():
            return
        time.sleep(0.02)
    assert condition(), f"timed out waiting for {what}"


def test_invalid_id_is_refused_before_inbox_admission():
    engine = FakeEngine()
    engine.ir["messages"] = [{"name": "Ping", "fields": [{"name": "id", "typeName": "Id"}]}]
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on"})) as inbox:
        with pytest.raises(IngressRejectedError) as error:
            admit(inbox, "A-1", "")
        assert (error.value.status_code, error.value.code) == (400, "invalid_payload")
        for correlation in (None, "", "  ", 7):
            env = OrgEnvelope("A-1", correlation, "Client", "Keyed", "Ping", {"id": "K"})
            with pytest.raises(IngressRejectedError) as error:
                inbox.admit(IngressSubmission(env, sha256_hex("b"), "pod"))
            assert (error.value.status_code, error.value.code) == (400, "invalid_payload")
        assert not admit(inbox, "A-1", "K").duplicate


def test_dispatcher_runs_lanes_in_fifo_order_one_at_a_time_and_lanes_in_parallel():
    order: dict[str, list[str]] = {}
    running: dict[str, int] = {}
    max_per_key = [0]
    both_heads = threading.Barrier(2, timeout=10)
    lock = threading.Lock()

    def handler(env):
        key = env.payload["id"]
        with lock:
            running[key] = running.get(key, 0) + 1
            max_per_key[0] = max(max_per_key[0], running[key])
            order.setdefault(key, []).append(env.envelope_id)
        if env.envelope_id in ("K-0", "L-0"):
            both_heads.wait()
        time.sleep(0.005)
        with lock:
            running[key] -= 1
        return IngressHandoff(InboxOutcome.COMMITTED)

    engine = FakeEngine(handler)
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on", "dispatch_concurrency": 4})) as inbox:
        for i in range(6):
            admit(inbox, f"K-{i}", "K")
            admit(inbox, f"L-{i}", "L")
        inbox.start()
        for i in range(6):
            for key in ("K", "L"):
                assert inbox.wait_for_terminal(f"{key}-{i}", 15).status == InboxStatus.COMPLETED
    assert order["K"] == [f"K-{i}" for i in range(6)] and order["L"] == [f"L-{i}" for i in range(6)]
    assert max_per_key[0] == 1
    assert "INGRESS_QUEUED" in engine.events and "INGRESS_HANDOFF" in engine.events


class SlowClaims(InMemoryInboxStore):
    """Claims take a moment, widening the window between a dispatcher's capacity check and its claim."""

    def try_claim_lane(self, scope, lane_key, owner, lease_sec):
        time.sleep(0.05)
        return super().try_claim_lane(scope, lane_key, owner, lease_sec)

    def claim_lane_heads(self, scope, owner, max_count, lease_sec, excluded_targets=None):
        time.sleep(0.05)
        return super().claim_lane_heads(scope, owner, max_count, lease_sec, excluded_targets)


def _concurrency_probe():
    lock = threading.Lock()
    state = {"running": 0, "max": 0}

    def handler(env):
        with lock:
            state["running"] += 1
            state["max"] = max(state["max"], state["running"])
        time.sleep(0.1)
        with lock:
            state["running"] -= 1
        return IngressHandoff(InboxOutcome.COMMITTED)

    return FakeEngine(handler), state


def test_dispatcher_inline_and_loop_claims_share_the_reserved_slots_under_concurrent_admissions():
    engine, state = _concurrency_probe()
    with IngressInbox(engine, SlowClaims(), ingress({"inbox": "on", "dispatch_concurrency": 1})) as inbox:
        inbox.start()
        threads = [threading.Thread(target=admit, args=(inbox, f"A-{i}", f"K{i}")) for i in range(8)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        for i in range(8):
            assert inbox.wait_for_terminal(f"A-{i}", 20).status == InboxStatus.COMPLETED
        assert state["max"] == 1
        eventually(lambda: inbox.dispatcher.dispatching == 0, "every reserved slot to be returned")


def test_dispatcher_claim_batches_never_exceed_a_targets_remaining_capacity():
    engine, state = _concurrency_probe()
    cfg = ingress({"inbox": "on", "dispatch_concurrency": 16, "targets": {"Keyed": {"max_concurrency": 1}}})
    with IngressInbox(engine, InMemoryInboxStore(), cfg) as inbox:
        for i in range(6):
            admit(inbox, f"B-{i}", f"K{i}")
        inbox.start()
        for i in range(6):
            assert inbox.wait_for_terminal(f"B-{i}", 20).status == InboxStatus.COMPLETED
    assert state["max"] == 1


def test_dispatcher_inline_path_honors_the_cap_of_a_free_lanes_target():
    engine, state = _concurrency_probe()
    cfg = ingress({"inbox": "on", "dispatch_concurrency": 16, "targets": {"Free": {"max_concurrency": 1}}})
    with IngressInbox(engine, InMemoryInboxStore(), cfg) as inbox:
        inbox.start()
        for i in range(6):
            admit(inbox, f"F-{i}", f"F{i}", target="Free")
        for i in range(6):
            assert inbox.wait_for_terminal(f"F-{i}", 20).status == InboxStatus.COMPLETED
    assert state["max"] == 1


class StalledRenewals(LocalInboxStore):
    """An in-memory store whose lease renewals block until released, simulating a dispatcher stalled past its lease."""
    capabilities = "single-process;push-wakeup;fifo:strict"

    def __init__(self):
        super().__init__()
        self.resume = threading.Event()

    def renew(self, claim, lease_sec):
        self.resume.wait(10)
        return super().renew(claim, lease_sec)


def test_dispatcher_is_fenced_out_after_a_takeover_and_never_moves_the_new_holders_head():
    entered, release = threading.Event(), threading.Event()

    def handler(env):
        entered.set()
        release.wait(10)
        return IngressHandoff(InboxOutcome.COMMITTED, executed_pod="stale-pod")

    engine = FakeEngine(handler)
    store = StalledRenewals()
    with IngressInbox(engine, store, ingress({"inbox": "on", "lease_sec": 0.3, "dispatch_concurrency": 1})) as inbox:
        inbox.start()
        admitted = admit(inbox, "F-1", "K")
        assert entered.wait(5)
        time.sleep(0.5)
        takeover = store.try_claim_lane(inbox.scope, admitted.entry.lane_key, "other-pod", 30)
        assert takeover is not None and takeover.entry.attempts == 2
        release.set()
        store.resume.set()
        eventually(lambda: "INGRESS_LEASE_LOST" in engine.events, "the stale dispatcher to be fenced out")
        assert store.get(inbox.scope, "F-1").status == InboxStatus.LEASED
        assert store.transition(takeover, InboxTransition.HandOff(InboxOutcome.DUPLICATE_IGNORED, "other-pod"))
        final = store.get(inbox.scope, "F-1")
        assert (final.status, final.executed_pod) == (InboxStatus.HANDED_OFF, "other-pod")


@pytest.mark.parametrize("on_poison", ["skip", "block_lane"])
def test_dispatcher_retries_with_backoff_then_dead_letters_per_poison_policy(on_poison):
    attempts: dict[str, int] = {}

    def handler(env):
        attempts[env.envelope_id] = attempts.get(env.envelope_id, 0) + 1
        if env.envelope_id == "poison":
            raise OSError("transient store failure")
        return IngressHandoff(InboxOutcome.COMMITTED)

    engine = FakeEngine(handler)
    cfg = ingress({"inbox": "on", "max_attempts": 3, "retry_backoff_sec": [0.05, 0.1], "on_poison": on_poison})
    with IngressInbox(engine, InMemoryInboxStore(), cfg) as inbox:
        admit(inbox, "poison", "K")
        admit(inbox, "next", "K")
        inbox.start()
        dead = inbox.wait_for_terminal("poison", 15)
        assert (dead.status, dead.attempts, dead.outcome) == (InboxStatus.DEAD, 3, InboxOutcome.INTERNAL_ERROR)
        assert "transient store failure" in dead.last_error
        assert attempts["poison"] == 3
        assert "INGRESS_RETRY" in engine.events and "INGRESS_DEAD" in engine.events
        if on_poison == "skip":
            assert inbox.wait_for_terminal("next", 10).status == InboxStatus.COMPLETED
        else:
            time.sleep(0.4)
            assert inbox.store.get(inbox.scope, "next").status == InboxStatus.QUEUED
            assert inbox.store.requeue(inbox.scope, "poison")
            dead_again = inbox.wait_for_terminal("poison", 15)
            assert dead_again.status == InboxStatus.DEAD
            assert inbox.store.delete(inbox.scope, "poison")
            inbox.dispatcher.signal()
            assert inbox.wait_for_terminal("next", 10).status == InboxStatus.COMPLETED


def test_dispatcher_fails_non_retryable_violations_without_retrying():
    def handler(env):
        raise OrgAclDeniedError("Routing ACL deny: nope")

    engine = FakeEngine(handler)
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on"})) as inbox:
        admit(inbox, "acl", "K")
        admit(inbox, "budget", "B")
        admit(inbox, "spoof", "S", sender="Ops")
        engine.handler = lambda env: (_ for _ in ()).throw(
            PermissionError("Budget 'Cap' exceeded") if env.envelope_id == "budget" else OrgAclDeniedError("Routing ACL deny"))
        inbox.start()
        acl = inbox.wait_for_terminal("acl", 10)
        assert (acl.status, acl.outcome, acl.attempts) == (InboxStatus.FAILED, InboxOutcome.ACL_DENIED, 1)
        assert inbox.wait_for_terminal("budget", 10).outcome == InboxOutcome.BUDGET_EXCEEDED
        spoof = inbox.wait_for_terminal("spoof", 10)
        assert (spoof.status, spoof.outcome) == (InboxStatus.FAILED, InboxOutcome.ACL_DENIED)
        assert IngressInbox.terminal_status_code(acl) == 422
        assert "spoof" not in [s for s, _ in engine.submits]


@pytest.mark.parametrize("lane_release, skipped, incomplete", [
    ("handoff", False, False), ("handoff", True, False), ("handoff", False, True),
    ("completed", False, False), ("completed", True, False)])
def test_dispatcher_claims_complete_outputs_only_when_this_call_delivered_the_whole_cascade(lane_release, skipped, incomplete):
    engine = FakeEngine(lambda env: IngressHandoff(InboxOutcome.COMMITTED, root_envelope_id=env.envelope_id, incomplete=incomplete))

    def deliver(handoff):
        if skipped:
            handoff.incomplete = True

    engine.deliver = deliver
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on", "lane_release": lane_release})) as inbox:
        admit(inbox, "H-1", "K")
        inbox.start()
        eventually(lambda: inbox.store.get(inbox.scope, "H-1").status == InboxStatus.COMPLETED, "completion")
        assert inbox.store.get(inbox.scope, "H-1").outputs_complete is (not skipped and not incomplete)


def test_dispatcher_sweep_leaves_a_live_cascade_and_completes_an_abandoned_one():
    release = threading.Event()
    engine = FakeEngine(lambda env: IngressHandoff(InboxOutcome.COMMITTED, root_envelope_id=env.envelope_id))

    def deliver(handoff):
        if handoff.root_envelope_id != "live":
            raise RuntimeError("deliverer crashed")
        release.wait(10)

    engine.deliver = deliver
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on", "lease_sec": 0.3})) as inbox:
        inbox.dispatcher.handoff_sweep_age_sec = 0.05
        inbox.dispatcher.housekeeping_interval_sec = 0.05
        admit(inbox, "live", "K")
        admit(inbox, "abandoned", "L")
        inbox.start()
        swept = inbox.wait_for_terminal("abandoned", 10)
        assert (swept.status, swept.outputs_complete) == (InboxStatus.COMPLETED, False)
        time.sleep(1.0)
        assert inbox.store.get(inbox.scope, "live").status == InboxStatus.HANDED_OFF
        release.set()
        done = inbox.wait_for_terminal("live", 10)
        assert (done.status, done.outputs_complete) == (InboxStatus.COMPLETED, True)


def test_inbox_receipts_return_only_outputs_attributed_to_the_entry():
    def handler(env):
        engine.on_external_output({"envelope_id": f"out-{env.envelope_id}", "correlation_id": env.correlation_id,
                                   "sender": "Keyed", "msg_type": "Done", "payload": {"id": env.payload["id"]},
                                   "root_envelope_id": env.envelope_id})
        return IngressHandoff(InboxOutcome.COMMITTED, root_envelope_id=env.envelope_id)

    engine = FakeEngine(handler)
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on"})) as inbox:
        inbox.start()
        admitted = []
        for i, key in ((1, "A"), (2, "B")):
            env = OrgEnvelope(f"e-{i}", "shared", "Client", "Keyed", "Ping", {"id": key})
            admitted.append(inbox.admit(IngressSubmission(env, sha256_hex(key), "pod")))
            assert inbox.wait_for_terminal(f"e-{i}", 10).status == InboxStatus.COMPLETED
        for a, key in zip(admitted, ("A", "B")):
            receipt = inbox.receipt(inbox.find_by_receipt(a.receipt_id), a.receipt_id)
            assert [o["payload"]["id"] for o in receipt["externalOutputs"]] == [key] and receipt["outputsComplete"] is True
        inbox.store.append_output(inbox.scope, InboxOutput("reaped", "shared", "Keyed", "Done", {"id": "A"}, now_ms()))
        receipt = inbox.receipt(inbox.find_by_receipt(admitted[0].receipt_id), admitted[0].receipt_id)
        assert [o["payload"]["id"] for o in receipt["externalOutputs"]] == ["A"] and receipt["outputsComplete"] is False


@pytest.mark.parametrize("lane_release", ["handoff", "completed"])
def test_dispatcher_fails_a_root_the_receivers_budget_refused(lane_release):
    engine = FakeEngine(lambda env: IngressHandoff(InboxOutcome.BUDGET_EXCEEDED))
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on", "lane_release": lane_release})) as inbox:
        admitted = admit(inbox, "over", "K")
        inbox.start()
        failed = inbox.wait_for_terminal("over", 10)
        assert (failed.status, failed.outcome, failed.attempts) == (InboxStatus.FAILED, InboxOutcome.BUDGET_EXCEEDED, 1)
        assert IngressInbox.terminal_status_code(failed) == 422
        # A budget handoff with no pending tool outputs retains its null response.
        assert inbox.receipt(failed, admitted.receipt_id)["outputsComplete"] is None
        assert IngressInbox.public_error(failed) == "Budget exceeded for correlation 'c-over' at 'Keyed'."


def test_unmarked_peer_422_remains_a_contract_violation():
    from autoorg_core.cluster import ClusterPeer, OrgClusterRouter
    from autoorg_core.ingress import OrgHttpIngressServer

    def reject(fwd, inbox):
        raise RuntimeError("The payload mentions budget_exceeded, but violates a contract")

    owner = FakeEngine()
    owner.deliver_forwarded = reject
    with OrgHttpIngressServer(owner, cluster_secret="test-secret", inbox_binding=IngressBindingEntry(inbox="off")) as server:
        router = OrgClusterRouter("ingress", "http://127.0.0.1:1", cluster_secret="test-secret",
                                  static_peers=[ClusterPeer("owner", server.base_url)])
        engine = FakeEngine(lambda env: router.route_or_forward(env.target, "K", vars(env), "ingress"))
        with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on", "lane_release": "completed"})) as inbox:
            admitted = admit(inbox, "ordinary", "K")
            inbox.start()
            failed = inbox.wait_for_terminal("ordinary", 10)
            assert (failed.status, failed.outcome, failed.attempts) == (InboxStatus.FAILED, InboxOutcome.CONTRACT_VIOLATION, 1)
            assert inbox.receipt(failed, admitted.receipt_id)["outputsComplete"] is None


def test_dispatcher_releases_unfinished_leases_on_shutdown_so_a_peer_takes_over_at_once():
    entered, release = threading.Event(), threading.Event()

    def handler(env):
        entered.set()
        release.wait(10)
        return IngressHandoff(InboxOutcome.COMMITTED)

    store = InMemoryInboxStore()
    inbox = IngressInbox(FakeEngine(handler), store, ingress({"inbox": "on"}))
    inbox.start()
    admit(inbox, "S-1", "K")
    assert entered.wait(5)
    inbox.stop(0.2)
    assert store.get(inbox.scope, "S-1").status == InboxStatus.QUEUED
    peer = store.try_claim_lane(inbox.scope, store.get(inbox.scope, "S-1").lane_key, "peer", 30)
    assert peer is not None and peer.entry.attempts == 2
    with pytest.raises(IngressRejectedError) as rejected:
        admit(inbox, "S-2", "K")
    assert (rejected.value.status_code, rejected.value.code) == (503, IngressRejectedError.SHUTTING_DOWN)
    release.set()
    inbox.close()


class SharedMemoryInboxStore(InMemoryInboxStore):
    capabilities = "durable;multi-writer;push-wakeup;fifo:strict"


@pytest.mark.parametrize("lane_release,shared,expect_await", [("handoff", False, True), ("completed", True, True), ("handoff", True, False)])
def test_dispatcher_awaits_forwarded_cascades_unless_an_owner_can_complete_the_shared_entry(lane_release, shared, expect_await):
    engine = FakeEngine()
    store = SharedMemoryInboxStore() if shared else InMemoryInboxStore()
    with IngressInbox(engine, store, ingress({"inbox": "on", "lane_release": lane_release})) as inbox:
        admit(inbox, "A-1", "K")
        inbox.start()
        assert inbox.wait_for_terminal("A-1", 10).status == InboxStatus.COMPLETED
    assert engine.submits == [("A-1", expect_await)]


def test_dispatcher_leaves_an_owner_drained_root_handed_off_until_the_owner_completes_it():
    engine = FakeEngine(lambda env: IngressHandoff(InboxOutcome.COMMITTED, executed_pod="owner-pod", cascade_on_owner=True))
    store = SharedMemoryInboxStore()
    with IngressInbox(engine, store, ingress({"inbox": "on"}), pod_id="ingress-pod") as public, \
            IngressInbox(FakeEngine(), store, ingress({"inbox": "on"}), pod_id="owner-pod") as owner:
        admit(public, "R-1", "K")
        public.start()
        eventually(lambda: store.get(public.scope, "R-1").status == InboxStatus.HANDED_OFF, "the handoff")
        assert engine.submits == [("R-1", False)]
        time.sleep(0.3)
        assert public.wait_for_terminal("R-1", 0.2).status == InboxStatus.HANDED_OFF
        assert "INGRESS_CASCADE_ON_OWNER" in engine.events
        assert owner.complete_forwarded_root("R-1")
        done = public.wait_for_terminal("R-1", 10)
        assert (done.status, done.outputs_complete, done.executed_pod) == (InboxStatus.COMPLETED, True, "owner-pod")
        assert not owner.complete_forwarded_root("R-1")
        assert not owner.complete_forwarded_root("unknown")


def test_inbox_logs_outputs_from_the_engine_hook_and_rejects_conflicts_and_full_lanes():
    engine = FakeEngine()
    calls = []
    engine.on_external_output = calls.append
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on", "max_lane_depth": 2, "max_depth": 3})) as inbox:
        first = admit(inbox, "O-1", "K")
        assert not first.duplicate and first.lane_position == 0
        assert first.receipt_id == inbox.receipt_id_for("O-1")
        again = admit(inbox, "O-1", "K")
        assert again.duplicate and again.receipt_id == first.receipt_id
        with pytest.raises(IngressRejectedError) as conflict:
            admit(inbox, "O-1", "K", body="other")
        assert (conflict.value.status_code, conflict.value.code, conflict.value.retry_after_sec) == (409, "idempotency_conflict", None)
        admit(inbox, "O-2", "K")
        with pytest.raises(IngressRejectedError) as full:
            admit(inbox, "O-3", "K")
        assert (full.value.status_code, full.value.code) == (429, "lane_full") and full.value.retry_after_sec >= 1
        admit(inbox, "O-4", "M")
        with pytest.raises(IngressRejectedError) as scope_full:
            admit(inbox, "O-5", "N")
        assert (scope_full.value.status_code, scope_full.value.code) == (503, "scope_full")

        engine.on_external_output({"envelope_id": "out-1", "correlation_id": "c-O-1", "sender": "Keyed", "msg_type": "Done",
                                   "payload": {"n": 1}, "root_envelope_id": "O-1"})
        assert len(calls) == 1
        e = inbox.store.get(inbox.scope, "O-1")
        assert [(o.sender, o.msg_type, o.payload) for o in inbox.outputs_for(e)] == [("Keyed", "Done", {"n": 1})]
        assert inbox.find_by_receipt(first.receipt_id).envelope_id == "O-1"
        assert inbox.find_by_receipt("nope") is None
        receipt = inbox.receipt(e, first.receipt_id)
        assert (receipt["status"], receipt["lanePosition"], receipt["outputsComplete"]) == ("queued", 0, None)
    assert engine.on_external_output == calls.append


def test_dispatcher_registers_parked_approval_gates_and_hands_off_pending_batches():
    batch = {"batch_id": "b1", "correlation_id": "c-G-1"}
    parked = {"__interrupt__": ["gate"]}
    engine = FakeEngine(lambda env: IngressHandoff(InboxOutcome.COMMITTED, [("Keyed", "K", batch)]))
    engine.deliver_pending = lambda handoff, await_forwarded_cascade=False: (engine.delivered.append(handoff), [parked, {}])[1]
    seen = []
    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on"})) as inbox:
        inbox.on_interrupt = lambda corr, res: seen.append((corr, res))
        admit(inbox, "G-1", "K")
        inbox.start()
        assert inbox.wait_for_terminal("G-1", 10).status == InboxStatus.COMPLETED
    assert engine.delivered[0].pending == [("Keyed", "K", batch)]
    assert seen == [("c-G-1", parked)]


def test_issue58_reentrant_lane_concurrency_and_exact_depth_and_env_overrides(monkeypatch):
    ir = {"actors": [{"name": "Fast", "isReentrant": True, "keyBy": {"name": "id"}}]}
    lanes = {ingress_lane(ir, "Fast", {"id": "K1"}, f"env-{i}", "C1", lane_concurrency=4) for i in range(20)}
    assert 1 < len(lanes) <= 4
    assert ingress_lane(ir, "Fast", {"id": "K1"}, "env-0", "C1", lane_concurrency=4) in lanes

    from autoorg_core.inbox_documents import DocumentInboxStore, InMemoryInboxDocumentStore
    from autoorg_core.ingress import OrgHttpIngressServer
    docs = InMemoryInboxDocumentStore()
    doc_store = DocumentInboxStore(docs)
    limits = InboxLimits(10, 1, exact_depth=True)
    with pytest.raises(NotImplementedError):
        doc_store.try_admit(entry("ExactOrg", "ed-1", "5:actor;5:Keyed;2:K1", "b1"), limits)

    monkeypatch.setenv("AORG_INGRESS_INBOX", "off")
    assert IngressBindingEntry(inbox="on").effective_inbox == "off"
    # Server construction honors AORG_INGRESS_INBOX=off
    eng_override = FakeEngine(lambda env: IngressHandoff(InboxOutcome.COMMITTED))
    srv_off = OrgHttpIngressServer(eng_override, port=0, inbox_binding=IngressBindingEntry(inbox="on"))
    assert srv_off.inbox is None
    srv_off._server.server_close()

    monkeypatch.setenv("AORG_INGRESS_MODE", "async")
    assert IngressInboxOptions.from_binding(ingress({"mode": "sync"})).async_by_default is True


@pytest.mark.parametrize("options", [
    IngressInboxOptions(target_lane_concurrency={"Serial": 2}),
    IngressBindingEntry(targets={"Serial": IngressTargetEntry(lane_concurrency=2)}),
])
def test_an_inbox_rejects_lane_concurrency_for_an_actor_that_is_not_reentrant(options):
    engine = FakeEngine()
    engine.ir = {"actors": [{"name": "Serial"}]}
    with pytest.raises(OrgBindingsValidationError, match=r"\[ingress\.targets\.Serial\]\.lane_concurrency"):
        IngressInbox(engine, SharedMemoryInboxStore(), options)


def test_issue58_python_inbox_telemetry_spans_and_internal_deliver_endpoint():
    from contextlib import contextmanager
    from urllib.error import HTTPError
    from urllib.request import Request, urlopen
    from autoorg_core.ingress import OrgHttpIngressServer

    spans: list[tuple[str, dict]] = []

    class RecordingSpan:
        def __init__(self, attrs):
            self.attrs = attrs
        def set_attribute(self, k, v):
            self.attrs[k] = v

    class RecordingTelemetry:
        @contextmanager
        def start_span(self, name, attributes=None):
            attrs = dict(attributes or {})
            spans.append((name, attrs))
            yield RecordingSpan(attrs)

    forwarded: list[dict] = []
    engine = FakeEngine(lambda env: IngressHandoff(InboxOutcome.COMMITTED, root_envelope_id=env.envelope_id))
    engine.telemetry = RecordingTelemetry()
    engine.deliver_forwarded = lambda fwd, inbox=None: (forwarded.append(fwd), InboxOutcome.COMMITTED)[1]

    with IngressInbox(engine, InMemoryInboxStore(), ingress({"inbox": "on"})) as inbox:
        admit(inbox, "tel-1", "K")
        inbox.start()
        assert inbox.wait_for_terminal("tel-1", 10).status == InboxStatus.COMPLETED
    span_names = [name for name, _ in spans]
    assert "org.ingress.admit" in span_names
    assert "org.ingress.dispatch" in span_names
    assert "org.ingress.cascade" in span_names

    # Without cluster_secret, /internal/deliver is disabled (403)
    srv_unauth = OrgHttpIngressServer(engine, port=0, inbox_binding=IngressBindingEntry(inbox="off"))
    srv_unauth.start()
    try:
        unauth_payload = json.dumps({
            "envelopeId": "fwd-0", "correlationId": "C-0", "sender": "Client",
            "target": "Keyed", "msgType": "Kick", "payload": {"id": "K1"},
        }).encode("utf-8")
        with pytest.raises(HTTPError) as exc0:
            urlopen(Request(f"{srv_unauth.base_url}/internal/deliver", data=unauth_payload,
                            headers={"Content-Type": "application/json"}, method="POST"), timeout=5)
        assert exc0.value.code == 403
    finally:
        srv_unauth.stop()

    srv = OrgHttpIngressServer(engine, port=0, inbox_binding=IngressBindingEntry(inbox="off"), cluster_secret="s3cr3t", pod_id="pod-py-1")
    srv.start()
    try:
        payload = json.dumps({
            "envelopeId": "fwd-1", "correlationId": "C-1", "sender": "Client",
            "target": "Keyed", "msgType": "Kick", "payload": {"id": "K1"}, "rootEnvelopeId": "root-99",
        }).encode("utf-8")
        # Wrong/missing secret -> 403
        with pytest.raises(HTTPError) as exc:
            urlopen(Request(f"{srv.base_url}/internal/deliver", data=payload,
                            headers={"Content-Type": "application/json"}, method="POST"), timeout=5)
        assert exc.value.code == 403

        # Valid secret -> 200 with X-AutoOrg-Executed-Pod & X-AutoOrg-Outcome
        req = Request(f"{srv.base_url}/internal/deliver", data=payload,
                      headers={"Content-Type": "application/json", "X-AutoOrg-Cluster-Secret": "s3cr3t"}, method="POST")
        with urlopen(req, timeout=5) as resp:
            assert resp.status == 200
            assert resp.headers.get("X-AutoOrg-Executed-Pod") == "pod-py-1"
            assert resp.headers.get("X-AutoOrg-Outcome") == InboxOutcome.COMMITTED
        assert len(forwarded) == 1 and forwarded[0]["root_envelope_id"] == "root-99"
    finally:
        srv.stop()

