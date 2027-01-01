import os
from threading import Event, Timer
from unittest.mock import MagicMock
from uuid import uuid4

import pytest
from azure.storage.queue import QueueClient, QueueMessage
from autoorg_core.messaging import (
    AdmissionDisposition as Result, BrokerMessage, MessagingConnection, MessagingInput,
    MessagingOutput, discover_provider,
)


@pytest.fixture
def provider():
    factory = discover_provider("azure-storage")
    provider = factory.create(MessagingConnection("storage", factory.provider,
                                                 {"connection_string": "UseDevelopmentStorage=true"}))
    yield provider
    provider.close()


@pytest.mark.parametrize("headers,key", [({"type": "event"}, None), ({}, "")])
def test_raw_send_refuses_headers_or_key(provider, headers, key):
    with pytest.raises(ValueError, match="envelope"):
        provider.send(MessagingOutput("out", "storage", "Request", {"queue": "source"}),
                      BrokerMessage("logical", b"{}", headers, {}, key))


@pytest.mark.parametrize("text,count,result,deleted,poisoned", [
    ("{}", 1, Result.ACCEPT, True, False),
    ("{}", 1, Result.RETRY, False, False),
    ("{}", 1, Result.REJECT, True, True),
    ("{}", 1, OSError(), False, False),
    ("{}", 5, Result.RETRY, True, True),
    ("{}", 6, None, True, True),
    ("invalid", 1, None, True, True),
])
def test_settlement(provider, monkeypatch, text, count, result, deleted, poisoned):
    stop = Event()
    delivery = QueueMessage(content=text, id="physical", pop_receipt="receipt", dequeue_count=count)
    source, poison = MagicMock(), MagicMock()
    monkeypatch.setattr(provider, "_client", {"source": source, "source-poison": poison}.__getitem__)
    source.__enter__.return_value = source
    poison.__enter__.return_value = poison
    def receive(**kwargs):
        if source.receive_message.call_count == 1:
            return delivery
        stop.set()
        return None

    source.receive_message.side_effect = receive

    def admit(message):
        if isinstance(result, Exception):
            raise result
        return result

    provider.run(MessagingInput("in", "storage", "Request", "worker", "External", {"queue": "source"}), admit, stop)
    assert source.delete_message.called == deleted
    assert poison.send_message.called == poisoned
    if poisoned:
        poison.send_message.assert_called_once_with(text)


def test_poison_failure_does_not_delete(provider, monkeypatch):
    client = MagicMock()
    monkeypatch.setattr(provider, "_client", lambda name: client)
    client.__enter__.return_value = client
    client.receive_message.return_value = QueueMessage(content="{}", id="physical", dequeue_count=1)
    client.send_message.side_effect = OSError("uncertain")
    with pytest.raises(OSError, match="uncertain"):
        provider.run(MessagingInput("in", "storage", "Request", "worker", "External", {"queue": "source"}),
                     lambda _: Result.REJECT, Event())
    client.delete_message.assert_not_called()


@pytest.mark.skipif(os.getenv("AUTOORG_AZURITE") != "1", reason="Set AUTOORG_AZURITE=1 to use Azurite")
@pytest.mark.parametrize("envelope", [True, False])
def test_redelivery_until_accept(provider, envelope):
    name = f"test-{uuid4().hex}"
    options = {"queue": name, "envelope": str(envelope)}
    sent = BrokerMessage("logical", b'{"amount":42}', {"kind": "request"} if envelope else {},
                         {}, "group" if envelope else None)
    seen = []
    stop = Event()

    def admit(message):
        seen.append(message)
        if len(seen) == 1:
            return Result.RETRY
        stop.set()
        return Result.ACCEPT

    with QueueClient.from_connection_string("UseDevelopmentStorage=true", name) as queue:
        queue.create_queue()
        timeout = Timer(15, stop.set)
        timeout.start()
        try:
            provider.send(MessagingOutput("out", "storage", "Request", options), sent)
            provider.run(MessagingInput("in", "storage", "Request", "worker", "External",
                                        {**options, "visibility_timeout_seconds": "1"}), admit, stop)
            assert queue.get_queue_properties().approximate_message_count == 0
            first, second = seen
            assert first.id == second.id == (sent.id if envelope else first.metadata["message_id"])
            assert second.metadata["dequeue_count"] == "2"
            assert (second.body, second.headers, second.key) == (sent.body, sent.headers, sent.key)
        finally:
            timeout.cancel()
            queue.delete_queue()
