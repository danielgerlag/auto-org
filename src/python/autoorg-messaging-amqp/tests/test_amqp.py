import os
from dataclasses import replace
from threading import Event, Timer
from unittest.mock import Mock
from uuid import uuid4

import pytest
from proton import Delivery, Link, Message, uint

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


@pytest.mark.parametrize("mode", [Link.SND_SETTLED, Link.SND_MIXED])
def test_incompatible_peer_never_receives_credit(monkeypatch, mode):
    connection = Mock()
    monkeypatch.setattr(amqp, "BlockingConnection", lambda *a, **kw: connection)
    link = connection.create_receiver.return_value.link
    link.remote_snd_settle_mode = mode
    with pytest.raises(ConnectionError, match="unsettled"):
        provider().run(incoming, Mock(), Event())
    link.flow.assert_not_called()
    connection.close.assert_called_once()


def test_admission_precedes_settlement(monkeypatch):
    connection = Mock()
    monkeypatch.setattr(amqp, "BlockingConnection", lambda *a, **kw: connection)
    link = connection.create_receiver.return_value.link
    link.remote_snd_settle_mode = Link.SND_UNSETTLED
    link.state = 0
    delivery = link.current
    delivery.partial = delivery.aborted = delivery.settled = False
    first = Message(body=b"ab", inferred=True, id=b"\x00\xff", properties={"count": uint(12)})
    # A second AMQP Data section (descriptor 0x75) would replace the first in Message.decode.
    multipart = first.encode() + b"\x00\x53\x75\xa0\x02cd"
    link.recv.side_effect = [Message(body="no id").encode(), multipart]
    stop = Event()
    seen = []

    def admit(item):
        seen.append((item.id, item.body, item.headers, delivery.settle.call_count))
        stop.set()
        raise OSError("storage unavailable")

    provider().run(incoming, admit, stop)
    assert seen == [("AP8=", b"abcd", {"count": "12"}, 1)]
    assert [call.args[0] for call in delivery.update.call_args_list] == [Delivery.REJECTED, Delivery.RELEASED]
    assert delivery.settle.call_count == 2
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
