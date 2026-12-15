"""Synchronous-path ingress admission control (`[ingress] max_inflight`, `max_waiters_per_key`).

Mirrors .NET `IngressAdmissionController`: one controller per org scope per process. Hosts call `admit()` for each
public ingress request; the engine calls `enter_key_wait()` before a public ingress root waits on a per-key lock.
Only public ingress roots are counted.
"""
from __future__ import annotations

import math
import threading
import time
from typing import Any

from .telemetry import ingress_metrics

INGRESS_SATURATED = "ingress_saturated"
KEY_SATURATED = "key_saturated"
MIN_RETRY_AFTER_SEC = 1
MAX_RETRY_AFTER_SEC = 300
_EWMA_ALPHA = 0.2


class IngressBackpressureError(RuntimeError):
    """A public ingress request was shed by admission control. Hosts reply `429` with `Retry-After`."""

    def __init__(self, code: str, retry_after_sec: int, message: str) -> None:
        super().__init__(message)
        self.code = code
        self.retry_after_sec = retry_after_sec


def compute_retry_after_sec(ewma_sec: float | None, waiters: int = 1) -> int:
    """`ceil(waiters × ewma)` clamped to [1, 300] s; 1 s before any sample."""
    if ewma_sec is None or not math.isfinite(ewma_sec):
        return MIN_RETRY_AFTER_SEC
    raw = math.ceil(max(1, waiters) * ewma_sec)
    return int(min(MAX_RETRY_AFTER_SEC, max(MIN_RETRY_AFTER_SEC, raw)))


class _Release:
    def __init__(self, fn: Any) -> None:
        self._fn = fn
        self._done = False
        self._lock = threading.Lock()

    def release(self) -> None:
        with self._lock:
            if self._done:
                return
            self._done = True
        self._fn()

    def __enter__(self) -> _Release:
        return self

    def __exit__(self, *args: Any) -> None:
        self.release()


class IngressAdmissionController:
    def __init__(self, org_name: str, max_inflight: int = 0, max_waiters_per_key: int = 0) -> None:
        self.org_name = org_name
        self.max_inflight = max(0, int(max_inflight))
        self.max_waiters_per_key = max(0, int(max_waiters_per_key))
        self._lock = threading.Lock()
        self._inflight = 0
        self._sync_waiters = 0
        self._key_waiters: dict[str, int] = {}
        self._ewma_sec: float | None = None
        self._attrs = {"org.name": org_name}
        ingress_metrics().register(self)

    @classmethod
    def from_bindings(cls, org_name: str, bindings: dict[str, Any] | None) -> IngressAdmissionController:
        cfg = (bindings or {}).get("ingress") or {}
        return cls(org_name, int(cfg.get("max_inflight", 0)), int(cfg.get("max_waiters_per_key", 0)))

    @property
    def inflight(self) -> int:
        with self._lock:
            return self._inflight

    @property
    def sync_waiters(self) -> int:
        with self._lock:
            return self._sync_waiters

    def admit(self) -> _Release:
        """Admit one public ingress request or raise `IngressBackpressureError`. Release the lease when its work ends."""
        with self._lock:
            if self.max_inflight > 0 and self._inflight >= self.max_inflight:
                raise self._reject(INGRESS_SATURATED, compute_retry_after_sec(self._ewma_sec),
                                   f"Ingress is saturated ({self._inflight} of {self.max_inflight} requests in flight).")
            self._inflight += 1
        ingress_metrics().admitted(self._attrs)
        ingress_metrics().inflight(1, self._attrs)
        started = time.monotonic()

        def done() -> None:
            elapsed = time.monotonic() - started
            with self._lock:
                self._inflight -= 1
                prev = self._ewma_sec
                self._ewma_sec = elapsed if prev is None else prev + _EWMA_ALPHA * (elapsed - prev)
            ingress_metrics().inflight(-1, self._attrs)

        return _Release(done)

    def enter_key_wait(self, lock_key: str, lock_busy: bool) -> _Release | None:
        """Register a public ingress root about to wait on per-key lock `lock_key`; `None` when the lock is free.
        Raises `IngressBackpressureError` when the key already has the maximum waiters."""
        if not lock_busy:
            return None
        with self._lock:
            waiters = self._key_waiters.get(lock_key, 0)
            if self.max_waiters_per_key > 0 and waiters >= self.max_waiters_per_key:
                raise self._reject(KEY_SATURATED, compute_retry_after_sec(self._ewma_sec, waiters),
                                   f"Too many requests are waiting for the same key ({waiters} of {self.max_waiters_per_key}).")
            self._key_waiters[lock_key] = waiters + 1
            self._sync_waiters += 1

        def leave() -> None:
            with self._lock:
                self._sync_waiters -= 1
                left = self._key_waiters.get(lock_key, 0) - 1
                if left > 0:
                    self._key_waiters[lock_key] = left
                else:
                    self._key_waiters.pop(lock_key, None)

        return _Release(leave)

    def _reject(self, code: str, retry_after_sec: int, message: str) -> IngressBackpressureError:
        ingress_metrics().rejected({**self._attrs, "reason": code})
        return IngressBackpressureError(code, retry_after_sec, message)
