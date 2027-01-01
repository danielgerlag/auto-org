"""Optional Kafka transport for AutoOrg."""
from collections.abc import Callable, Mapping
import logging
from threading import Event, Lock

from confluent_kafka import Consumer, KafkaException, Message, Producer, TopicPartition
from autoorg_core.messaging import (
    AdmissionDisposition, BrokerMessage, MessagingConnection, MessagingInput, MessagingOutput,
)


def _required(options: Mapping[str, str], name: str) -> str:
    value = options.get(name)
    if not value or not value.strip():
        raise ValueError(f"Kafka requires '{name}'.")
    return value


def _decode(record: Message) -> BrokerMessage:
    metadata = {"topic": record.topic(), "partition": str(record.partition()), "offset": str(record.offset())}
    identity = f"kafka:{record.topic()}:{record.partition()}:{record.offset()}"
    body = record.value()
    if body is None:
        raise ValueError(f"Kafka tombstone at {identity}.")
    key = record.key()
    headers = {name: (value or b"").decode() for name, value in record.headers() or ()}
    return BrokerMessage(identity, body, headers, metadata, None if key is None else key.decode())


class KafkaProviderFactory:
    provider = "kafka"

    def create(self, connection: MessagingConnection) -> "KafkaProvider":
        return KafkaProvider(_required(connection.options, "bootstrap_servers"))


class KafkaProvider:
    def __init__(self, servers: str):
        self._servers = servers
        self._closed = Event()
        self._sending = Lock()
        self._producer: Producer | None = None

    def run(self, input: MessagingInput, admit: Callable[[BrokerMessage], AdmissionDisposition], stop: Event) -> None:
        topic = _required(input.options, "topic")
        consumer = Consumer({
            "bootstrap.servers": self._servers, "group.id": _required(input.options, "group_id"),
            "enable.auto.commit": False, "enable.auto.offset.store": False, "auto.offset.reset": "earliest",
        })
        try:
            consumer.subscribe([topic])
            while not stop.is_set() and not self._closed.is_set():
                record = consumer.poll(0.25)
                if stop.is_set() or self._closed.is_set():
                    break
                if record is None:
                    continue
                if record.error():
                    raise KafkaException(record.error())
                message = _decode(record)
                try:
                    result = admit(message)
                except Exception as exc:
                    logging.getLogger(__name__).warning("Kafka admission failed for %s (%s); retrying.",
                                                        message.id, type(exc).__name__)
                    result = AdmissionDisposition.RETRY
                if stop.is_set() or self._closed.is_set():
                    break
                if result is AdmissionDisposition.ACCEPT:
                    committed = consumer.commit(message=record, asynchronous=False)
                    if not committed:
                        raise RuntimeError(f"Unconfirmed Kafka commit for {message.id}.")
                    for partition in committed:
                        if partition.error:
                            raise KafkaException(partition.error)
                elif result is AdmissionDisposition.RETRY:
                    consumer.seek(TopicPartition(record.topic(), record.partition(), record.offset()))
                    stop.wait(0.25)
                else:
                    raise ValueError(f"Rejected {message.id}; Kafka offset not committed.")
        finally:
            consumer.close()

    def send(self, output: MessagingOutput, message: BrokerMessage) -> None:
        topic = _required(output.options, "topic")
        headers = {**message.headers, "autoorg-id": message.id}
        reports = []
        with self._sending:
            if self._closed.is_set():
                raise RuntimeError("Kafka provider is closed.")
            if self._producer is None:
                self._producer = Producer({
                    "bootstrap.servers": self._servers, "enable.idempotence": True,
                    "acks": "all", "message.timeout.ms": 30000,
                })
            self._producer.produce(topic, value=message.body, key=message.key, headers=headers,
                                   on_delivery=lambda error, _: reports.append(error))
            if self._producer.flush(31) or not reports:
                raise TimeoutError(f"Kafka delivery of {message.id} not confirmed.")
            if reports[0] is not None:
                raise KafkaException(reports[0])

    def close(self) -> None:
        self._closed.set()
        with self._sending:
            producer, self._producer = self._producer, None
            if producer is not None and producer.flush(31):
                raise TimeoutError("Kafka shutdown with unconfirmed deliveries.")
