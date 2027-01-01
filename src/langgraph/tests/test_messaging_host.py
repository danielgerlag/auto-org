"""Exercise broker settlement through real SQLite admission, actor commits and outbox recovery."""
from dataclasses import replace
from hashlib import sha256
from threading import Event, Thread

import pytest

from autoorg import AutoOrgLangGraphEngine
from autoorg_core import messaging
from autoorg_core.ingress import OrgHttpIngressServer
from autoorg_core.messaging import AdmissionDisposition as Decision, BrokerMessage
from autoorg_core.outbox_retry import TemporaryFailure
from test_actor_persistence import _make_minimal_bundle
from test_ingress_inbox import _eventually
from test_persistence_delivery import _agent_bridge_bundle, _seal


_STORE = '[actors]\nbackend = "sqlite"\npath = "actors.db"\n'
_INPUT = """
[inputs.orders]
connection = "main"
sender = "Client"
target = "OrderActor"
message = "PayOrder"
filter = { path = "headers.kind", equals = "pay" }
"""
_OUTPUT = """
[outputs.payout]
connection = "main"
message = "Paid"
headers.source = "envelope.id"
"""


def _config(tmp_path, routes, store=_STORE):
    path = tmp_path / "bindings.toml"
    path.write_text(store + '[messaging.main]\nprovider = "test"\n' + routes)
    return path


class _Provider:
    def __init__(self):
        self.ready = Event()
        self.stopped = False
        self.closed = False
        self.sent = []

    def run(self, source, admit, stop):
        self.admit = admit
        self.ready.set()
        stop.wait()
        self.stopped = True

    def send(self, output, message):
        self.sent.append((output.name, message))

    def close(self):
        self.closed = True


@pytest.fixture
def broker(monkeypatch):
    providers = []

    class Factory:
        def create(self, connection):
            providers.append(_Provider())
            return providers[-1]

    def discover(name):
        if name != "test":
            raise ValueError("missing provider")
        return Factory()

    monkeypatch.setattr(messaging, "discover_provider", discover)
    return providers


def test_settlement_only_after_durable_admission_and_shared_http_inbox(tmp_path, broker, monkeypatch):
    path = _config(tmp_path, _INPUT + _OUTPUT)
    msg = BrokerMessage("é;3", b'{"order_id":"A","amount_usd":3}', {"kind": "pay"}, {})
    identity = "mb_" + sha256("13:PersistPyTest;4:main;6:orders;4:é;3".encode()).hexdigest()
    calls = []
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), path, tools={"PayoutApi": lambda *a: calls.append(a)}) as engine:
        (provider,) = broker
        assert provider.ready.wait(5)
        inbox = engine.messaging.inbox
        server = OrgHttpIngressServer(engine, port=0)
        server.start()
        try:
            assert server.inbox is inbox
        finally:
            server.stop()
        assert provider.admit(replace(msg, id=" ")) == Decision.REJECT
        assert provider.admit(replace(msg, body=b"{")) == Decision.REJECT
        assert provider.admit(replace(msg, headers={})) == Decision.ACCEPT
        assert inbox.store.get(inbox.scope, identity) is None
        with monkeypatch.context() as patch:
            def unavailable(*args):
                raise OSError("store down")

            patch.setattr(inbox.store, "try_admit", unavailable)
            assert provider.admit(msg) == Decision.RETRY
        assert provider.admit(msg) == Decision.ACCEPT
        entry = inbox.store.get(inbox.scope, identity)
        assert entry.envelope.correlation_id == msg.id
        assert entry.admission.body_sha256 == "ab3e3151a0a72a9939165fb8fbf4cced53ee7f315cfff1aecf8008e54b544af8"
        assert provider.admit(replace(msg, body=b'{"amount_usd":3,"order_id":"A"}')) == Decision.ACCEPT
        assert provider.admit(msg) == Decision.ACCEPT
        assert provider.admit(replace(msg, body=b'{"order_id":"B","amount_usd":3}')) == Decision.REJECT
        assert inbox.wait_for_terminal(identity, 5).outputs_complete
        assert len(calls) == len(provider.sent) == 1
        assert engine.external_outputs[0]["root_envelope_id"] == identity
    assert provider.stopped and provider.closed
    assert provider.admit(msg) == Decision.RETRY
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), path, tools={"PayoutApi": lambda *a: calls.append(a)}) as engine:
        assert broker[-1].ready.wait(5)
        assert broker[-1].admit(msg) == Decision.ACCEPT
        assert engine.messaging.inbox.store.get(engine.org_name, identity).outputs_complete
        assert not broker[-1].sent and len(calls) == 1


@pytest.mark.usefixtures("retries_without_waiting")
def test_unconfirmed_output_replays_fanout_on_restart_without_repeating_prior_effect(tmp_path, broker):
    path = _config(tmp_path, _OUTPUT + _OUTPUT.replace("payout", "audit") +
                   _OUTPUT.replace("payout", "skip") + 'filter = {path="payload.amount_usd", equals=42}\n')
    calls = []
    tools = {"PayoutApi": lambda *a: calls.append(a)}
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), path, tools=tools) as engine:
        (provider,) = broker
        at_send = []

        def send(output, message):
            entry = engine.actor_store.load_one("OrderActor", "A")
            at_send.append((entry.state.fields["paid"], len(entry.pending_batches)))
            _Provider.send(provider, output, message)
            if output.name == "payout":
                raise TimeoutError("uncertain")

        provider.send = send
        with pytest.raises(TemporaryFailure, match="payout"):
            engine.submit_external("c", "Client", "OrderActor", "PayOrder", {"order_id": "A", "amount_usd": 3})
        assert at_send == [(True, 1), (True, 1)]
        assert engine.list_retrying_outbox_batches()
        assert [name for name, _ in provider.sent] == ["payout", "audit"]
        assert not engine.external_outputs
    assert provider.closed
    with AutoOrgLangGraphEngine(_make_minimal_bundle(), path, tools=tools) as engine:
        _eventually(lambda: not engine.actor_store.load_one("OrderActor", "A").pending_batches, "startup recovery")
        assert len(calls) == 1
        assert broker[-1].sent == provider.sent
        (event,) = engine.external_outputs
        for name, message in provider.sent:
            assert message.headers["source"] == event["envelope_id"]
            emit_id = event["envelope_id"]
            encoded = f"13:PersistPyTest;4:main;{len(name)}:{name};{len(emit_id)}:{emit_id}"
            assert message.id == "mo_" + sha256(encoded.encode()).hexdigest()


@pytest.mark.parametrize(("routes", "store", "error"), [
    (_INPUT, "", "durable ingress inbox"),
    (_INPUT, _STORE + '[ingress]\ninbox = "off"\n', "off"),
    (_OUTPUT, "", "durable actor store"),
    (_INPUT.replace("Client", "OrderActor"), _STORE, "spoof"),
    (_INPUT.replace("Client", "Unknown"), _STORE, "ACL"),
])
def test_unsupported_admission_and_storage_fail_before_consumption(tmp_path, broker, routes, store, error):
    with pytest.raises(ValueError, match=error):
        AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, routes, store))
    assert not broker


def test_reject_only_bound_non_durable_emitters(tmp_path, broker):
    path = _config(tmp_path, _OUTPUT)
    bundle = _agent_bridge_bundle()
    with AutoOrgLangGraphEngine(bundle, path):
        pass
    bundle["ir"]["agents"][0]["emits"][0]["targets"] = ["External"]
    with pytest.raises(ValueError, match="stateful actor"):
        AutoOrgLangGraphEngine(_seal(bundle), path)
    bundle = _make_minimal_bundle()
    actor = bundle["ir"]["actors"][0]
    actor.update(isStateless=True, keyBy=None, stateFields=[])
    body = actor["handlers"][0]["body"]
    body[:] = [{"$type": "if", "thenBranch": [body[-1]], "elseBranch": []}]
    with pytest.raises(ValueError, match="stateful actor"):
        AutoOrgLangGraphEngine(_seal(bundle), path)


def test_partial_startup_closes_open_connections(tmp_path, broker):
    path = _config(tmp_path, _INPUT + '[messaging.missing]\nprovider = "missing"\n')
    with pytest.raises(ValueError, match="missing provider"):
        AutoOrgLangGraphEngine(_make_minimal_bundle(), path)
    (provider,) = broker
    assert not provider.ready.is_set() and provider.closed


def test_close_drains_output_logging_before_releasing_inbox(tmp_path, broker, monkeypatch):
    engine = AutoOrgLangGraphEngine(_make_minimal_bundle(), _config(tmp_path, _INPUT + _OUTPUT),
                                    tools={"PayoutApi": lambda *a: None})
    inbox = engine.messaging.inbox
    logging_started, resume, logged = Event(), Event(), Event()
    record = engine._record_flight
    append = inbox.store.append_output

    def pause(correlation, sender, kind, *args, **kwargs):
        if kind == "EXTERNAL_OUT":
            logging_started.set()
            assert resume.wait(10)
        return record(correlation, sender, kind, *args, **kwargs)

    def log(*args):
        append(*args)
        logged.set()

    monkeypatch.setattr(engine, "_record_flight", pause)
    monkeypatch.setattr(inbox.store, "append_output", log)
    delivery = Thread(target=engine.submit_external, args=("c", "Client", "OrderActor", "PayOrder",
                                                           {"order_id": "A", "amount_usd": 3}))
    delivery.start()
    assert logging_started.wait(5)
    shutdown = Thread(target=engine.close)
    shutdown.start()
    try:
        assert engine.messaging._stop.wait(2)
        shutdown.join(0.3)
        assert shutdown.is_alive()
        assert not inbox._closed
    finally:
        resume.set()
        delivery.join(5)
        shutdown.join(5)
    assert logged.is_set() and inbox._closed and not shutdown.is_alive()


def test_hung_send_cannot_block_close_or_acknowledge_after_timeout(tmp_path, broker, monkeypatch):
    path = _config(tmp_path, _OUTPUT)
    engine = AutoOrgLangGraphEngine(_make_minimal_bundle(), path, tools={"PayoutApi": lambda *a: None})
    provider, = broker
    started, release = Event(), Event()
    monkeypatch.setattr(engine.messaging, "shutdown_grace", 0.1)

    def stuck(output, message):
        started.set()
        release.wait(10)

    provider.send = stuck
    errors = []

    def send():
        try:
            engine.submit_external("c", "Client", "OrderActor", "PayOrder", {"order_id": "A", "amount_usd": 3})
        except TemporaryFailure as exc:
            errors.append(exc)

    delivery = Thread(target=send)
    delivery.start()
    assert started.wait(5)
    shutdown = Thread(target=engine.close)
    shutdown.start()
    try:
        shutdown.join(2)
        assert not shutdown.is_alive()
        _eventually(lambda: provider.closed, "provider cancellation", timeout=2)
        assert engine.actor_store.load_one("OrderActor", "A").pending_batches
    finally:
        release.set()
        delivery.join(5)
        shutdown.join(5)
    assert errors and not engine.external_outputs
    assert engine.actor_store.load_one("OrderActor", "A").pending_batches
