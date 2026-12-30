"""Memory access after a hot swap or an upgrade: the active bundle decides, also for work that began before it."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace
import hashlib
import json
import threading

import pytest

from autoorg import AutoOrgLangGraphEngine, compute_contract_sha256, register_memory_backend
from autoorg.agents.activation import AgentActivation, AgentBinding
from autoorg.agents.prompt_builder import PromptBuilder
from autoorg.correlation_files import CorrelationFiles
from autoorg.model_drivers import ModelDriver, ModelTurn
from autoorg_core.actor_store import InMemoryActorStateStore, materialize_batch
from autoorg_core.bindings import MemoryBindingEntry
from autoorg_core.file_store import InMemoryFileStore
from autoorg_core.kernel import ActorInstanceState, OrgEnvelope
from autoorg_core.memory_backends import InMemoryStoreBackend, MemoryAccessDeniedError, ScopedMemoryBroker


_NOTE_TEXT = {"$type": "member", "target": {"$type": "ident", "name": "n"}, "member": "text"}


def _bundle(change=None):
    ir = {
        "name": "MemoryGrants", "version": "1.0.0",
        "messages": [
            {"name": "Ask", "fields": [{"name": "id", "typeName": "Id"}]},
            {"name": "Note", "fields": [{"name": "id", "typeName": "Id"}, {"name": "text", "typeName": "Str"}]},
        ],
        "roles": [{"name": "Lead"}], "decisions": [], "tools": [], "judges": [],
        "memories": [
            {"name": "Board", "kind": "Kv", "classification": "Internal"},
            {"name": "Trail", "kind": "Log", "classification": "Internal"},
        ],
        "memoryGroups": [
            {"name": "Writers", "grants": {"Board": ["read", "write"]}},
            {"name": "Clerks", "grants": {"Board": ["read", "curate"], "Trail": ["append"]}},
        ],
        "agents": [{
            "name": "Scribe", "modelTier": "m", "maxTurns": 3, "receives": ["Ask"], "emits": [], "tools": [],
            "memoryGroups": [{"groupName": "Writers", "attenuatedPerms": None}],
            "privateMemories": [{"name": "diary", "kind": "Kv"}],
            "escalatesToRole": "Lead", "directive": "Keep notes.",
        }],
        "actors": [{
            "name": "Clerk", "keyBy": {"name": "id", "typeName": "Id"}, "memoryGroups": ["Clerks"], "stateFields": [],
            "handlers": [{"paramName": "n", "msgType": "Note", "allowedSources": ["Client"], "body": [
                {"$type": "append_memory", "memoryName": "Trail", "entryExpr": _NOTE_TEXT},
                {"$type": "curate_memory", "memoryName": "Board", "entryExpr": _NOTE_TEXT},
            ]}],
        }],
    }
    if change is not None:
        change(ir)
    return {
        "schemaVersion": "1.0", "orgName": ir["name"], "orgVersion": ir["version"],
        "lawSha256": hashlib.sha256(json.dumps(ir, sort_keys=True).encode()).hexdigest(),
        "contractSha256": compute_contract_sha256(ir), "ir": ir,
    }


def _grant(ir, group, **grants):
    next(g for g in ir["memoryGroups"] if g["name"] == group)["grants"] = grants


def _board_read_only(ir):
    _grant(ir, "Writers", Board=["read"])


def _board_revoked(ir):
    _grant(ir, "Writers")


def _left_group(ir):
    ir["agents"][0]["memoryGroups"] = []


def _board_removed(ir):
    ir["memories"] = [m for m in ir["memories"] if m["name"] != "Board"]
    _grant(ir, "Writers")
    _grant(ir, "Clerks", Trail=["append"])
    ir["actors"][0]["handlers"][0]["body"].pop()


def _ideas_added(ir):
    ir["memories"].append({"name": "Ideas", "kind": "Kv", "classification": "Internal"})
    _grant(ir, "Writers", Board=["read", "write"], Ideas=["read", "write"])


def _diary_removed(ir):
    ir["agents"][0]["privateMemories"] = []


def _append_revoked(ir):
    _grant(ir, "Clerks", Board=["read", "curate"], Trail=["read"])


def _curate_revoked(ir):
    _grant(ir, "Clerks", Board=["read"], Trail=["append"])
    ir["actors"][0]["handlers"][0]["body"].pop()


def _two_stores_added(ir):
    _append_revoked(ir)
    ir["memories"] += [{"name": name, "kind": "Kv", "classification": "Internal"} for name in ("Extra", "Broken")]


class _Model(ModelDriver):
    """Records each turn. `during` runs inside the first model call, and its tool calls follow it."""
    name = "fake"

    def __init__(self):
        self.requests, self.during = [], None

    def run_turn(self, request):
        self.requests.append(replace(request, messages=list(request.messages)))
        during, self.during = self.during, None
        calls = during() if during is not None else []
        return ModelTurn(text="done", messages=[{"role": "assistant", "content": "done"}], tool_calls=calls)


def _write(tool, key, value):
    return {"id": f"{tool}-{key}", "name": tool, "arguments": {"key": key, "value": value}}


class _Desk:
    def __init__(self, tmp_path, swap, memories=""):
        path = tmp_path / "bindings.toml"
        path.write_text(f'[models.tiers.m]\nprovider = "fake"\ndeployment = "m"\n{memories}', encoding="utf-8")
        self.swap_policy, self.model, self.store, self.sent = swap, _Model(), InMemoryActorStateStore(), 0
        self.engine = AutoOrgLangGraphEngine(
            _bundle(), path, model_drivers=[self.model], actor_store=self.store, proof_policy="unsafe_unverified")
        self.memory = self.engine.memory

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.engine.close()

    def swap(self, change=None):
        if self.swap_policy == "hot_swap":
            self.engine.hot_swap_bundle(_bundle(change))
        else:
            self.engine.upgrade_bundle(_bundle(change), policy=self.swap_policy)

    def ask(self, during=None):
        """Runs an agent turn. Returns its first request's instructions and tool names, and its last messages."""
        self.sent += 1
        first, self.model.during = len(self.model.requests), during
        self.engine.submit_external("ask", "Client", "Scribe", "Ask", {"id": "A"}, envelope_id=f"ask-{self.sent}")
        request = self.model.requests[first]
        return request.instructions, {t["name"] for t in request.tools}, self.model.requests[-1].messages

    def note(self, key, text):
        self.sent += 1
        self.engine.submit_external(key, "Client", "Clerk", "Note", {"id": key, "text": text}, envelope_id=f"note-{self.sent}")

    def pending(self, key):
        entry = self.store.load_one("Clerk", key)
        return entry.pending_batches if entry else []


class _ClosableBackend(InMemoryStoreBackend):
    """Says when it was closed, and can hold up a read."""

    def __init__(self, name, kind):
        super().__init__(name, kind)
        self.closed, self.reading, self.open = False, threading.Event(), threading.Event()
        self.open.set()

    def read_all(self):
        if not self.open.is_set():
            self.reading.set()
        assert self.open.wait(10)
        return super().read_all()

    def close(self):
        self.closed = True


def _broken_backend(*_):
    raise OSError("store is down")


@pytest.fixture(params=["hot_swap", "migrate_in_place", "drain_in_flight"])
def desk(request, tmp_path):
    memories = "[memories.Extra]\nbackend = \"grant_upgrade_closable\"\n[memories.Broken]\nbackend = \"grant_upgrade_broken\"\n"
    register_memory_backend("grant_upgrade_broken", _broken_backend)
    with _Desk(tmp_path, request.param, memories) as desk:
        yield desk


def test_an_agent_turn_gets_the_tools_and_the_prompt_of_the_active_grants(desk):
    desk.memory.seed_kv("Board", "color", "blue")
    prompt, tools, _ = desk.ask()
    assert "write_memory_Board" in tools and "color: blue" in prompt

    desk.swap(_board_read_only)
    prompt, tools, _ = desk.ask()
    assert "write_memory_Board" not in tools and "color: blue" in prompt

    for revoked in (_board_revoked, _left_group, _board_removed):
        desk.swap(revoked)
        prompt, tools, _ = desk.ask()
        assert "write_memory_Board" not in tools and "color: blue" not in prompt
    with pytest.raises(KeyError):
        desk.memory.get_shared_backend("Board")

    desk.swap(_ideas_added)
    desk.ask(lambda: [_write("write_memory_Ideas", "plan", "ship")])
    assert desk.memory.peek_canonical("Ideas") == ["plan: ship"]


@pytest.mark.parametrize("revoked", [_board_read_only, _board_revoked, _left_group, _board_removed])
def test_a_turn_in_progress_loses_what_the_upgrade_revoked_and_keeps_the_rest(desk, revoked):
    def upgrade():
        desk.swap(revoked)
        return [_write("write_memory_Board", "a", "1"), _write("private_write_diary", "a", "1")]

    _, tools, messages = desk.ask(upgrade)
    assert "write_memory_Board" in tools
    denied, saved = (m["content"] for m in messages if m["role"] == "tool")
    assert denied.startswith("ERROR: tool call 'write_memory_Board' failed: OrgFabric Memory ACL Deny")
    assert saved == "Saved private_memory diary[a]"
    assert [f["eventKind"] for f in desk.engine.flight_log].count("AGENT_TOOL_ERROR") == 1
    desk.swap()
    assert desk.memory.peek_canonical("Board") == []


def test_a_turn_in_progress_loses_removed_private_memory(desk):
    def upgrade():
        desk.swap(_diary_removed)
        return [_write("private_write_diary", "a", "1"), _write("write_memory_Board", "a", "1")]

    *_, messages = desk.ask(upgrade)
    denied, saved = (m["content"] for m in messages if m["role"] == "tool")
    assert denied.startswith("ERROR: tool call 'private_write_diary' failed")
    assert saved == "Wrote Board[a]"


def test_an_actors_append_follows_the_active_grants_also_when_pinned(desk):
    desk.note("K1", "before")
    desk.swap(_append_revoked)

    # K1 is pinned to the old bundle by a drain, K2 is new.
    for key in ("K1", "K2"):
        with pytest.raises(MemoryAccessDeniedError):
            desk.note(key, "after")
        (dead,) = desk.pending(key)
        assert dead["dead"] and dead["attempts"] == 1
    assert desk.memory.peek_canonical("Trail") == ["before"]

    desk.swap()
    desk.note("K3", "restored")
    assert desk.memory.peek_canonical("Trail") == ["before", "restored"]


def test_a_pinned_actors_curate_is_denied_after_its_delivered_append(tmp_path):
    with _Desk(tmp_path, "drain_in_flight") as desk:
        desk.note("K1", "before")
        desk.swap(_curate_revoked)
        with pytest.raises(MemoryAccessDeniedError):
            desk.note("K1", "after")
        assert desk.memory.peek_canonical("Board") == ["before"]
        assert desk.memory.peek_canonical("Trail") == ["before", "after"]
        assert desk.pending("K1")[0]["delivered_through"] == 1


def test_a_store_that_cannot_open_leaves_the_old_bundle_active(desk):
    opened = []

    def open_backend(name, kind, *_):
        opened.append(_ClosableBackend(name, kind))
        return opened[-1]

    register_memory_backend("grant_upgrade_closable", open_backend)
    desk.note("K1", "before")
    active = desk.engine.bundle
    with pytest.raises(OSError):
        desk.swap(_two_stores_added)

    assert [backend.closed for backend in opened] == [True]
    assert desk.engine.bundle is active
    assert desk.engine._instances.version_of("Clerk", "K1").bundle is active
    desk.note("K1", "after")
    assert desk.memory.peek_canonical("Trail") == ["before", "after"]
    desk.ask(lambda: [_write("write_memory_Board", "a", "1")])
    assert "a: 1" in desk.memory.peek_canonical("Board")


def test_a_message_routed_before_the_upgrade_reads_only_what_its_own_bundle_granted():
    before = _bundle(lambda ir: _grant(ir, "Writers", Board=["write"]))
    broker = ScopedMemoryBroker(before)
    broker.seed_kv("Board", "color", "blue")
    agent = AgentBinding.bind(before["ir"]["agents"][0], before)
    prompts = PromptBuilder(broker, CorrelationFiles(InMemoryFileStore(), "test"))
    with broker.prepare_upgrade(_bundle()) as upgrade:
        upgrade.activate()
    assert "color: blue" not in prompts.build_instructions(AgentActivation(agent, "ask", None, "Client", "Ask", {"id": "A"}))


def test_stores_with_one_backend_instance_close_it_after_the_last_operation_through_either():
    shared = _ClosableBackend("shared", "Kv")
    register_memory_backend("grant_upgrade_shared", lambda *_: shared)
    broker = ScopedMemoryBroker(_bundle(), dict.fromkeys(("Board", "Trail"), MemoryBindingEntry("grant_upgrade_shared")))

    def drop(*names):
        def change(ir):
            ir["memories"] = [m for m in ir["memories"] if m["name"] not in names]
        with broker.prepare_upgrade(_bundle(change)) as upgrade:
            upgrade.activate()

    with broker.use_shared("Trail"):
        drop("Board")
        assert not shared.closed
        drop("Board", "Trail")
        assert not shared.closed
        drop("Board")
    assert not shared.closed
    drop("Board", "Trail")
    assert shared.closed


def test_a_removed_store_closes_after_the_operation_in_progress_and_others_keep_their_backend():
    register_memory_backend("grant_upgrade_blocking", lambda name, kind, *_: _ClosableBackend(name, kind))
    broker = ScopedMemoryBroker(_bundle(), {"Board": MemoryBindingEntry("grant_upgrade_blocking")})
    board, trail = broker.get_shared_backend("Board"), broker.get_shared_backend("Trail")

    def swap(change):
        with broker.prepare_upgrade(_bundle(change)) as upgrade:
            upgrade.activate()

    swap(_board_read_only)
    assert broker.get_shared_backend("Board") is board

    board.open.clear()
    with ThreadPoolExecutor(1) as pool:
        read = pool.submit(broker.peek_canonical, "Board")
        assert board.reading.wait(10)
        swap(_board_removed)
        assert not board.closed
        with pytest.raises(KeyError):
            broker.peek_canonical("Board")
        board.open.set()
        assert read.result(10) == []
    assert board.closed
    assert broker.get_shared_backend("Trail") is trail


def test_a_batch_committed_before_the_upgrade_is_checked_when_it_is_delivered(desk):
    bundle = desk.engine.bundle
    state = ActorInstanceState({})
    batch = materialize_batch(
        bundle["orgName"], "Clerk", "K1", OrgEnvelope("undelivered", "K1", "Client", "Clerk", "Note", {"id": "K1", "text": "late"}),
        state, [{"kind": "append_memory", "memory": "Trail", "entry": "late"}], [], bundle["lawSha256"], ["Clerks"], "id")
    desk.store.commit("Clerk", "K1", state, batch)
    desk.swap(_append_revoked)

    assert desk.engine.recover_pending_outboxes() == 0
    assert desk.memory.peek_canonical("Trail") == []
    (dead,) = desk.pending("K1")
    assert dead["dead"] and "lacks 'append' on 'Trail'" in dead["last_error"]

    # An operator can deliver it after all, once a bundle grants the access again.
    desk.swap()
    desk.engine.requeue_dead_outbox_batch(dead["batch_id"])
    assert desk.engine.recover_pending_outboxes() > 0
    assert desk.memory.peek_canonical("Trail") == ["late"]
