"""Counts deliveries waiting for their receiver's lock and records how long each waited."""
from __future__ import annotations

from collections.abc import Iterator
from contextlib import contextmanager
import threading
import time

from autoorg_core.telemetry import delivery_metrics


class ReceiverWaitMeter:
    def __init__(self, org_name: str):
        self._org_name = org_name
        self._lock = threading.Lock()
        self._waiting = 0

    @property
    def waiting(self) -> int:
        with self._lock:
            return self._waiting

    @contextmanager
    def measure(self, target_kind: str) -> Iterator[None]:
        """Covers one wait, until the receiver is held or the wait failed."""
        started = time.monotonic()
        self._add(1, target_kind)
        try:
            yield
        finally:
            delivery_metrics().record_receiver_wait(time.monotonic() - started, self._org_name, target_kind)
            self._add(-1, target_kind)

    def _add(self, delta: int, target_kind: str) -> None:
        with self._lock:
            self._waiting += delta
        delivery_metrics().add_waiters(delta, self._org_name, target_kind)
