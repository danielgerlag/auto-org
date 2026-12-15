"""Non-blocking, checkpointed flow control for internal outbox delivery (`[delivery]`)."""
from __future__ import annotations

from collections import deque
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
import random
import threading
import time
from typing import Any, Callable


class DeliveryDeferredError(Exception):
    """Raised during an internal outbox flush when a receiver permit or per-key lock is unavailable
    within `[delivery].receiver_wait_ms` or `[delivery].max_waiters_per_key`."""

    def __init__(self, reason: str) -> None:
        super().__init__(f"Internal delivery deferred: {reason}")
        self.reason = reason


@dataclass(frozen=True)
class DeliveryBinding:
    receiver_wait_ms: int | None = None
    max_waiters_per_key: int = 0
    max_hops: int = 0
    internal_concurrency: int = 64
    retry_concurrency: int = 32
    retry_backoff_min_ms: float = 25.0
    retry_backoff_max_ms: float = 2000.0
    targets: dict[str, int] = field(default_factory=dict)

    @classmethod
    def from_bindings(cls, bindings: dict[str, Any] | None) -> "DeliveryBinding":
        section = (bindings or {}).get("delivery") or {}
        if not isinstance(section, dict):
            return cls()
        backoff = section.get("retry_backoff_ms")
        bmin, bmax = (float(backoff[0]), float(backoff[1])) if isinstance(backoff, list) and len(backoff) == 2 else (25.0, 2000.0)
        targets: dict[str, int] = {}
        raw_targets = section.get("targets") or {}
        if isinstance(raw_targets, dict):
            for tname, tcfg in raw_targets.items():
                if isinstance(tcfg, dict) and tcfg.get("max_concurrency") is not None:
                    targets[str(tname)] = int(tcfg["max_concurrency"])
        wait_raw = section.get("receiver_wait_ms")
        return cls(
            receiver_wait_ms=int(wait_raw) if wait_raw is not None else None,
            max_waiters_per_key=int(section.get("max_waiters_per_key") or 0),
            max_hops=int(section.get("max_hops") or 0),
            internal_concurrency=max(1, int(section.get("internal_concurrency") or 64)),
            retry_concurrency=max(1, int(section.get("retry_concurrency") or 32)),
            retry_backoff_min_ms=bmin,
            retry_backoff_max_ms=bmax,
            targets=targets,
        )

    def target_max_concurrency(self, target: str) -> int:
        return self.targets.get(target, 0)


class _Permit:
    def __init__(self, gate: "PriorityPermitGate") -> None:
        self._gate = gate
        self._released = False
        self._lock = threading.Lock()

    def release(self) -> None:
        with self._lock:
            if self._released:
                return
            self._released = True
        self._gate._release()

    def __enter__(self) -> "_Permit":
        return self

    def __exit__(self, *exc: Any) -> None:
        self.release()


class _Waiter:
    __slots__ = ("event", "granted", "cancelled")

    def __init__(self) -> None:
        self.event = threading.Event()
        self.granted = False
        self.cancelled = False


class PriorityPermitGate:
    """Thread-safe permit gate with strict priority for deferred retries (aging) over fresh work,
    optional waiter cap, and optional bounded wait time."""

    def __init__(self, max_permits: int) -> None:
        if max_permits < 1:
            raise ValueError("max_permits must be >= 1")
        self.max_permits = max_permits
        self._available = max_permits
        self._lock = threading.Lock()
        self._retry_waiters: deque[_Waiter] = deque()
        self._fresh_waiters: deque[_Waiter] = deque()

    @property
    def is_busy(self) -> bool:
        with self._lock:
            return self._available == 0

    @property
    def waiter_count(self) -> int:
        with self._lock:
            return len(self._retry_waiters) + len(self._fresh_waiters)

    def acquire_unbounded(self, is_retry: bool = False) -> _Permit:
        permit = self.try_acquire(is_retry=is_retry, wait_ms=None, max_waiters=0)
        assert permit is not None
        return permit

    def try_acquire(self, is_retry: bool = False, wait_ms: int | None = None, max_waiters: int = 0) -> _Permit | None:
        with self._lock:
            if self._available > 0 and (is_retry or not self._retry_waiters):
                self._available -= 1
                return _Permit(self)
            if max_waiters > 0 and (len(self._retry_waiters) + len(self._fresh_waiters)) >= max_waiters:
                return None
            if wait_ms == 0:
                return None
            waiter = _Waiter()
            (self._retry_waiters if is_retry else self._fresh_waiters).append(waiter)

        timeout_sec = None if wait_ms is None else max(0.0, wait_ms / 1000.0)
        waiter.event.wait(timeout=timeout_sec)

        raced_grant = False
        with self._lock:
            if waiter.granted:
                if waiter.event.is_set():
                    return _Permit(self)
                raced_grant = True
            else:
                waiter.cancelled = True
                queue = self._retry_waiters if is_retry else self._fresh_waiters
                try:
                    queue.remove(waiter)
                except ValueError:
                    pass
        if raced_grant:
            self._release()
        return None

    def _release(self) -> None:
        next_waiter: _Waiter | None = None
        with self._lock:
            next_waiter = self._dequeue_live(self._retry_waiters) or self._dequeue_live(self._fresh_waiters)
            if next_waiter is None:
                self._available += 1
                return
            next_waiter.granted = True
        next_waiter.event.set()

    @staticmethod
    def _dequeue_live(queue: deque[_Waiter]) -> _Waiter | None:
        while queue:
            w = queue.popleft()
            if not w.cancelled:
                return w
        return None


class InternalDeliveryController:
    """Manages per-target concurrency permits, per-key locks with waiter caps and aging,
    separate concurrency pools for fresh internal vs. deferred-retry work, and `max_hops` cycle breaking."""

    def __init__(self, org_name: str, binding: DeliveryBinding | None = None) -> None:
        self.org_name = org_name
        self.binding = binding or DeliveryBinding()
        self._guard = threading.Lock()
        self._target_gates: dict[str, PriorityPermitGate] = {}
        self._key_locks: dict[str, PriorityPermitGate] = {}
        self._retry_attempts: dict[str, int] = {}
        self._scheduled_retries: set[str] = set()
        self._active_retries = 0
        self._idle_cond = threading.Condition(self._guard)
        self._closed = False
        self._timers: set[threading.Timer] = set()
        self._internal_pool = threading.Semaphore(max(1, self.binding.internal_concurrency))
        self._internal_local = threading.local()
        self._retry_pool = ThreadPoolExecutor(
            max_workers=max(1, self.binding.retry_concurrency),
            thread_name_prefix="aorg-delivery-retry",
        )
        self._deferred_count = 0
        self._retry_count = 0
        self._max_hops_exceeded_count = 0

    @classmethod
    def from_bindings(cls, org_name: str, bindings: dict[str, Any] | None) -> "InternalDeliveryController":
        return cls(org_name, DeliveryBinding.from_bindings(bindings))

    @property
    def deferred_count(self) -> int:
        with self._guard:
            return self._deferred_count

    @property
    def retry_count(self) -> int:
        with self._guard:
            return self._retry_count

    @property
    def max_hops_exceeded_count(self) -> int:
        with self._guard:
            return self._max_hops_exceeded_count

    @property
    def pending_deferred_count(self) -> int:
        with self._guard:
            return len(self._scheduled_retries) + self._active_retries

    def get_key_lock(self, lock_key: str) -> PriorityPermitGate:
        with self._guard:
            gate = self._key_locks.get(lock_key)
            if gate is None:
                gate = PriorityPermitGate(1)
                self._key_locks[lock_key] = gate
            return gate

    def acquire_target_permit_or_defer(self, target: str, is_internal: bool, is_retry: bool) -> _Permit | None:
        cap = self.binding.target_max_concurrency(target)
        if cap <= 0:
            return None
        with self._guard:
            gate = self._target_gates.get(target)
            if gate is None:
                gate = PriorityPermitGate(cap)
                self._target_gates[target] = gate
        if not is_internal:
            return gate.acquire_unbounded(is_retry=False)
        permit = gate.try_acquire(is_retry=is_retry, wait_ms=self.binding.receiver_wait_ms, max_waiters=0)
        if permit is None:
            raise DeliveryDeferredError(f"target_concurrency:{target}")
        return permit

    def acquire_key_lock(self, lock_key: str, is_internal: bool, is_retry: bool) -> _Permit:
        gate = self.get_key_lock(lock_key)
        if not is_internal:
            return gate.acquire_unbounded(is_retry=False)
        permit = gate.try_acquire(
            is_retry=is_retry,
            wait_ms=self.binding.receiver_wait_ms,
            max_waiters=self.binding.max_waiters_per_key,
        )
        if permit is None:
            raise DeliveryDeferredError(f"key_contended:{lock_key}")
        return permit

    def is_hop_limit_exceeded(self, next_hop_count: int) -> bool:
        if self.binding.max_hops <= 0 or next_hop_count <= self.binding.max_hops:
            return False
        with self._guard:
            self._max_hops_exceeded_count += 1
        return True

    def record_deferred(self) -> None:
        with self._guard:
            self._deferred_count += 1

    def mark_acknowledged(self, batch_key: str) -> None:
        with self._guard:
            self._retry_attempts.pop(batch_key, None)

    def run_in_internal_pool(self, fn: Callable[[], Any]) -> Any:
        """Executes fresh internal batch delivery inside the separate `internal_concurrency` pool."""
        if getattr(self._internal_local, "in_pool", False):
            return fn()
        self._internal_pool.acquire()
        self._internal_local.in_pool = True
        try:
            return fn()
        finally:
            self._internal_local.in_pool = False
            self._internal_pool.release()

    def schedule_deferred_retry(self, batch_key: str, retry_fn: Callable[[], None]) -> None:
        with self._guard:
            if self._closed or batch_key in self._scheduled_retries:
                return
            self._scheduled_retries.add(batch_key)
            attempt = min(self._retry_attempts.get(batch_key, 0) + 1, 16)
            self._retry_attempts[batch_key] = attempt

        min_ms = max(0.0, self.binding.retry_backoff_min_ms)
        max_ms = max(min_ms, self.binding.retry_backoff_max_ms)
        exp_ms = min(max_ms, min_ms * (2 ** min(attempt - 1, 10)))
        delay_sec = (exp_ms * (0.5 + random.random() * 0.5)) / 1000.0

        def _submit() -> None:
            with self._guard:
                if self._closed:
                    self._scheduled_retries.discard(batch_key)
                    self._idle_cond.notify_all()
                    return
                self._active_retries += 1
                self._scheduled_retries.discard(batch_key)
                self._retry_count += 1
            try:
                self._retry_pool.submit(_run)
            except RuntimeError:
                with self._guard:
                    self._active_retries -= 1
                    self._idle_cond.notify_all()

        def _run() -> None:
            try:
                retry_fn()
            finally:
                with self._guard:
                    self._active_retries -= 1
                    self._idle_cond.notify_all()

        if delay_sec <= 0:
            _submit()
            return

        timer: threading.Timer

        def _on_timer() -> None:
            with self._guard:
                self._timers.discard(timer)
            _submit()

        timer = threading.Timer(delay_sec, _on_timer)
        timer.daemon = True
        with self._guard:
            if self._closed:
                self._scheduled_retries.discard(batch_key)
                self._idle_cond.notify_all()
                return
            self._timers.add(timer)
        timer.start()

    def wait_for_deferred_deliveries(self, timeout_sec: float | None = None) -> bool:
        deadline = None if timeout_sec is None else time.monotonic() + timeout_sec
        with self._guard:
            while self._scheduled_retries or self._active_retries > 0:
                if deadline is not None:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        return False
                    self._idle_cond.wait(timeout=remaining)
                else:
                    self._idle_cond.wait(timeout=0.5)
            return True

    def close(self) -> None:
        with self._guard:
            self._closed = True
            timers = list(self._timers)
            self._timers.clear()
            self._scheduled_retries.clear()
            self._idle_cond.notify_all()
        for t in timers:
            t.cancel()
        self._retry_pool.shutdown(wait=True, cancel_futures=True)
