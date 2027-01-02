"""Finds the outer-graph threads that are parked on an approval."""
from __future__ import annotations

from _thread import LockType
from collections.abc import Iterator
from contextlib import contextmanager
from dataclasses import dataclass, field
import threading
from typing import Any
import uuid
from weakref import WeakKeyDictionary

from langgraph.checkpoint.memory import MemorySaver

_CORRELATION_METADATA_KEY = "autoorg_correlation_id"


@dataclass
class _Threads:
    lock: LockType = field(default_factory=threading.Lock)
    active: dict[str, int] = field(default_factory=dict)
    parked: dict[str, list[str]] = field(default_factory=dict)


_memory_threads: WeakKeyDictionary[MemorySaver, _Threads] = WeakKeyDictionary()
_memory_threads_lock = threading.Lock()


class ApprovalGates:
    """A correlation can have several parked threads. This process remembers its own; a persistent checkpointer also finds
    those of an earlier process by the correlation in their metadata."""

    def __init__(self, checkpointer: Any):
        self._checkpointer = checkpointer
        self._graph: Any = None
        self._memory = isinstance(checkpointer, MemorySaver)
        if self._memory:
            # Sharing a memory saver also shares its parked approvals and active thread reservations.
            with _memory_threads_lock:
                self._threads = _memory_threads.setdefault(checkpointer, _Threads())
        else:
            self._threads = _Threads()

    def attach(self, graph: Any) -> None:
        """Sets the compiled graph whose threads these are."""
        self._graph = graph

    @staticmethod
    def thread_config(thread_id: str, correlation_id: str) -> dict[str, Any]:
        return {"configurable": {"thread_id": thread_id}, "metadata": {_CORRELATION_METADATA_KEY: correlation_id}}

    def find_all(self, correlation_id: str) -> list[tuple[str, Any]]:
        """Each parked thread id with its state snapshot."""
        found = ((thread_id, self._find_parked(thread_id)) for thread_id in self._candidates(correlation_id))
        return [(thread_id, snapshot) for thread_id, snapshot in found if snapshot is not None]

    def find_for_batch(self, correlation_id: str, batch_id: str) -> tuple[str, Any] | None:
        """The parked thread that still has to acknowledge the batch, if any."""
        for thread_id, snapshot in self.find_all(correlation_id):
            if any(item["kind"] == "acknowledge" and item["batch"]["batch_id"] == batch_id
                   for item in snapshot.values.get("queue") or []):
                return thread_id, snapshot
        return None

    @contextmanager
    def select_thread(self, correlation_id: str, discriminator: str) -> Iterator[str]:
        """Reserves a thread for new input. A parked or active thread would discard or race another delivery's queue."""
        side = f"{correlation_id}#{discriminator}"
        with self._threads.lock:
            parked = self._find_parked(correlation_id) is not None
            side_parked = self._find_parked(side) is not None
            if not parked and correlation_id not in self._threads.active:
                thread_id = correlation_id
            elif not side_parked and side not in self._threads.active:
                thread_id = side
            else:
                thread_id = f"{side}#{uuid.uuid4().hex}"
                while thread_id in self._threads.active:
                    thread_id = f"{side}#{uuid.uuid4().hex}"
            self._threads.active[thread_id] = self._threads.active.get(thread_id, 0) + 1
        try:
            yield thread_id
        finally:
            self._release(thread_id)

    @contextmanager
    def running(self, thread_id: str) -> Iterator[None]:
        """Keeps an explicit graph invocation (including resume) reserved through all of its steps."""
        with self._threads.lock:
            self._threads.active[thread_id] = self._threads.active.get(thread_id, 0) + 1
        try:
            yield
        finally:
            self._release(thread_id)

    def _release(self, thread_id: str) -> None:
        with self._threads.lock:
            remaining = self._threads.active[thread_id] - 1
            if remaining:
                self._threads.active[thread_id] = remaining
            else:
                del self._threads.active[thread_id]

    def track(self, correlation_id: str, thread_id: str, is_parked: bool) -> None:
        with self._threads.lock:
            threads = self._threads.parked.setdefault(correlation_id, [])
            if is_parked and thread_id != correlation_id and thread_id not in threads:
                threads.append(thread_id)
            elif not is_parked and thread_id in threads:
                threads.remove(thread_id)
            if not threads:
                self._threads.parked.pop(correlation_id, None)

    def _find_parked(self, thread_id: str) -> Any | None:
        snapshot = self._graph.get_state({"configurable": {"thread_id": thread_id}})
        return snapshot if snapshot.interrupts else None

    def _candidates(self, correlation_id: str) -> list[str]:
        with self._threads.lock:
            thread_ids = [correlation_id, *self._threads.parked.get(correlation_id, [])]
        # MemorySaver.list(None) iterates its live defaultdict while get_state/put can create threads.
        # It cannot outlive this process, so the index shared by engines using it is sufficient.
        if self._checkpointer is not None and not self._memory:
            try:
                for checkpoint in self._checkpointer.list(None, filter={_CORRELATION_METADATA_KEY: correlation_id}):
                    thread_ids.append(checkpoint.config["configurable"]["thread_id"])
            except (NotImplementedError, TypeError, ValueError):
                pass
        return list(dict.fromkeys(thread_ids))
