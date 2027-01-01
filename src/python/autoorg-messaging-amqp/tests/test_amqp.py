import os
from dataclasses import replace
from threading import Event, Timer
from unittest.mock import Mock
from uuid import uuid4

import pytest
from proton import Delivery, Message

import autoorg_messaging_amqp as amqp
from autoorg_core.messaging import (
    AdmissionDisposition, BrokerMessage, MessagingConnection, MessagingInput, MessagingOutput,
    discover_provider,
)


def provider(url="amqp://localhost"):
    return discover_provider("amqp").create(MessagingConnection("bus", "amqp", {"url": url}))


options = {"address": "autoorg-python"}
incoming = MessagingInput("in", "bus", "Event", "target", "sender", options)
outgoing = MessagingOutput("out", "bus", "Event", options)
message = BrokerMessage(str(uuid4()), b"\x00\xff", {"kind": "test"},
                        {"correlation_id": "trace", "subject": "event"}, "group")


def test_invalid_broker():
    with pytest.raises(ValueError):
        provider("http://localhost")


@pytest.mark.parametrize("state", [Delivery.MODIFIED, None])
def test_uncertain_send_fails(monkeypatch, state):
    connection = Mock()
    monkeypatch.setattr(amqp, "BlockingConnection", lambda *a, **kw: connection)
    connection.create_sender.return_value.send.return_value.remote_state = state
    with pytest.raises(RuntimeError, match="not confirmed"):
        provider().send(outgoing, message)
    connection.close.assert_called_once()


def test_admission_precedes_settlement(monkeypatch):
    connection = Mock()
    monkeypatch.setattr(amqp, "BlockingConnection", lambda *a, **kw: connection)
    receiver = connection.create_receiver.return_value
    receiver.receive.side_effect = [Message(body="no id"), Message(body="body", id=b"\x00\xff")]
    stop = Event()
    seen = []

    def admit(item):
        seen.append((item.id, receiver.reject.call_count, receiver.release.call_count))
        stop.set()
        raise OSError("storage unavailable")

    provider().run(incoming, admit, stop)
    assert seen == [("AP8=", 1, 0)]
    receiver.release.assert_called_once_with(delivered=False)
    receiver.accept.assert_not_called()
    connection.close.assert_called_once()


@pytest.mark.skipif(not os.getenv("AUTOORG_AMQP_URL"), reason="Set AUTOORG_AMQP_URL for Artemis")
def test_released_message_returns_but_accepted_message_does_not():
    client = provider(os.environ["AUTOORG_AMQP_URL"])
    seen = []
    stop = Event()

    def admit(item):
        seen.append(item)
        if len(seen) == 1:
            return AdmissionDisposition.RETRY
        stop.set()
        return AdmissionDisposition.ACCEPT

    try:
        for item in (message, replace(message, id="marker")):
            client.send(outgoing, item)
            stop.clear()
            timeout = Timer(10, stop.set)
            timeout.start()
            try:
                client.run(incoming, admit, stop)
            finally:
                timeout.cancel()
    finally:
        client.close()
    assert [m.id for m in seen] == [message.id, message.id, "marker"]
    for item in seen:
        assert item.body == message.body
        assert item.key == message.key
        assert item.headers["kind"] == "test"
        assert item.metadata == {**message.metadata, **options}
