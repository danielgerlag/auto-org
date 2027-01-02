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
import logging
from pathlib import Path
import threading
import time
from typing import Any, Callable
import uuid

from . import atomic_files
from .bindings import ActorStoreBindingEntry, resolve_path

_log = logging.getLogger(__name__)

# How long a claimed reminder stays invisible to other claimers before it is redelivered.
DEFAULT_REMINDER_LEASE_SEC = 60.0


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
            _log.exception(
                "Actor timer %s[%s].%s tick %d dispatch failed",
                fire.actor_name, fire.key, fire.timer_name, fire.tick_seq,
            )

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
    """A leased reminder tick. It is redelivered with the same `tick_seq` (and so the same envelope
    id) until `ReminderStore.complete(tick)` records the dispatch."""
    actor_name: str
    key: str
    reminder_name: str
    correlation_id: str
    tick_seq: int
    schedule_id: str = ""
    claimed_at: float = 0.0
    period_sec: float | None = None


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
    """Backend-agnostic durable reminder store contract (mirrors `.NET` `IReminderStore`).

    `claim_due()` leases due reminders for `lease_sec` without consuming them; `complete(tick)`
    deletes a one-shot reminder or advances a periodic one only after its dispatch succeeded."""

    safety_reconcile_sec: float | None = 60.0
    lease_sec: float = DEFAULT_REMINDER_LEASE_SEC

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

    def complete(self, tick: DueReminderTick) -> None:
        return

    def start_wakeup_listener(self, on_earlier_due: Callable[[], None]) -> Callable[[], None] | None:
        return None

    def close(self) -> None:
        return


class InMemoryReminderStore(ReminderStore):
    safety_reconcile_sec: float | None = None  # local instant push; zero background polling!

    def __init__(self, clock: Callable[[], float] | None = None, *,
                 schedule_id: Callable[[], str] | None = None) -> None:
        self._schedule_id = schedule_id or (lambda: uuid.uuid4().hex[:8])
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
                "sched_id": self._schedule_id(),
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
            for e in self._entries.values():
                if actor_prefix is not None and not e["actor"].startswith(actor_prefix):
                    continue
                if e["next_due"] > now:
                    continue
                due.append(DueReminderTick(
                    e["actor"], e["key"], e["name"], e["corr_id"], e["seq"] + 1, e["sched_id"], now, e["period"],
                ))
                e["next_due"] = now + self.lease_sec
        return due

    def complete(self, tick: DueReminderTick) -> None:
        k = (tick.actor_name, tick.key, tick.reminder_name)
        with self._lock:
            e = self._entries.get(k)
            if e is None or e["sched_id"] != tick.schedule_id or e["seq"] != tick.tick_seq - 1:
                return
            if e["period"]:
                e["seq"] = tick.tick_seq
                e["next_due"] = tick.claimed_at + e["period"]
            else:
                self._entries.pop(k, None)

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
        atomic_files.write_text(target, json.dumps(data))

    @staticmethod
    def _parse_doc(d: dict[str, Any]) -> dict[str, Any]:
        from datetime import datetime, timezone
        actor = d.get("ActorName") if "ActorName" in d else d["actor_name"]
        key = d.get("Key") if "Key" in d else d["key"]
        name = d.get("ReminderName") if "ReminderName" in d else d["reminder_name"]
        corr = d.get("CorrelationId") if "CorrelationId" in d else d["correlation_id"]
        sched_id = d.get("ScheduleId") if "ScheduleId" in d else d.get("schedule_id", "")
        raw_due = d.get("NextDueAt") if "NextDueAt" in d else d.get("next_due_at")
        if isinstance(raw_due, str):
            dt = datetime.fromisoformat(raw_due.replace("Z", "+00:00"))
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
            due_sec = dt.timestamp()
        else:
            due_sec = float(raw_due)
        period_ms = d.get("PeriodMs") if "PeriodMs" in d else d.get("period_ms")
        if period_ms is not None:
            period_sec: float | None = float(period_ms) / 1000.0 if float(period_ms) > 0 else None
        else:
            raw_psec = d.get("period_sec")
            period_sec = float(raw_psec) if (raw_psec is not None and float(raw_psec) > 0) else None
        tick_seq = int(d.get("TickSeq") if "TickSeq" in d else d.get("tick_seq", 0))
        return {
            "actor_name": str(actor),
            "key": str(key),
            "reminder_name": str(name),
            "correlation_id": str(corr),
            "schedule_id": str(sched_id or ""),
            "next_due_sec": due_sec,
            "period_sec": period_sec,
            "tick_seq": tick_seq,
        }

    @staticmethod
    def _format_doc(actor: str, key: str, name: str, corr: str, sched_id: str, due_sec: float, period_sec: float | None, tick_seq: int) -> dict[str, Any]:
        from datetime import datetime, timezone
        due_iso = datetime.fromtimestamp(due_sec, tz=timezone.utc).isoformat()
        period_ms = int(round(period_sec * 1000.0)) if (period_sec is not None and period_sec > 0) else None
        return {
            "ActorName": actor,
            "Key": key,
            "ReminderName": name,
            "CorrelationId": corr,
            "ScheduleId": sched_id,
            "NextDueAt": due_iso,
            "PeriodMs": period_ms,
            "TickSeq": tick_seq,
        }

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        due_at = self._clock() + max(0.0, after_sec)
        period = every_sec if (every_sec is not None and every_sec > 0) else None
        data = self._format_doc(actor_name, key, reminder_name, correlation_id, uuid.uuid4().hex[:8], due_at, period, 0)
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
                atomic_files.unlink(p)

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        with self._lock:
            earliest: float | None = None
            if not self._dir.exists():
                return None
            for p in self._dir.glob("*.reminder.json"):
                rec = self._parse_doc(json.loads(atomic_files.read_text(p)))
                if actor_prefix is not None and not rec["actor_name"].startswith(actor_prefix):
                    continue
                due = rec["next_due_sec"]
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
                rec = self._parse_doc(json.loads(atomic_files.read_text(p)))
                if actor_prefix is not None and not rec["actor_name"].startswith(actor_prefix):
                    continue
                if rec["next_due_sec"] > now:
                    continue
                claimed.append(DueReminderTick(
                    rec["actor_name"], rec["key"], rec["reminder_name"],
                    rec["correlation_id"], rec["tick_seq"] + 1, rec["schedule_id"], now, rec["period_sec"],
                ))
                leased = self._format_doc(
                    rec["actor_name"], rec["key"], rec["reminder_name"], rec["correlation_id"],
                    rec["schedule_id"], now + self.lease_sec, rec["period_sec"], rec["tick_seq"],
                )
                self._atomic_write(p, leased)
        return claimed

    def complete(self, tick: DueReminderTick) -> None:
        with self._lock:
            p = self._path(tick.actor_name, tick.key, tick.reminder_name)
            if not p.exists():
                return
            rec = self._parse_doc(json.loads(atomic_files.read_text(p)))
            if rec["schedule_id"] != tick.schedule_id or rec["tick_seq"] != tick.tick_seq - 1:
                return
            period = rec["period_sec"]
            if period and period > 0:
                self._atomic_write(p, self._format_doc(
                    rec["actor_name"], rec["key"], rec["reminder_name"], rec["correlation_id"],
                    rec["schedule_id"], tick.claimed_at + period, period, tick.tick_seq,
                ))
            else:
                atomic_files.unlink(p)

    def list_active(self, actor_prefix: str | None = None) -> list[ScheduledReminderInfo]:
        out: list[ScheduledReminderInfo] = []
        with self._lock:
            if self._dir.exists():
                for p in self._dir.glob("*.reminder.json"):
                    rec = self._parse_doc(json.loads(atomic_files.read_text(p)))
                    if actor_prefix is not None and not rec["actor_name"].startswith(actor_prefix):
                        continue
                    out.append(ScheduledReminderInfo(
                        rec["actor_name"], rec["key"], rec["reminder_name"], rec["correlation_id"],
                        rec["next_due_sec"], rec["period_sec"], rec["tick_seq"],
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


class SqliteReminderStore(ReminderStore):
    """Durable SQLite reminder store (`[actors] backend = "sqlite"`) with WAL mode and zero busy-polling."""

    safety_reconcile_sec: float | None = None

    def __init__(self, db_path: str | Path, clock: Callable[[], float] | None = None) -> None:
        import sqlite3
        self._sqlite3 = sqlite3
        self._path = Path(db_path).resolve()
        self._path.parent.mkdir(parents=True, exist_ok=True)
        self._clock = clock or time.time
        self._lock = threading.Lock()
        self._listeners: list[Callable[[], None]] = []
        with self._connect() as conn:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_reminders (
                    actor_name TEXT NOT NULL,
                    actor_key TEXT NOT NULL,
                    reminder_name TEXT NOT NULL,
                    correlation_id TEXT NOT NULL,
                    schedule_id TEXT NOT NULL DEFAULT '',
                    next_due_epoch_ms INTEGER NOT NULL,
                    period_ms INTEGER NULL,
                    tick_seq INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (actor_name, actor_key, reminder_name)
                )
                """
            )
            conn.execute("CREATE INDEX IF NOT EXISTS idx_autoorg_reminders_due ON autoorg_reminders (next_due_epoch_ms)")
            conn.commit()

    def _connect(self):
        conn = self._sqlite3.connect(str(self._path), timeout=30.0)
        conn.execute("PRAGMA journal_mode=WAL")
        conn.execute("PRAGMA busy_timeout=30000")
        return conn

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        due_ms = int(round((self._clock() + max(0.0, after_sec)) * 1000.0))
        period_ms = int(round(every_sec * 1000.0)) if (every_sec is not None and every_sec > 0) else None
        sched_id = uuid.uuid4().hex[:8]
        with self._lock:
            with self._connect() as conn:
                conn.execute(
                    """
                    INSERT INTO autoorg_reminders
                        (actor_name, actor_key, reminder_name, correlation_id, schedule_id, next_due_epoch_ms, period_ms, tick_seq)
                    VALUES (?, ?, ?, ?, ?, ?, ?, 0)
                    ON CONFLICT (actor_name, actor_key, reminder_name) DO UPDATE SET
                        correlation_id = excluded.correlation_id,
                        schedule_id = excluded.schedule_id,
                        next_due_epoch_ms = excluded.next_due_epoch_ms,
                        period_ms = excluded.period_ms,
                        tick_seq = 0
                    """,
                    (actor_name, key, reminder_name, correlation_id, sched_id, due_ms, period_ms),
                )
                conn.commit()
            listeners = list(self._listeners)
        for cb in listeners:
            try:
                cb()
            except Exception:
                pass

    def cancel(self, actor_name: str, key: str, reminder_name: str) -> None:
        with self._lock:
            with self._connect() as conn:
                conn.execute(
                    "DELETE FROM autoorg_reminders WHERE actor_name = ? AND actor_key = ? AND reminder_name = ?",
                    (actor_name, key, reminder_name),
                )
                conn.commit()

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        with self._lock:
            with self._connect() as conn:
                if actor_prefix is None:
                    row = conn.execute("SELECT MIN(next_due_epoch_ms) FROM autoorg_reminders").fetchone()
                else:
                    row = conn.execute(
                        "SELECT MIN(next_due_epoch_ms) FROM autoorg_reminders WHERE substr(actor_name, 1, ?) = ?",
                        (len(actor_prefix), actor_prefix),
                    ).fetchone()
        if row and row[0] is not None:
            return float(row[0]) / 1000.0
        return None

    def claim_due(self, actor_prefix: str | None = None) -> list[DueReminderTick]:
        now_ms = int(round(self._clock() * 1000.0))
        claimed: list[DueReminderTick] = []
        with self._lock:
            with self._connect() as conn:
                conn.execute("BEGIN IMMEDIATE")
                if actor_prefix is None:
                    rows = conn.execute(
                        """
                        SELECT actor_name, actor_key, reminder_name, correlation_id, schedule_id, period_ms, tick_seq
                        FROM autoorg_reminders
                        WHERE next_due_epoch_ms <= ?
                        ORDER BY next_due_epoch_ms
                        LIMIT 64
                        """,
                        (now_ms,),
                    ).fetchall()
                else:
                    rows = conn.execute(
                        """
                        SELECT actor_name, actor_key, reminder_name, correlation_id, schedule_id, period_ms, tick_seq
                        FROM autoorg_reminders
                        WHERE next_due_epoch_ms <= ? AND substr(actor_name, 1, ?) = ?
                        ORDER BY next_due_epoch_ms
                        LIMIT 64
                        """,
                        (now_ms, len(actor_prefix), actor_prefix),
                    ).fetchall()
                lease_ms = int(round(self.lease_sec * 1000.0))
                for an, ak, rn, corr, sid, pms, seq in rows:
                    conn.execute(
                        "UPDATE autoorg_reminders SET next_due_epoch_ms = ? WHERE actor_name = ? AND actor_key = ? AND reminder_name = ?",
                        (now_ms + lease_ms, an, ak, rn),
                    )
                    period = float(pms) / 1000.0 if (pms is not None and int(pms) > 0) else None
                    claimed.append(DueReminderTick(an, ak, rn, corr, int(seq) + 1, sid or "", now_ms / 1000.0, period))
                conn.commit()
        return claimed

    def release_undispatched(self, tick: DueReminderTick) -> None:
        """Return only this lease. A replacement or a later claimant owns its own deadline."""
        claimed_ms = round(tick.claimed_at * 1000)
        with self._lock, self._connect() as conn:
            conn.execute(
                """UPDATE autoorg_reminders SET next_due_epoch_ms = ?
                   WHERE actor_name = ? AND actor_key = ? AND reminder_name = ?
                     AND schedule_id = ? AND tick_seq = ? AND next_due_epoch_ms = ?""",
                (claimed_ms, tick.actor_name, tick.key, tick.reminder_name,
                 tick.schedule_id, tick.tick_seq - 1, claimed_ms + round(self.lease_sec * 1000)),
            )

    def complete(self, tick: DueReminderTick) -> None:
        match = (tick.actor_name, tick.key, tick.reminder_name, tick.schedule_id, tick.tick_seq - 1)
        where = "WHERE actor_name = ? AND actor_key = ? AND reminder_name = ? AND schedule_id = ? AND tick_seq = ?"
        with self._lock:
            with self._connect() as conn:
                if tick.period_sec:
                    next_ms = int(round((tick.claimed_at + tick.period_sec) * 1000.0))
                    conn.execute(f"UPDATE autoorg_reminders SET tick_seq = ?, next_due_epoch_ms = ? {where}",
                                 (tick.tick_seq, next_ms, *match))
                else:
                    conn.execute(f"DELETE FROM autoorg_reminders {where}", match)
                conn.commit()

    def list_active(self, actor_prefix: str | None = None) -> list[ScheduledReminderInfo]:
        with self._lock:
            with self._connect() as conn:
                if actor_prefix is None:
                    rows = conn.execute(
                        "SELECT actor_name, actor_key, reminder_name, correlation_id, next_due_epoch_ms, period_ms, tick_seq FROM autoorg_reminders ORDER BY next_due_epoch_ms"
                    ).fetchall()
                else:
                    rows = conn.execute(
                        "SELECT actor_name, actor_key, reminder_name, correlation_id, next_due_epoch_ms, period_ms, tick_seq FROM autoorg_reminders WHERE substr(actor_name, 1, ?) = ? ORDER BY next_due_epoch_ms",
                        (len(actor_prefix), actor_prefix),
                    ).fetchall()
        return [
            ScheduledReminderInfo(an, ak, rn, corr, float(due_ms) / 1000.0, float(pms) / 1000.0 if (pms and pms > 0) else None, int(seq))
            for an, ak, rn, corr, due_ms, pms, seq in rows
        ]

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
    actors: ActorStoreBindingEntry,
    base_dir: Path,
    clock: Callable[[], float] | None = None,
) -> ReminderStore:
    if actors.backend == "in_memory":
        return InMemoryReminderStore(clock=clock)
    if actors.backend == "json_dir":
        return JsonDirReminderStore(resolve_path(actors.path or "data/actors", base_dir) / "_reminders", clock=clock)
    if actors.backend == "sqlite":
        return SqliteReminderStore(resolve_path(actors.path or "data/actors.db", base_dir), clock=clock)
    from .backends import resolve_reminder_store
    resolved = resolve_reminder_store(actors.backend, actors, base_dir)
    return resolved if resolved is not None else InMemoryReminderStore(clock=clock)


def dispatch_reminder_tick(
    store: ReminderStore,
    on_due: Callable[[DueReminderTick], None],
    tick: DueReminderTick,
) -> bool:
    """Dispatches a leased tick and completes it only on success; a failed tick is logged and
    redelivered (with the same `tick_seq`) once its lease expires."""
    try:
        on_due(tick)
    except Exception:
        _log.exception(
            "Reminder %s[%s].%s tick %d dispatch failed; it will be redelivered after its lease expires",
            tick.actor_name, tick.key, tick.reminder_name, tick.tick_seq,
        )
        return False
    try:
        store.complete(tick)
    except Exception:
        _log.exception(
            "Reminder %s[%s].%s tick %d dispatched but could not be completed; it may be redelivered",
            tick.actor_name, tick.key, tick.reminder_name, tick.tick_seq,
        )
    return True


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
                    if self._closed and isinstance(self._store, SqliteReminderStore):
                        self._store.release_undispatched(tick)
                        continue
                    dispatch_reminder_tick(self._store, self._on_due, tick)
                with self._cond:
                    if self._closed:
                        return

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
