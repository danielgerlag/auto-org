import os
from threading import Event, Timer
from unittest.mock import Mock
from uuid import uuid4

import pytest
from confluent_kafka import Consumer, KafkaError, KafkaException, TopicPartition
from autoorg_core.messaging import (
    AdmissionDisposition as Result, BrokerMessage, MessagingConnection, MessagingInput,
    MessagingOutput, discover_provider,
)
import autoorg_messaging_kafka as kafka


def create(servers="localhost:9092"):
    return discover_provider("kafka").create(MessagingConnection("bus", "kafka", {"bootstrap_servers": servers}))


def source(topic):
    return MessagingInput("in", "bus", "Event", "Actor", "external", {"topic": topic, "group_id": topic})


def test_admission_exception_rewinds_then_reject_stops(monkeypatch):
    client = Mock()
    monkeypatch.setattr(kafka, "Consumer", Mock(return_value=client))
    record = client.poll.return_value
    record.error.return_value = None
    record.topic.return_value, record.partition.return_value, record.offset.return_value = "events", 2, 17
    record.headers.return_value = [("autoorg-id", b"spoof")]
    admit = Mock(side_effect=[OSError(), Result.REJECT])
    with pytest.raises(ValueError, match="Rejected kafka:events:2:17"):
        create().run(source("events"), admit, Event())
    assert client.seek.call_args.args[0].offset == 17
    client.commit.assert_not_called()
    client.close.assert_called_once()


def test_stop_during_poll_closes_without_admission_or_commit(monkeypatch):
    client, admit, stop = Mock(), Mock(), Event()
    monkeypatch.setattr(kafka, "Consumer", Mock(return_value=client))
    client.poll.side_effect = lambda _: stop.set() or Mock()
    create().run(source("events"), admit, stop)
    admit.assert_not_called()
    client.commit.assert_not_called()
    client.close.assert_called_once()


@pytest.mark.parametrize("error", [None, KafkaError(KafkaError._MSG_TIMED_OUT)])
def test_missing_or_failed_confirmation_raises(monkeypatch, error):
    client = Mock()
    monkeypatch.setattr(kafka, "Producer", Mock(return_value=client))
    if error is not None:
        client.produce.side_effect = lambda *args, **kw: kw["on_delivery"](error, None)
    client.flush.return_value = 0
    with pytest.raises(TimeoutError if error is None else KafkaException):
        create().send(MessagingOutput("out", "bus", "Event", {"topic": "events"}),
                      BrokerMessage("id", b"data", {}, {}))


@pytest.mark.skipif(not os.getenv("AUTOORG_KAFKA_BOOTSTRAP_SERVERS"), reason="requires local Kafka")
def test_local_broker_retry_commit_and_reject():
    servers = os.environ["AUTOORG_KAFKA_BOOTSTRAP_SERVERS"]
    topic = f"autoorg-{uuid4().hex}"
    provider = create(servers)
    output = MessagingOutput("out", "bus", "Event", {"topic": topic})
    seen = []

    def admit(message):
        seen.append(message)
        return {1: Result.RETRY, 2: Result.ACCEPT}.get(len(seen), Result.REJECT)

    stop = Event()
    timer = Timer(45, stop.set)
    timer.start()
    try:
        for value in (b"one", b"two"):
            provider.send(output, BrokerMessage("shared", value, {"kind": "test"}, {}, "key"))
        with pytest.raises(ValueError, match="Rejected"):
            provider.run(source(topic), admit, stop)
    finally:
        timer.cancel()
        provider.close()
    assert [m.body for m in seen] == [b"one", b"one", b"two"]
    assert seen[0].id == seen[1].id != seen[2].id
    assert seen[0].key == "key"
    assert seen[0].headers == {"kind": "test", "autoorg-id": "shared"}
    probe = Consumer({"bootstrap.servers": servers, "group.id": topic, "enable.auto.commit": False})
    try:
        partition = TopicPartition(topic, int(seen[2].metadata["partition"]))
        assert probe.committed([partition], timeout=5)[0].offset == int(seen[2].metadata["offset"])
    finally:
        probe.close()
