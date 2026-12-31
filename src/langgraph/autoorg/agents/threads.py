"""Serializes agent turns and remembers which envelopes they processed (.NET `AgentThreads`)."""
from __future__ import annotations

from collections.abc import Iterator
from contextlib import ExitStack, contextmanager, nullcontext
import copy
import threading
from typing import Any

from autoorg_core.thread_store import ThreadStore

from ..receiver_wait_meter import ReceiverWaitMeter
from .activation import AgentActivation


class AgentThreads:
    """A threaded agent's turns queue on its conversation, any other agent's on the envelope. The process-local lock is
    always taken before the store's."""

    def __init__(self, store: ThreadStore, waits: ReceiverWaitMeter):
        self._store = store
        self._waits = waits
        self._locks: dict[str, threading.Lock] = {}
        self._locks_guard = threading.Lock()

    def find_conversation_lock(self, activation: AgentActivation) -> tuple[str, bool] | None:
        """The name of the lock a threaded activation will queue on and whether it is busy. None without a conversation."""
        if activation.thread_key is None:
            return None
        name = f"{activation.agent_name}::{activation.thread_key}"
        return name, self._lock(name).locked()

    @contextmanager
    def enter(self, activation: AgentActivation, ingress_wait: Any = None) -> Iterator[AgentThread]:
        """Holds the activation's locks. `ingress_wait` is its place in the ingress queue, given up as soon as the local
        lock is held."""
        threaded = activation.thread_key is not None
        owner = activation.agent_name if threaded else _processed_name(activation.agent_name)
        key = activation.thread_key if threaded else activation.envelope_id
        with ExitStack() as held:
            if key is not None:
                with self._waits.measure("agent") if threaded else nullcontext():
                    held.enter_context(self._lock(f"{owner}::{key}"))
                    if ingress_wait is not None:
                        ingress_wait.release()
                    held.enter_context(self._store.acquire_distributed_lock(owner, key))
            yield AgentThread(self._store, activation, [(owner, key)] if key is not None else [])

    def _lock(self, name: str) -> threading.Lock:
        with self._locks_guard:
            return self._locks.setdefault(name, threading.Lock())


class AgentThread:
    """A held agent thread: its saved conversation, and what it emitted for each envelope it processed."""

    def __init__(self, store: ThreadStore, activation: AgentActivation, locks: list[tuple[str, str]]):
        self.locks = locks
        """The store locks this turn holds, as (name, key)."""
        self._store = store
        self._agent_name = activation.agent_name
        self._thread_key = activation.thread_key
        self._envelope_id = activation.envelope_id
        self._processed_name = _processed_name(activation.agent_name)
        self._processed_key = activation.envelope_id if self._thread_key is None else self._thread_key
        self._processed: dict[str, list[dict[str, Any]]] = {}
        self.history: list[dict[str, Any]] | None = None
        """The saved conversation. `find_replay` loads it, unless the envelope was already processed."""

    def find_replay(self) -> list[dict[str, Any]] | None:
        """The messages an earlier turn emitted for this envelope, or None when no turn processed it."""
        if self._processed_key is None:
            return None
        for entry in self._store.load(self._processed_name, self._processed_key) or []:
            self._add_processed(entry)
        if self._thread_key is not None and self._envelope_id not in self._processed:
            history = self._store.load(self._agent_name, self._thread_key)
            if history and "role" not in history[0]:
                # Not every store writes the conversation and the processed list together. After a crash in between, only the
                # conversation has its turn. List it before another turn replaces the conversation.
                if self._add_processed(history.pop(0)):
                    self._store.save(self._processed_name, self._processed_key, self._list_processed())
            self.history = history
        return copy.deepcopy(self._processed.get(self._envelope_id))

    def save(self, history: list[dict[str, Any]] | None, emitted: list[dict[str, Any]]) -> None:
        """Marks the envelope processed, together with the conversation when there is one to save. The conversation starts
        with the entry of its last turn."""
        if self._envelope_id is None:
            if history is not None and self._thread_key is not None:
                self._store.save(self._agent_name, self._thread_key, history)
            return
        assert self._processed_key is not None
        self._processed[self._envelope_id] = copy.deepcopy(emitted)
        processed = self._list_processed()
        if history is not None and self._thread_key is not None:
            last_turn = {"envelope_id": self._envelope_id, "emitted": emitted}
            self._store.save_with_processed(self._agent_name, self._thread_key, [last_turn, *history], processed)
        else:
            self._store.save(self._processed_name, self._processed_key, processed)

    def _add_processed(self, entry: Any) -> bool:
        """Adds an entry unless it is known. One without messages, or that is only an envelope id, replays nothing."""
        envelope_id, emitted = (entry.get("envelope_id"), entry.get("emitted")) if isinstance(entry, dict) else (entry, None)
        if not isinstance(envelope_id, str) or envelope_id in self._processed:
            return False
        self._processed[envelope_id] = list(emitted) if isinstance(emitted, list) else []
        return True

    def _list_processed(self) -> list[dict[str, Any]]:
        return [{"envelope_id": id_, "emitted": messages} for id_, messages in sorted(self._processed.items())]


def _processed_name(agent_name: str) -> str:
    return f"__agent_processed__:{agent_name}"
