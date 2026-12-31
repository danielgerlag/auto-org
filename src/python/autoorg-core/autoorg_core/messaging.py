"""Broker-neutral contracts. Only explicitly requested provider entry points are loaded."""
from __future__ import annotations

from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from enum import Enum
from importlib.metadata import entry_points
from threading import Event
from typing import Any, Protocol


@dataclass(frozen=True)
class MessagingConnection:
    name: str
    provider: str
    options: Mapping[str, str] = field(repr=False)


@dataclass(frozen=True)
class MessageValue:
    path: str | None
    literal: Any = None
    convert: str | None = None
    default: Any = None


@dataclass(frozen=True)
class MessageFilter:
    path: str
    expected: Any


@dataclass(frozen=True)
class MessagingInput:
    name: str
    connection: str
    message: str
    target: str
    sender: str
    options: Mapping[str, str] = field(repr=False)
    map: Mapping[str, MessageValue] | None = None
    correlation_id: MessageValue | None = None
    filter: MessageFilter | None = None


@dataclass(frozen=True)
class MessagingOutput:
    name: str
    connection: str
    message: str
    options: Mapping[str, str] = field(repr=False)
    body: Mapping[str, MessageValue] | None = None
    headers: Mapping[str, MessageValue] | None = None
    key: MessageValue | None = None
    filter: MessageFilter | None = None


@dataclass(frozen=True)
class BrokerMessage:
    """A logical ID survives retries; it is not a settlement handle."""
    id: str
    body: bytes
    headers: Mapping[str, str]
    metadata: Mapping[str, str]
    key: str | None = None


class AdmissionDisposition(Enum):
    RETRY = "retry"
    ACCEPT = "accept"
    REJECT = "reject"


class MessagingProvider(Protocol):
    def run(self, input: MessagingInput, admit: Callable[[BrokerMessage], AdmissionDisposition], stop: Event) -> None:
        """Block until stopped. Ack only ACCEPT. Retry exceptions; never commit past an unsettled delivery."""
        ...

    def send(self, output: MessagingOutput, message: BrokerMessage) -> None:
        """Return only after broker confirmation; raise on failure or uncertainty."""
        ...

    def close(self) -> None: ...


class MessagingProviderFactory(Protocol):
    @property
    def provider(self) -> str: ...

    def create(self, connection: MessagingConnection) -> MessagingProvider: ...


def discover_provider(provider: str) -> MessagingProviderFactory:
    entries = list(entry_points(group="autoorg.messaging", name=provider))
    if len(entries) != 1:
        raise ValueError(f"Expected one autoorg.messaging provider for '{provider}', found {len(entries)}.")
    factory: MessagingProviderFactory = entries[0].load()()
    if factory.provider != provider:
        raise ValueError(f"Messaging factory does not match entry point '{provider}'.")
    return factory
