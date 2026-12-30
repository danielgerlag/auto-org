"""Phase-1 `[ingress] max_waiters_per_key` in the LangGraph engine: ingress roots only, actor keys and agent threads."""
from __future__ import annotations

from copy import deepcopy
import threading
import time
from types import SimpleNamespace

import pytest

from autoorg import AgentTurnResult, AutoOrgLangGraphEngine, compute_contract_sha256
from autoorg_core.ingress_admission import KEY_SATURATED, IngressBackpressureError
from model_fakes import AgentTurns, foundry_drivers
from test_actor_persistence import _make_minimal_bundle


def _ident(name):
    return {"$type": "ident", "name": name}


def _amount():
    return {"$type": "member", "target": _ident("p"), "member": "amount_usd"}


def _key_cap_bundle():
    """OrderActor holds its key lock across a pre-commit read-only tool; Front relays PayOrder to it."""
    bundle = _make_minimal_bundle()
    ir = bundle["ir"]
    ir["tools"][0]["effect"] = "ReadOnly"
    order = ir["actors"][0]
    order["handlers"][0]["allowedSources"] = ["Client", "Front"]
    order["handlers"][0]["body"] = [
        {"$type": "assign", "targetField": "amount", "value": _amount()},
        {"$type": "let_call", "toolName": "PayoutApi", "opName": "pay", "args": [_ident("order_id"), _amount()]},
    ]
    front = deepcopy(order)
    front["name"] = "Front"
    front["handlers"][0]["allowedSources"] = ["Client"]
    front["handlers"][0]["body"] = [
        {"$type": "emit", "msgType": "PayOrder", "targets": ["OrderActor"], "args": [_ident("order_id"), _amount()]},
    ]
    ir["actors"].append(front)
    bundle["contractSha256"] = compute_contract_sha256(ir)
    return bundle


def _thread_bundle():
    bundle = _make_minimal_bundle()
    ir = bundle["ir"]
    ir["actors"] = []
    ir["tools"] = []
    ir["roles"] = [{"name": "Ops"}]
    ir["messages"].append({"name": "Ask", "fields": [{"name": "topic", "type": {"name": "Str"}}]})
    ir["agents"] = [{"name": "Helper", "modelTier": "tier", "maxTurns": 2, "directive": "answer", "threadByField": "topic",
                     "receives": ["Ask"], "emits": [], "tools": [], "memoryGroups": [], "escalatesToRole": "Ops"}]
    bundle["contractSha256"] = compute_contract_sha256(ir)
    return bundle


def _bindings(tmp_path, body=""):
    path = tmp_path / "bindings.toml"
    path.write_text(body)
    return path


def _eventually(cond, what):
    deadline = time.monotonic() + 10
    while not cond():
        assert time.monotonic() < deadline, f"timed out waiting for {what}"
        time.sleep(0.02)


class _Blocking:
    def __init__(self):
        self.entered = 0
        self.release = threading.Event()
        self._lock = threading.Lock()

    def __call__(self, *args, **kwargs):
        with self._lock:
            self.entered += 1
        assert self.release.wait(10)
        return "OK"


def _start(fn, *args, **kwargs):
    out: dict = {}

    def run():
        try:
            out["result"] = fn(*args, **kwargs)
        except BaseException as exc:  # noqa: BLE001
            out["error"] = exc

    t = threading.Thread(target=run, daemon=True)
    t.start()
    return t, out


def _order(key):
    return {"order_id": key, "amount_usd": 1}


def test_key_cap_sheds_ingress_roots_on_a_busy_actor_key_but_not_internal_deliveries(tmp_path):
    tool = _Blocking()
    engine = AutoOrgLangGraphEngine(_key_cap_bundle(), _bindings(tmp_path, "[ingress]\nmax_waiters_per_key = 1\n"),
                                    tools={"PayoutApi": tool})
    admission = engine.ingress_admission
    assert admission.max_waiters_per_key == 1

    holder = _start(engine.submit_external, "c-a", "Client", "OrderActor", "PayOrder", _order("K"), ingress_root=True)
    _eventually(lambda: tool.entered == 1, "the first turn to hold the key")
    waiter = _start(engine.submit_external, "c-b", "Client", "OrderActor", "PayOrder", _order("K"), ingress_root=True)
    _eventually(lambda: admission.sync_waiters == 1, "one queued ingress root")

    with pytest.raises(IngressBackpressureError) as exc:
        engine.submit_external("c-c", "Client", "OrderActor", "PayOrder", _order("K"), ingress_root=True)
    assert exc.value.code == KEY_SATURATED
    assert 1 <= exc.value.retry_after_sec <= 300

    internal = _start(engine.submit_external, "c-d", "Client", "OrderActor", "PayOrder", _order("K"))
    cascade = _start(engine.submit_external, "c-e", "Client", "Front", "PayOrder", _order("K"), ingress_root=True)
    time.sleep(0.2)
    assert internal[0].is_alive() and cascade[0].is_alive()
    assert admission.sync_waiters == 1

    tool.release.set()
    for t, out in (holder, waiter, internal, cascade):
        t.join(10)
        assert "error" not in out, out.get("error")
    assert tool.entered == 4
    assert admission.sync_waiters == 0


def test_a_shed_ingress_root_gives_back_the_actors_concurrency_permit(tmp_path):
    tool = _Blocking()
    tool.release.set()
    config = "[ingress]\nmax_waiters_per_key = 1\n[delivery.targets.OrderActor]\nmax_concurrency = 1\n"
    with AutoOrgLangGraphEngine(_key_cap_bundle(), _bindings(tmp_path, config), tools={"PayoutApi": tool}) as engine:
        admission = engine.ingress_admission
        busy = engine.internal_delivery.get_key_lock("OrderActor:K").acquire_unbounded()
        with admission.enter_key_wait("OrderActor:K", True), pytest.raises(IngressBackpressureError):
            engine.submit_external("s-1", "Client", "OrderActor", "PayOrder", _order("K"), ingress_root=True)
        busy.release()
        after = _start(engine.submit_external, "s-2", "Client", "OrderActor", "PayOrder", _order("K"), ingress_root=True)
        after[0].join(5)
        assert not after[0].is_alive() and "error" not in after[1]


def test_defaults_never_shed_and_the_forwarder_sees_the_root_flag(tmp_path):
    tool = _Blocking()
    tool.release.set()
    engine = AutoOrgLangGraphEngine(_key_cap_bundle(), _bindings(tmp_path), tools={"PayoutApi": tool})
    assert (engine.ingress_admission.max_inflight, engine.ingress_admission.max_waiters_per_key) == (0, 0)

    seen = []
    def forwarder(actor, key, env):
        seen.append((actor, env["ingress_root"]))
        return actor == "OrderActor"
    engine.cluster_actor_forwarder = forwarder
    engine.submit_external("f-1", "Client", "Front", "PayOrder", _order("K"), ingress_root=True)
    engine.submit_external("f-2", "Client", "Front", "PayOrder", _order("K2"))
    assert seen == [("Front", True), ("OrderActor", False), ("Front", False), ("OrderActor", False)]


def test_key_cap_sheds_ingress_roots_on_a_busy_thread_by_agent_thread(tmp_path):
    bundle = _thread_bundle()
    engine = AutoOrgLangGraphEngine(bundle, _bindings(tmp_path, "[ingress]\nmax_waiters_per_key = 1\n"))
    calls = []
    release = threading.Event()

    def create(**kwargs):
        calls.append(kwargs)
        assert release.wait(10)
        return SimpleNamespace(choices=[SimpleNamespace(message=SimpleNamespace(content="ok", tool_calls=[]))], usage=None)

    client = SimpleNamespace(chat=SimpleNamespace(completions=SimpleNamespace(create=create)))
    engine.agent_runner = AgentTurns(bundle, foundry_drivers(client)).runner
    admission = engine.ingress_admission

    holder = _start(engine.submit_external, "t-a", "User", "Helper", "Ask", {"topic": "T1"}, ingress_root=True)
    _eventually(lambda: len(calls) == 1, "the first run to hold the thread")
    waiter = _start(engine.submit_external, "t-b", "User", "Helper", "Ask", {"topic": "T1"}, ingress_root=True)
    _eventually(lambda: admission.sync_waiters == 1, "one queued ingress root")

    with pytest.raises(IngressBackpressureError) as exc:
        engine.submit_external("t-c", "User", "Helper", "Ask", {"topic": "T1"}, ingress_root=True)
    assert exc.value.code == KEY_SATURATED

    other = _start(engine.submit_external, "t-d", "User", "Helper", "Ask", {"topic": "T2"}, ingress_root=True)
    internal = _start(engine.submit_external, "t-e", "User", "Helper", "Ask", {"topic": "T1"})
    _eventually(lambda: len(calls) == 2, "the other thread to run")
    assert admission.sync_waiters == 1

    release.set()
    for t, out in (holder, waiter, other, internal):
        t.join(10)
        assert "error" not in out, out.get("error")
    assert admission.sync_waiters == 0


def test_a_shed_ingress_root_gives_back_the_agents_concurrency_permit(tmp_path):
    bundle = _thread_bundle()
    with AutoOrgLangGraphEngine(bundle, _bindings(tmp_path, "[delivery.targets.Helper]\nmax_concurrency = 1\n")) as engine:
        engine.agent_runner = SimpleNamespace(
            find_conversation_lock=lambda activation: ("busy", True), run=lambda activation, **_: AgentTurnResult())

        def shed(*_):
            raise IngressBackpressureError(KEY_SATURATED, 1, "saturated")

        admit, engine.ingress_admission.enter_key_wait = engine.ingress_admission.enter_key_wait, shed
        with pytest.raises(IngressBackpressureError):
            engine.submit_external("s-1", "User", "Helper", "Ask", {"topic": "T"}, ingress_root=True)
        engine.ingress_admission.enter_key_wait = admit
        after = _start(engine.submit_external, "s-2", "User", "Helper", "Ask", {"topic": "T"}, ingress_root=True)
        after[0].join(5)
        assert not after[0].is_alive() and "error" not in after[1]
