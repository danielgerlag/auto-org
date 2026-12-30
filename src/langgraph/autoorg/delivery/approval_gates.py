"""Finds the outer-graph threads that are parked on an approval."""
from __future__ import annotations

import threading
from typing import Any
import uuid

_CORRELATION_METADATA_KEY = "autoorg_correlation_id"


class ApprovalGates:
    """A correlation can have several parked threads. This process remembers its own; a persistent checkpointer also finds
    those of an earlier process by the correlation in their metadata."""

    def __init__(self, checkpointer: Any):
        self._checkpointer = checkpointer
        self._graph: Any = None
        self._lock = threading.Lock()
        self._side_threads: dict[str, list[str]] = {}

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

    def select_thread(self, correlation_id: str, discriminator: str) -> str:
        """A thread for new input. Starting on a parked one would discard its queue and approvals, so a parked correlation
        gets a side thread."""
        if self._find_parked(correlation_id) is None:
            return correlation_id
        side = f"{correlation_id}#{discriminator}"
        return side if self._find_parked(side) is None else f"{side}#{uuid.uuid4().hex[:8]}"

    def track(self, correlation_id: str, thread_id: str, is_parked: bool) -> None:
        with self._lock:
            threads = self._side_threads.setdefault(correlation_id, [])
            if is_parked and thread_id != correlation_id and thread_id not in threads:
                threads.append(thread_id)
            elif not is_parked and thread_id in threads:
                threads.remove(thread_id)
            if not threads:
                self._side_threads.pop(correlation_id, None)

    def _find_parked(self, thread_id: str) -> Any | None:
        snapshot = self._graph.get_state({"configurable": {"thread_id": thread_id}})
        return snapshot if snapshot.interrupts else None

    def _candidates(self, correlation_id: str) -> list[str]:
        with self._lock:
            thread_ids = [correlation_id, *self._side_threads.get(correlation_id, [])]
        if self._checkpointer is not None:
            try:
                for checkpoint in self._checkpointer.list(None, filter={_CORRELATION_METADATA_KEY: correlation_id}):
                    thread_ids.append(checkpoint.config["configurable"]["thread_id"])
            except (NotImplementedError, TypeError, ValueError):
                pass
        return list(dict.fromkeys(thread_ids))
