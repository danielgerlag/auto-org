"""AMQP 1.0 provider using Apache Qpid Proton."""

from base64 import b64encode
from collections.abc import Callable, Mapping
from contextlib import closing
from threading import Event
from urllib.parse import urlsplit

from proton import Delivery, Message, Timeout
from proton.reactor import AtLeastOnce
from proton.utils import BlockingConnection

from autoorg_core.messaging import (
    AdmissionDisposition, BrokerMessage, MessagingConnection, MessagingInput, MessagingOutput,
)


class AmqpProviderFactory:
    provider = "amqp"

    def create(self, connection: MessagingConnection) -> "_AmqpProvider":
        url = connection.options.get("url", "")
        parsed = urlsplit(url)
        if parsed.scheme not in ("amqp", "amqps") or not parsed.hostname:
            raise ValueError("AMQP requires an amqp:// or amqps:// broker url")
        return _AmqpProvider(url)


def _address(options: Mapping[str, str]) -> str:
    address = options.get("address", "")
    if not address.strip():
        raise ValueError("AMQP requires a non-empty address")
    return address


def _scalar(value: object) -> str:
    if isinstance(value, (bytes, memoryview)):
        return b64encode(value).decode("ascii")
    if isinstance(value, bool):
        return str(value).lower()
    return "" if value is None else str(value)


def _admit(delivery: Message, address: str,
           admit: Callable[[BrokerMessage], AdmissionDisposition]) -> AdmissionDisposition:
    message_id = _scalar(delivery.id)
    body = delivery.body
    if isinstance(body, str):
        body = body.encode("utf-8")
    if not message_id.strip() or not isinstance(body, (bytes, memoryview)):
        return AdmissionDisposition.REJECT
    headers = {name: _scalar(value) for name, value in (delivery.properties or {}).items()}
    metadata = {"address": address}
    if delivery.correlation_id is not None:
        metadata["correlation_id"] = _scalar(delivery.correlation_id)
    if delivery.subject is not None:
        metadata["subject"] = delivery.subject
    message = BrokerMessage(message_id, bytes(body), headers, metadata, delivery.group_id)
    try:
        return admit(message)
    except Exception:
        # The host may have persisted before raising. Retry with the same logical ID.
        return AdmissionDisposition.RETRY


class _AmqpProvider:
    def __init__(self, url: str):
        self._url = url
        self._closed = Event()

    def run(self, input: MessagingInput, admit: Callable[[BrokerMessage], AdmissionDisposition],
            stop: Event) -> None:
        address = _address(input.options)
        if stop.is_set() or self._closed.is_set():
            return
        with closing(BlockingConnection(self._url, timeout=30, reconnect=False)) as connection:
            receiver = connection.create_receiver(address, credit=0, options=AtLeastOnce())
            while not stop.is_set() and not self._closed.is_set():
                try:
                    delivery = receiver.receive(timeout=0.25)
                except Timeout:
                    continue
                if stop.is_set() or self._closed.is_set():
                    receiver.release(delivered=False)
                    break
                result = _admit(delivery, address, admit)
                if result is AdmissionDisposition.ACCEPT:
                    receiver.accept()
                elif result is AdmissionDisposition.REJECT:
                    receiver.reject()
                else:
                    receiver.release(delivered=False)

    def send(self, output: MessagingOutput, message: BrokerMessage) -> None:
        address = _address(output.options)
        if not message.id.strip():
            raise ValueError("AMQP requires a non-empty message ID")
        if self._closed.is_set():
            raise RuntimeError("AMQP provider is closed")
        delivery = Message(id=message.id, body=message.body, inferred=True, durable=True,
                           properties=dict(message.headers), group_id=message.key,
                           correlation_id=message.metadata.get("correlation_id"),
                           subject=message.metadata.get("subject"))
        with closing(BlockingConnection(self._url, timeout=30, reconnect=False)) as connection:
            sender = connection.create_sender(address, options=AtLeastOnce())
            outcome = sender.send(delivery)
            if outcome.remote_state != Delivery.ACCEPTED:
                raise RuntimeError(f"AMQP send not confirmed: {outcome.remote_state}")

    def close(self) -> None:
        self._closed.set()
