"""Azure Storage Queues transport for AutoOrg."""
from __future__ import annotations

import json
import logging
from collections.abc import Callable, Mapping
from threading import Event

from autoorg_core.messaging import (
    AdmissionDisposition, BrokerMessage, MessagingConnection, MessagingInput, MessagingOutput,
)
from azure.storage.queue import QueueClient, QueueMessage

_log = logging.getLogger(__name__)


def _required(options: Mapping[str, str], name: str) -> str:
    value = options.get(name)
    if not value or not value.strip():
        raise ValueError(f"azure-storage requires '{name}'.")
    return value


def _number(options: Mapping[str, str], name: str, default: int, maximum: int) -> int:
    value = options.get(name, str(default))
    if not value.isascii() or not value.isdecimal() or not 1 <= int(value) <= maximum:
        raise ValueError(f"'{name}' must be between 1 and {maximum}.")
    return int(value)


def _envelope(options: Mapping[str, str]) -> bool:
    value = options.get("envelope", "false").strip().lower()
    if value not in ("true", "false"):
        raise ValueError("envelope must be true or false.")
    return value == "true"


def _invalid_number(value: str) -> None:
    raise ValueError(f"Invalid JSON number: {value}")


def _decode(delivery: QueueMessage, queue: str, envelope: bool) -> BrokerMessage:
    metadata = {"queue": queue, "message_id": delivery.id, "dequeue_count": str(delivery.dequeue_count)}
    text = delivery.content
    if not isinstance(text, str):
        raise ValueError("Expected JSON text.")
    data = json.loads(text, parse_constant=_invalid_number)
    if not envelope:
        return BrokerMessage(delivery.id, text.encode(), {}, metadata)
    if not isinstance(data, dict):
        raise ValueError("Expected an envelope object.")
    identity, body, headers, key = (data.get(k) for k in ("id", "body", "headers", "key"))
    if (not isinstance(identity, str) or not identity.strip() or not isinstance(body, str)
            or not isinstance(headers, dict) or not all(isinstance(v, str) for v in headers.values())
            or (key is not None and not isinstance(key, str))):
        raise ValueError("Invalid Azure Storage envelope.")
    json.loads(body, parse_constant=_invalid_number)
    return BrokerMessage(identity, body.encode(), headers, metadata, key)


class AzureStorageFactory:
    provider = "azure-storage"

    def create(self, connection: MessagingConnection) -> AzureStorageProvider:
        return AzureStorageProvider(_required(connection.options, "connection_string"))


class AzureStorageProvider:
    def __init__(self, connection_string: str):
        self._connection_string = connection_string
        self._closed = Event()

    def _client(self, queue: str) -> QueueClient:
        return QueueClient.from_connection_string(
            self._connection_string, queue, connection_timeout=5, read_timeout=10, retry_total=0,
        )

    def _send_confirmed(self, queue: str, text: str) -> None:
        with self._client(queue) as client:
            if not client.send_message(text).id:
                raise OSError("Azure Storage did not confirm the message ID.")

    def send(self, output: MessagingOutput, message: BrokerMessage) -> None:
        if self._closed.is_set():
            raise RuntimeError("Azure Storage provider is closed.")
        queue = _required(output.options, "queue")
        text = message.body.decode()
        json.loads(text, parse_constant=_invalid_number)
        if _envelope(output.options):
            if not message.id.strip():
                raise ValueError("Envelope requires an id.")
            text = json.dumps({"id": message.id, "body": text, "headers": dict(message.headers),
                               "key": message.key}, ensure_ascii=False, separators=(",", ":"))
        elif message.headers or message.key is not None:
            raise ValueError("Azure Storage Queues require envelope=true for headers or key.")
        self._send_confirmed(queue, text)

    def run(self, input: MessagingInput, admit: Callable[[BrokerMessage], AdmissionDisposition], stop: Event) -> None:
        options = input.options
        name = _required(options, "queue")
        poison = options.get("poison_queue", name + "-poison")
        if poison == name or not poison.strip() or len(poison) > 63:
            raise ValueError("Set poison_queue to a distinct queue name of at most 63 characters.")
        visibility = _number(options, "visibility_timeout_seconds", 30, 604800)
        limit = _number(options, "max_dequeue_count", 5, 2147483647)
        envelope = _envelope(options)
        with self._client(name) as queue:
            while not stop.is_set() and not self._closed.is_set():
                delivery = queue.receive_message(visibility_timeout=visibility)
                if stop.is_set() or self._closed.is_set():
                    return
                if delivery is None:
                    stop.wait(0.5)
                    continue
                result = AdmissionDisposition.REJECT
                if delivery.dequeue_count <= limit:
                    try:
                        message = _decode(delivery, name, envelope)
                    except (ValueError, RecursionError):
                        _log.warning("Invalid Azure Storage message %s; sending to poison queue", delivery.id)
                    else:
                        try:
                            result = admit(message)
                        except Exception:
                            _log.warning("Admission failed for Azure Storage message %s", delivery.id)
                            result = AdmissionDisposition.RETRY
                if result is AdmissionDisposition.RETRY and delivery.dequeue_count < limit:
                    continue
                if result in (AdmissionDisposition.REJECT, AdmissionDisposition.RETRY):
                    self._send_confirmed(poison, delivery.content)
                elif result is not AdmissionDisposition.ACCEPT:
                    raise ValueError("Unknown admission disposition.")
                queue.delete_message(delivery)

    def close(self) -> None:
        self._closed.set()
