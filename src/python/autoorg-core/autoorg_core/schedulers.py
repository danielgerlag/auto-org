"""
Scalable, zero-busy-poll schedulers for `.aorg` deterministic actor timers and durable reminders:
  - `ActorTimerScheduler`: ONE min-heap (`heapq`) + ONE `threading.Condition` daemon thread
    (no thread-per-timer leaks, drift-free repeating ticks, O(1) lazy cancel, injectable clock).
  - `ReminderStore` + `InMemoryReminderStore` + `JsonDirReminderStore` + `create_reminder_store`:
    backend-agnostic durable reminder persistence (`in_memory`, `json_dir`, `postgres`, `azure_table`, `cosmos`).
  - `ReminderScheduler`: exact-deadline sleep until `peek_next_due()` + push wakeup via
    `start_wakeup_listener()` (0 idle QPS, ~0 ms jitter, optional low-frequency safety reconcile).
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
import hashlib
import heapq
import json
import os
from pathlib import Path
import threading
import time
from typing import Any, Callable
import uuid


@dataclass(frozen=True)
class ScheduledTimerFire:
    actor_name: str
    key: str
    timer_name: str
    correlation_id: str
    schedule_id: str
    tick_seq: int


class _TimerNode:
    __slots__ = (
        "composite_key", "actor_name", "key", "timer_name",
        "correlation_id", "schedule_id", "due_at", "period",
        "tick_seq", "cancelled", "order_id",
    )

    def __init__(
        self,
        composite_key: str,
        actor_name: str,
        key: str,
        timer_name: str,
        correlation_id: str,
        schedule_id: str,
        due_at: float,
        period: float | None,
        order_id: int,
    ) -> None:
        self.composite_key = composite_key
        self.actor_name = actor_name
        self.key = key
        self.timer_name = timer_name
        self.correlation_id = correlation_id
        self.schedule_id = schedule_id
        self.due_at = due_at
        self.period = period
        self.tick_seq = 0
        self.cancelled = False
        self.order_id = order_id


class ActorTimerScheduler:
    """Single min-heap + single Condition thread scheduler for ephemeral actor timers."""

    def __init__(
        self,
        on_fire: Callable[[ScheduledTimerFire], None],
        clock: Callable[[], float] | None = None,
    ) -> None:
        self._on_fire = on_fire
        self._clock = clock or time.time
        self._lock = threading.Lock()
        self._cond = threading.Condition(self._lock)
        self._heap: list[tuple[float, int, _TimerNode]] = []
        self._active: dict[str, _TimerNode] = {}
        self._seq = 0
        self._closed = False
        self._pool = ThreadPoolExecutor(max_workers=4, thread_name_prefix="aorg-timer")
        self._thread = threading.Thread(target=self._run, name="aorg-timer-wheel", daemon=True)
        self._thread.start()

    @property
    def active_count(self) -> int:
        with self._lock:
            return len(self._active)

    @staticmethod
    def _make_key(actor_name: str, key: str, timer_name: str) -> str:
        return f"{actor_name}\x1f{key}\x1f{timer_name}"

    def schedule(
        self,
        actor_name: str,
        key: str,
        timer_name: str,
        correlation_id: str,
        after_sec: float,
        every_sec: float | None = None,
    ) -> None:
        ck = self._make_key(actor_name, key, timer_name)
        now = self._clock()
        due_at = now + max(0.0, after_sec)
        period = every_sec if (every_sec is not None and every_sec > 0) else None
        with self._cond:
            if self._closed:
                return
            old = self._active.get(ck)
            if old is not None:
                old.cancelled = True
            self._seq += 1
            node = _TimerNode(
                ck, actor_name, key, timer_name, correlation_id,
                uuid.uuid4().hex[:8], due_at, period, self._seq,
            )
            self._active[ck] = node
            heapq.heappush(self._heap, (due_at, node.order_id, node))
            self._cond.notify()

    def cancel(self, actor_name: str, key: str, timer_name: str) -> bool:
        ck = self._make_key(actor_name, key, timer_name)
        with self._cond:
            old = self._active.pop(ck, None)
            if old is None:
                return False
            old.cancelled = True
            self._cond.notify()
            return True

    def notify_clock_advanced(self) -> None:
        """Used by deterministic virtual-clock tests to wake the heap immediately."""
        with self._cond:
            self._cond.notify()

    def _run(self) -> None:
        while True:
            to_fire: list[ScheduledTimerFire] = []
            with self._cond:
                while not self._closed:
                    while self._heap and self._heap[0][2].cancelled:
                        heapq.heappop(self._heap)
                    if not self._heap:
                        self._cond.wait()
                        continue
                    now = self._clock()
                    due_at, _, head = self._heap[0]
                    if due_at > now:
                        self._cond.wait(timeout=min(due_at - now, 3600.0))
                        continue
                    # Drain all currently due entries
                    while self._heap:
                        d, _, node = self._heap[0]
                        if node.cancelled:
                            heapq.heappop(self._heap)
                            continue
                        if d > now:
                            break
                        heapq.heappop(self._heap)
                        node.tick_seq += 1
                        to_fire.append(ScheduledTimerFire(
                            node.actor_name, node.key, node.timer_name,
                            node.correlation_id, node.schedule_id, node.tick_seq,
                        ))
                        if node.period is not None:
                            nxt = d + node.period
                            if nxt <= now:
                                nxt = now + node.period
                            node.due_at = nxt
                            self._seq += 1
                            node.order_id = self._seq
                            heapq.heappush(self._heap, (nxt, node.order_id, node))
                        else:
                            if self._active.get(node.composite_key) is node:
                                self._active.pop(node.composite_key, None)
                    break
                if self._closed:
                    return

            for fire in to_fire:
                if self._closed:
                    return
                try:
                    self._pool.submit(self._safe_fire, fire)
                except RuntimeError:
                    return

    def _safe_fire(self, fire: ScheduledTimerFire) -> None:
        try:
            self._on_fire(fire)
        except Exception:
            pass

    def close(self) -> None:
        with self._cond:
            if self._closed:
                return
            self._closed = True
            for node in self._active.values():
                node.cancelled = True
            self._active.clear()
            self._heap.clear()
            self._cond.notify_all()
        self._thread.join(timeout=2.0)
        self._pool.shutdown(wait=False, cancel_futures=True)


@dataclass(frozen=True)
class DueReminderTick:
    actor_name: str
    key: str
    reminder_name: str
    correlation_id: str
    tick_seq: int
    schedule_id: str = ""


@dataclass(frozen=True)
class ScheduledReminderInfo:
    actor_name: str
    key: str
    reminder_name: str
    correlation_id: str
    next_due_at: float
    period_sec: float | None
    tick_seq: int


class ReminderStore:
    """Backend-agnostic durable reminder store contract (mirrors `.NET` `IReminderStore`)."""

    safety_reconcile_sec: float | None = 60.0

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        raise NotImplementedError

    def cancel(self, actor_name: str, key: str, reminder_name: str) -> None:
        raise NotImplementedError

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        raise NotImplementedError

    def claim_due(self, actor_prefix: str | None = None) -> list[DueReminderTick]:
        raise NotImplementedError

    def list_active(self, actor_prefix: str | None = None) -> list[ScheduledReminderInfo]:
        raise NotImplementedError

    def start_wakeup_listener(self, on_earlier_due: Callable[[], None]) -> Callable[[], None] | None:
        return None

    def close(self) -> None:
        return


class InMemoryReminderStore(ReminderStore):
    safety_reconcile_sec: float | None = None  # local instant push; zero background polling!

    def __init__(self, clock: Callable[[], float] | None = None) -> None:
        self._clock = clock or time.time
        self._lock = threading.Lock()
        self._entries: dict[tuple[str, str, str], dict[str, Any]] = {}
        self._listeners: list[Callable[[], None]] = []

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        due_at = self._clock() + max(0.0, after_sec)
        period = every_sec if (every_sec is not None and every_sec > 0) else None
        with self._lock:
            self._entries[(actor_name, key, reminder_name)] = {
                "actor": actor_name,
                "key": key,
                "name": reminder_name,
                "corr_id": correlation_id,
                "sched_id": uuid.uuid4().hex[:8],
                "next_due": due_at,
                "period": period,
                "seq": 0,
            }
            listeners = list(self._listeners)
        for cb in listeners:
            try:
                cb()
            except Exception:
                pass

    def cancel(self, actor_name: str, key: str, reminder_name: str) -> None:
        with self._lock:
            self._entries.pop((actor_name, key, reminder_name), None)

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        with self._lock:
            earliest: float | None = None
            for e in self._entries.values():
                if actor_prefix is not None and not e["actor"].startswith(actor_prefix):
                    continue
                d = float(e["next_due"])
                if earliest is None or d < earliest:
                    earliest = d
            return earliest

    def claim_due(self, actor_prefix: str | None = None) -> list[DueReminderTick]:
        now = self._clock()
        due: list[DueReminderTick] = []
        with self._lock:
            to_del: list[tuple[str, str, str]] = []
            for k, e in self._entries.items():
                if actor_prefix is not None and not e["actor"].startswith(actor_prefix):
                    continue
                if e["next_due"] > now:
                    continue
                e["seq"] += 1
                due.append(DueReminderTick(
                    e["actor"], e["key"], e["name"], e["corr_id"], e["seq"], e["sched_id"],
                ))
                if e["period"]:
                    e["next_due"] = now + e["period"]
                else:
                    to_del.append(k)
            for k in to_del:
                self._entries.pop(k, None)
        return due

    def list_active(self, actor_prefix: str | None = None) -> list[ScheduledReminderInfo]:
        with self._lock:
            out = [
                ScheduledReminderInfo(e["actor"], e["key"], e["name"], e["corr_id"], e["next_due"], e["period"], e["seq"])
                for e in self._entries.values()
                if actor_prefix is None or e["actor"].startswith(actor_prefix)
            ]
        return sorted(out, key=lambda x: x.next_due_at)

    def start_wakeup_listener(self, on_earlier_due: Callable[[], None]) -> Callable[[], None]:
        with self._lock:
            self._listeners.append(on_earlier_due)

        def _unsub() -> None:
            with self._lock:
                try:
                    self._listeners.remove(on_earlier_due)
                except ValueError:
                    pass

        return _unsub


class JsonDirReminderStore(ReminderStore):
    """File-backed durable reminder store with atomic temp-file writes and zero busy-polling."""

    safety_reconcile_sec: float | None = None

    def __init__(self, root_dir: str | Path, clock: Callable[[], float] | None = None) -> None:
        self._dir = Path(root_dir).resolve()
        self._dir.mkdir(parents=True, exist_ok=True)
        self._clock = clock or time.time
        self._lock = threading.Lock()
        self._listeners: list[Callable[[], None]] = []

    @staticmethod
    def _safe(s: str) -> str:
        return "".join(c if (c.isalnum() or c in "-_") else "_" for c in s)

    def _path(self, actor_name: str, key: str, reminder_name: str) -> Path:
        h = hashlib.sha256(f"{actor_name}\x1f{key}\x1f{reminder_name}".encode("utf-8")).hexdigest()[:12]
        prefix = f"{self._safe(actor_name)}__{self._safe(key)}__{self._safe(reminder_name)}"[:80]
        return self._dir / f"{prefix}__{h}.reminder.json"

    def _atomic_write(self, target: Path, data: dict[str, Any]) -> None:
        self._dir.mkdir(parents=True, exist_ok=True)
        tmp = target.with_name(f"{target.name}.{uuid.uuid4().hex}.tmp")
        tmp.write_text(json.dumps(data), encoding="utf-8")
        os.replace(tmp, target)

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        due_at = self._clock() + max(0.0, after_sec)
        data = {
            "actor_name": actor_name,
            "key": key,
            "reminder_name": reminder_name,
            "correlation_id": correlation_id,
            "schedule_id": uuid.uuid4().hex[:8],
            "next_due_at": due_at,
            "period_sec": every_sec if (every_sec is not None and every_sec > 0) else None,
            "tick_seq": 0,
        }
        with self._lock:
            self._atomic_write(self._path(actor_name, key, reminder_name), data)
            listeners = list(self._listeners)
        for cb in listeners:
            try:
                cb()
            except Exception:
                pass

    def cancel(self, actor_name: str, key: str, reminder_name: str) -> None:
        with self._lock:
            p = self._path(actor_name, key, reminder_name)
            if p.exists():
                p.unlink()

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        with self._lock:
            earliest: float | None = None
            if not self._dir.exists():
                return None
            for p in self._dir.glob("*.reminder.json"):
                d = json.loads(p.read_text(encoding="utf-8"))
                if actor_prefix is not None and not d["actor_name"].startswith(actor_prefix):
                    continue
                due = float(d["next_due_at"])
                if earliest is None or due < earliest:
                    earliest = due
            return earliest

    def claim_due(self, actor_prefix: str | None = None) -> list[DueReminderTick]:
        now = self._clock()
        claimed: list[DueReminderTick] = []
        with self._lock:
            if not self._dir.exists():
                return claimed
            for p in list(self._dir.glob("*.reminder.json")):
                d = json.loads(p.read_text(encoding="utf-8"))
                if actor_prefix is not None and not d["actor_name"].startswith(actor_prefix):
                    continue
                if float(d["next_due_at"]) > now:
                    continue
                next_seq = int(d.get("tick_seq", 0)) + 1
                claimed.append(DueReminderTick(
                    d["actor_name"], d["key"], d["reminder_name"],
                    d["correlation_id"], next_seq, d.get("schedule_id", ""),
                ))
                period = d.get("period_sec")
                if period and float(period) > 0:
                    d["tick_seq"] = next_seq
                    d["next_due_at"] = now + float(period)
                    self._atomic_write(p, d)
                else:
                    p.unlink(missing_ok=True)
        return claimed

    def list_active(self, actor_prefix: str | None = None) -> list[ScheduledReminderInfo]:
        out: list[ScheduledReminderInfo] = []
        with self._lock:
            if self._dir.exists():
                for p in self._dir.glob("*.reminder.json"):
                    d = json.loads(p.read_text(encoding="utf-8"))
                    if actor_prefix is not None and not d["actor_name"].startswith(actor_prefix):
                        continue
                    out.append(ScheduledReminderInfo(
                        d["actor_name"], d["key"], d["reminder_name"], d["correlation_id"],
                        float(d["next_due_at"]), d.get("period_sec"), int(d.get("tick_seq", 0)),
                    ))
        return sorted(out, key=lambda x: x.next_due_at)

    def start_wakeup_listener(self, on_earlier_due: Callable[[], None]) -> Callable[[], None]:
        with self._lock:
            self._listeners.append(on_earlier_due)

        def _unsub() -> None:
            with self._lock:
                try:
                    self._listeners.remove(on_earlier_due)
                except ValueError:
                    pass

        return _unsub


def create_reminder_store(
    actors_cfg: dict[str, Any] | None,
    base_dir: Path,
    clock: Callable[[], float] | None = None,
) -> ReminderStore:
    cfg = actors_cfg or {}
    backend = str(cfg.get("backend", "in_memory")).strip().lower()
    if backend in ("in_memory", "memory", ""):
        return InMemoryReminderStore(clock=clock)
    if backend == "json_dir":
        rel = cfg.get("path", "data/actors")
        adir = Path(rel) if Path(rel).is_absolute() else (base_dir / rel).resolve()
        return JsonDirReminderStore(adir / "_reminders", clock=clock)
    from .backends import resolve_reminder_store
    resolved = resolve_reminder_store(backend, cfg, base_dir)
    return resolved if resolved is not None else InMemoryReminderStore(clock=clock)


class ReminderScheduler:
    """
    Event-driven, exact-deadline durable reminder dispatcher (ZERO fixed-interval busy polling!).
    Sleeps on a `threading.Condition` until `peek_next_due()`, waking instantly when
    `store.start_wakeup_listener()` fires (local `schedule()` or Postgres `LISTEN/NOTIFY`).
    """

    def __init__(
        self,
        store: ReminderStore,
        on_due: Callable[[DueReminderTick], None],
        clock: Callable[[], float] | None = None,
    ) -> None:
        self._store = store
        self._on_due = on_due
        self._clock = clock or time.time
        self._lock = threading.Lock()
        self._cond = threading.Condition(self._lock)
        self._woken = False
        self._closed = False
        self.cycle_count = 0
        self._unsub = self._store.start_wakeup_listener(self.signal_wakeup)
        self._thread = threading.Thread(target=self._run, name="aorg-reminder-sched", daemon=True)
        self._thread.start()

    def signal_wakeup(self) -> None:
        with self._cond:
            if self._closed:
                return
            self._woken = True
            self._cond.notify()

    def _run(self) -> None:
        while True:
            with self._cond:
                if self._closed:
                    return
                self._woken = False

            try:
                self.cycle_count += 1
                due = self._store.claim_due()
                for tick in due:
                    if self._closed:
                        return
                    try:
                        self._on_due(tick)
                    except Exception:
                        pass

                next_due = self._store.peek_next_due()
                safety = self._store.safety_reconcile_sec
                timeout: float | None = None
                if next_due is not None:
                    delta = next_due - self._clock()
                    if delta <= 0:
                        if due:
                            continue
                        # Clock-skew guard: avoid tight spin if DB clock lags pod clock
                        timeout = 0.025
                    else:
                        timeout = delta
                if safety is not None and safety > 0:
                    timeout = safety if timeout is None else min(timeout, safety)

                with self._cond:
                    if self._closed:
                        return
                    if not self._woken:
                        self._cond.wait(timeout=timeout)
            except Exception:
                with self._cond:
                    if self._closed:
                        return
                    self._cond.wait(timeout=2.0)

    def close(self) -> None:
        with self._cond:
            if self._closed:
                return
            self._closed = True
            self._cond.notify_all()
        if self._unsub is not None:
            try:
                self._unsub()
            except Exception:
                pass
            self._unsub = None
        self._thread.join(timeout=2.0)
