"""AMQP 1.0 provider using Apache Qpid Proton."""

from base64 import b64encode
from collections.abc import Callable, Mapping
from contextlib import closing
from threading import Event
from urllib.parse import urlsplit

from proton import Data, Delivery, Described, Endpoint, Handler, Link, Message, Receiver, Timeout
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
    if isinstance(value, int):
        return str(int(value))
    return "" if value is None else str(value)


def _decode(encoded: bytes) -> Message:
    message = Message()
    message.decode(encoded)
    # Proton's Message decoder keeps only the final AMQP Data section.
    if isinstance(message.body, (bytes, memoryview)):
        remaining = memoryview(encoded)
        parts = []
        while remaining:
            data = Data()
            consumed = data.decode(remaining)
            data.rewind()
            data.next()
            section = data.get_object()
            if isinstance(section, Described) and section.descriptor in (0x75, "amqp:data:binary"):
                parts.append(bytes(section.value))
            remaining = remaining[consumed:]
        if parts:
            message.body = b"".join(parts)
    return message


def _ready(link: Receiver) -> bool:
    if link.state & Endpoint.REMOTE_CLOSED:
        raise ConnectionError("AMQP receiver closed unexpectedly")
    delivery = link.current
    return delivery is not None and (delivery.aborted or (delivery.readable and not delivery.partial))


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
            # Bypass BlockingReceiver's automatic Message.decode to preserve multipart bodies.
            link = connection.create_receiver(address, credit=0, handler=Handler(), options=AtLeastOnce()).link
            if link.remote_snd_settle_mode != Link.SND_UNSETTLED:
                raise ConnectionError("AMQP input requires unsettled deliveries")
            while not stop.is_set() and not self._closed.is_set():
                if not link.credit and link.current is None:
                    link.flow(1)
                try:
                    connection.wait(lambda: _ready(link), timeout=0.25)
                except Timeout:
                    continue
                delivery = link.current
                if delivery.aborted:
                    delivery.settle()
                    continue
                if delivery.settled:
                    raise ConnectionError("AMQP peer sent a pre-settled delivery")
                encoded = link.recv(delivery.pending)
                link.advance()
                result = AdmissionDisposition.RETRY
                if not stop.is_set() and not self._closed.is_set():
                    result = _admit(_decode(encoded), address, admit)
                delivery.update({
                    AdmissionDisposition.ACCEPT: Delivery.ACCEPTED,
                    AdmissionDisposition.REJECT: Delivery.REJECTED,
                }.get(result, Delivery.RELEASED))
                delivery.settle()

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
