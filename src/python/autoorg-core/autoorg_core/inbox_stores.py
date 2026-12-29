"""Inbox stores for the durable ingress inbox: the `InboxStore` protocol (.NET `IInboxStore` in snake_case), the
single-process `in_memory`, `json_dir` and `sqlite` stores, and `create_inbox_store`, which follows `[actors]`
the way `create_reminder_store` does. The Postgres store is `backends.postgres.PostgresInboxStore`."""
from __future__ import annotations

import base64
from contextlib import contextmanager
from dataclasses import replace
import json
import os
from pathlib import Path
import secrets
import threading
import time
from typing import Any, Callable, Iterator
import logging
import uuid

from .ingress_inbox import (
    InboxAdmitDecision, InboxAdmitResult, InboxClaim, InboxEntry, InboxLimits, InboxOutcome, InboxOutput, InboxPage,
    InboxStats, InboxStatus, InboxTransition, encode_length_prefixed, now_ms, output_to_dict, parse_entry,
    parse_output, serialize_entry, sha256_hex, write_json,
)

_log = logging.getLogger(__name__)


class InboxStore:
    """Durable, receiver-centric inbox: admitted envelopes wait in FIFO lanes keyed by the receiver's serialization key
    and leased dispatchers take only a lane's head. Lease-then-complete in every backend (an entry is never deleted on
    claim); every transition after a claim is fenced on `(owner, epoch)`. Times are epoch milliseconds, durations
    seconds. Store-specific details: `docs/persistence.md`, "Inbox store"."""

    capabilities: str = ""
    safety_reconcile_sec: float = 1.0

    def try_admit(self, entry: InboxEntry, limits: InboxLimits) -> InboxAdmitResult:
        """Atomic dedup by `(scope, envelope_id)` and body hash, exact lane depth, soft scope depth, then append."""
        raise NotImplementedError

    def claim_lane_heads(self, scope: str, owner: str, max_count: int, lease_sec: float,
                         excluded_targets: list[str] | None = None) -> list[InboxClaim]:
        """Leases up to `max_count` ready lane heads, oldest-ready first, skipping heads addressed to `excluded_targets`."""
        raise NotImplementedError

    def try_claim_lane(self, scope: str, lane_key: str, owner: str, lease_sec: float) -> InboxClaim | None:
        """Leases the head of one lane if it is ready and free (inline fast path)."""
        raise NotImplementedError

    def renew(self, claim: InboxClaim, lease_sec: float) -> bool:
        raise NotImplementedError

    def transition(self, claim: InboxClaim, transition: Any) -> bool:
        """Applies an `InboxTransition` only while `claim` still holds the lane (owner and epoch)."""
        raise NotImplementedError

    def release(self, claim: InboxClaim) -> None:
        """Returns a still-held head to `queued` so another dispatcher can take it immediately."""
        raise NotImplementedError

    def complete(self, scope: str, envelope_id: str, outputs_complete: bool, retention_sec: float) -> bool:
        """Idempotent `handed_off -> completed`."""
        raise NotImplementedError

    def renew_handoff(self, scope: str, envelope_id: str, lease_sec: float) -> bool:
        """Heartbeat of the worker draining a `handed_off` entry's cascade: its `next_attempt_at` becomes the worker's lease
        deadline, and `sweep_handed_off` leaves the entry alone until that passes. False when not handed off."""
        raise NotImplementedError

    def get(self, scope: str, envelope_id: str) -> InboxEntry | None:
        raise NotImplementedError

    def find_by_receipt(self, scope: str, receipt_id_sha256: str) -> InboxEntry | None:
        raise NotImplementedError

    def lane_position(self, scope: str, envelope_id: str) -> int | None:
        """Zero-based position of an open entry in its lane (0 = head), or None when it is not open."""
        raise NotImplementedError

    def stats(self, scope: str, top_lanes: int = 10) -> InboxStats:
        raise NotImplementedError

    def list_entries(self, scope: str, status: str | None, cursor: str | None, limit: int) -> InboxPage:
        raise NotImplementedError

    def requeue(self, scope: str, envelope_id: str) -> bool:
        """Admin: `dead -> queued`. A blocking head is retried in place; any other dead entry re-joins its lane's tail."""
        raise NotImplementedError

    def cancel(self, scope: str, envelope_id: str, retention_sec: float) -> bool:
        """Admin: `queued -> cancelled`; only while queued and not leased."""
        raise NotImplementedError

    def delete(self, scope: str, envelope_id: str) -> bool:
        """Admin: purges a terminal entry (unblocking its lane when it was the blocking head)."""
        raise NotImplementedError

    def append_output(self, scope: str, output: InboxOutput) -> None:
        """Idempotent on `(scope, output.envelope_id)`."""
        raise NotImplementedError

    def list_outputs(self, scope: str, correlation_id: str, since_ms: int) -> list[InboxOutput]:
        """Outputs of one correlation emitted since `since_ms`, attributed or not; callers filter by root."""
        raise NotImplementedError

    def sweep_handed_off(self, scope: str, older_than_sec: float, retention_sec: float) -> int:
        """Completes entries stuck in `handed_off` longer than `older_than_sec`, whose cascade worker's lease
        (`renew_handoff`) expired or was never taken, with `outputs_complete = False`."""
        raise NotImplementedError

    def purge_expired(self, output_retention_sec: float, max_count: int) -> int:
        """Removes terminal entries past `expires_at` (never a lane-blocking head) and old outputs."""
        raise NotImplementedError

    def get_scope_secret(self, scope: str) -> bytes:
        """Per-scope random secret for receipt ids, created once and shared by every replica."""
        raise NotImplementedError

    def start_wakeup_listener(self, on_ready: Callable[[str], None]) -> Callable[[], None]:
        """Calls `on_ready(scope)` whenever a lane in `scope` may have become claimable; returns an unsubscribe."""
        raise NotImplementedError

    def close(self) -> None:
        pass


class _Lane:
    __slots__ = ("scope", "key", "head", "tail", "claimed_by", "claimed_until", "epoch", "blocked")

    def __init__(self, scope: str, key: str, head: int = 1, tail: int = 0, epoch: int = 0, blocked: bool = False) -> None:
        self.scope = scope
        self.key = key
        self.head = head
        self.tail = tail
        self.claimed_by: str | None = None
        self.claimed_until: int | None = None
        self.epoch = epoch
        self.blocked = blocked

    @property
    def depth(self) -> int:
        return self.tail - self.head + 1 if self.head <= self.tail else 0


def _ms(sec: float) -> int:
    return int(round(sec * 1000.0))


class LocalInboxStore(InboxStore):
    """Single-process inbox core shared by the in-memory, json_dir and sqlite stores (.NET `LocalInboxStore`). One lock
    makes every operation atomic; subclasses persist what each operation touched. A lane record exists only while it
    holds open entries or a blocking dead head; a recreated lane continues after every sequence number its retained
    entries still use."""

    safety_reconcile_sec = 0.25

    def __init__(self, clock: Callable[[], float] | None = None) -> None:
        self._clock = clock or time.time
        self._lock = threading.RLock()
        self._entries: dict[tuple[str, str], InboxEntry] = {}
        self._receipts: dict[tuple[str, str], str] = {}
        self._lanes: dict[tuple[str, str], _Lane] = {}
        self._seqs: dict[tuple[str, str], dict[int, str]] = {}
        self._outputs: dict[tuple[str, str], InboxOutput] = {}
        self._secrets: dict[str, bytes] = {}
        self._listeners: list[Callable[[str], None]] = []
        self._listeners_lock = threading.Lock()

    def _persist_entry(self, entry: InboxEntry) -> None:
        pass

    def _delete_entry(self, scope: str, envelope_id: str) -> None:
        pass

    def _persist_lane(self, lane: _Lane) -> None:
        pass

    def _delete_lane(self, scope: str, lane_key: str) -> None:
        pass

    def _persist_output(self, scope: str, output: InboxOutput) -> None:
        pass

    def _delete_output(self, scope: str, envelope_id: str) -> None:
        pass

    def _persist_secret(self, scope: str, secret: bytes) -> None:
        pass

    def _commit(self) -> None:
        pass

    @contextmanager
    def _tx(self) -> Iterator[None]:
        with self._lock:
            yield
            self._commit()

    def _now(self) -> int:
        return now_ms(self._clock)

    def _restore(self, entries: list[InboxEntry], lanes: list[tuple[str, str, int, int, int, bool]],
                 outputs: list[tuple[str, InboxOutput]], secrets_: list[tuple[str, bytes]]) -> None:
        """Rebuilds the index from persisted state on startup. Claims never survive a restart."""
        with self._lock:
            for scope, key, head, tail, epoch, blocked in lanes:
                self._lanes[(scope, key)] = _Lane(scope, key, head, tail, epoch, blocked)
            for e in entries:
                self._entries[(e.scope, e.envelope_id)] = e
                self._receipts[(e.scope, e.receipt_id_sha256)] = e.envelope_id
                self._add_seq(e)
            # A crash between an admission's entry write and its lane write leaves an open entry without a lane record.
            for e in sorted((e for e in entries if InboxStatus.is_open(e.status)), key=lambda e: e.lane_seq):
                if (e.scope, e.lane_key) not in self._lanes:
                    self._lanes[(e.scope, e.lane_key)] = _Lane(e.scope, e.lane_key, head=e.lane_seq)
            for lane in list(self._lanes.values()):
                # Only a dead head blocks a lane. A crash after the blocked lane was written but before its head was
                # dead-lettered (or after a requeue or delete wrote the head but not the lane) leaves it blocked otherwise.
                head = self._head_entry(lane)
                if lane.blocked and (head is None or head.status != InboxStatus.DEAD):
                    lane.blocked = False
                lane.tail = max(lane.tail, self._max_seq(lane.scope, lane.key))
                while not lane.blocked and lane.head <= lane.tail:
                    head = self._head_entry(lane)
                    if head is not None and InboxStatus.is_open(head.status):
                        break
                    lane.head += 1
                self._drop_if_empty(lane)
            for scope, output in outputs:
                self._outputs[(scope, output.envelope_id)] = output
            for scope, secret in secrets_:
                self._secrets[scope] = secret
            self._commit()

    def _add_seq(self, e: InboxEntry) -> None:
        self._seqs.setdefault((e.scope, e.lane_key), {})[e.lane_seq] = e.envelope_id

    def _remove_seq(self, e: InboxEntry) -> None:
        seqs = self._seqs.get((e.scope, e.lane_key))
        if seqs is None or seqs.get(e.lane_seq) != e.envelope_id:
            return
        del seqs[e.lane_seq]
        if not seqs:
            del self._seqs[(e.scope, e.lane_key)]

    def _max_seq(self, scope: str, key: str) -> int:
        seqs = self._seqs.get((scope, key))
        return max(seqs) if seqs else 0

    def _lane_for(self, scope: str, key: str) -> _Lane:
        lane = self._lanes.get((scope, key))
        if lane is None:
            tail = self._max_seq(scope, key)
            lane = self._lanes[(scope, key)] = _Lane(scope, key, tail + 1, tail)
        return lane

    def _head_entry(self, lane: _Lane) -> InboxEntry | None:
        envelope_id = (self._seqs.get((lane.scope, lane.key)) or {}).get(lane.head)
        e = self._entries.get((lane.scope, envelope_id)) if envelope_id is not None else None
        return e if e is not None and e.lane_key == lane.key else None

    def _put(self, e: InboxEntry) -> None:
        """Persists first, so a failed write never leaves the cache claiming a state the store does not hold."""
        self._persist_entry(e)
        self._entries[(e.scope, e.envelope_id)] = e

    def _drop_if_empty(self, lane: _Lane) -> bool:
        if lane.head <= lane.tail or lane.blocked or lane.claimed_by is not None:
            return False
        self._lanes.pop((lane.scope, lane.key), None)
        self._delete_lane(lane.scope, lane.key)
        return True

    def _skip_passed(self, lane: _Lane) -> None:
        while lane.head <= lane.tail:
            e = self._head_entry(lane)
            if e is not None and e.status == InboxStatus.QUEUED:
                break
            lane.head += 1

    def _advance(self, lane: _Lane) -> None:
        lane.head += 1
        self._skip_passed(lane)
        lane.claimed_by = None
        lane.claimed_until = None
        if not self._drop_if_empty(lane):
            self._persist_lane(lane)

    def _open_in_scope(self, scope: str) -> int:
        return sum(1 for e in self._entries.values() if e.scope == scope and InboxStatus.is_open(e.status))

    def try_admit(self, entry: InboxEntry, limits: InboxLimits) -> InboxAdmitResult:
        with self._tx():
            scope_depth = self._open_in_scope(entry.scope)
            existing = self._entries.get((entry.scope, entry.envelope_id))
            if existing is not None:
                decision = (InboxAdmitDecision.DUPLICATE if existing.admission.body_sha256 == entry.admission.body_sha256
                            else InboxAdmitDecision.CONFLICT)
                lane = self._lanes.get((existing.scope, existing.lane_key))
                position = existing.lane_seq - lane.head if InboxStatus.is_open(existing.status) and lane is not None else -1
                return InboxAdmitResult(decision, existing, position, lane.depth if lane is not None else 0, scope_depth)
            current = self._lanes.get((entry.scope, entry.lane_key))
            lane_depth = current.depth if current is not None else 0
            if lane_depth >= limits.max_lane_depth:
                return InboxAdmitResult(InboxAdmitDecision.LANE_FULL, None, -1, lane_depth, scope_depth)
            if scope_depth >= limits.max_depth:
                return InboxAdmitResult(InboxAdmitDecision.SCOPE_FULL, None, -1, lane_depth, scope_depth)
            lane = self._lane_for(entry.scope, entry.lane_key)
            if lane.head > lane.tail:
                lane.head = lane.tail + 1
            stored = replace(entry, lane_seq=lane.tail + 1, status=InboxStatus.QUEUED, attempts=0)
            try:
                self._put(stored)
            except BaseException:
                self._drop_if_empty(lane)
                raise
            self._receipts[(stored.scope, stored.receipt_id_sha256)] = stored.envelope_id
            lane.tail = stored.lane_seq
            self._add_seq(stored)
            self._persist_lane(lane)
            result = InboxAdmitResult(InboxAdmitDecision.ADMITTED, stored, stored.lane_seq - lane.head, lane.depth, scope_depth + 1)
        self._notify(entry.scope)
        return result

    def _claim_locked(self, lane: _Lane, owner: str, lease_sec: float, now: int) -> InboxClaim | None:
        if lane.blocked or lane.head > lane.tail:
            return None
        if lane.claimed_by is not None and lane.claimed_until is not None and lane.claimed_until > now:
            return None
        head = self._head_entry(lane)
        if head is None or not InboxStatus.is_open(head.status) or (head.next_attempt_at_ms is not None and head.next_attempt_at_ms > now):
            return None
        lane.epoch += 1
        lane.claimed_by = owner
        lane.claimed_until = now + _ms(lease_sec)
        leased = replace(head, status=InboxStatus.LEASED, attempts=head.attempts + 1, next_attempt_at_ms=None)
        self._put(leased)
        self._persist_lane(lane)
        return InboxClaim(lane.scope, lane.key, lane.head, owner, lane.epoch, leased)

    def claim_lane_heads(self, scope: str, owner: str, max_count: int, lease_sec: float,
                         excluded_targets: list[str] | None = None) -> list[InboxClaim]:
        if max_count <= 0:
            return []
        excluded = set(excluded_targets or [])
        claims: list[InboxClaim] = []
        with self._tx():
            now = self._now()
            ready: list[tuple[_Lane, InboxEntry]] = []
            for lane in self._lanes.values():
                if lane.scope != scope or lane.blocked or lane.head > lane.tail:
                    continue
                if lane.claimed_by is not None and lane.claimed_until is not None and lane.claimed_until > now:
                    continue
                head = self._head_entry(lane)
                if (head is None or not InboxStatus.is_open(head.status)
                        or (head.next_attempt_at_ms is not None and head.next_attempt_at_ms > now)
                        or head.envelope.target in excluded):
                    continue
                ready.append((lane, head))
            ready.sort(key=lambda x: (x[1].next_attempt_at_ms if x[1].next_attempt_at_ms is not None else x[1].admission.admitted_at_ms,
                                      x[1].admission.admitted_at_ms))
            for lane, _ in ready[:max_count]:
                claim = self._claim_locked(lane, owner, lease_sec, now)
                if claim is not None:
                    claims.append(claim)
        return claims

    def try_claim_lane(self, scope: str, lane_key: str, owner: str, lease_sec: float) -> InboxClaim | None:
        with self._tx():
            lane = self._lanes.get((scope, lane_key))
            return self._claim_locked(lane, owner, lease_sec, self._now()) if lane is not None else None

    def _holds(self, claim: InboxClaim) -> tuple[_Lane, InboxEntry] | None:
        lane = self._lanes.get((claim.scope, claim.lane_key))
        if lane is None or lane.claimed_by != claim.owner or lane.epoch != claim.epoch or lane.head != claim.seq:
            return None
        head = self._head_entry(lane)
        if head is None or head.envelope_id != claim.entry.envelope_id or head.status != InboxStatus.LEASED:
            return None
        return lane, head

    def renew(self, claim: InboxClaim, lease_sec: float) -> bool:
        with self._lock:
            held = self._holds(claim)
            if held is None:
                return False
            held[0].claimed_until = self._now() + _ms(lease_sec)
            return True

    def transition(self, claim: InboxClaim, transition: Any) -> bool:
        with self._tx():
            held = self._holds(claim)
            if held is None:
                return False
            lane, head = held
            now = self._now()
            t = transition
            if isinstance(t, InboxTransition.HandOff):
                self._put(replace(head, status=InboxStatus.HANDED_OFF, outcome=t.outcome, executed_pod=t.executed_pod,
                                  handed_off_at_ms=now, last_error=None))
                self._advance(lane)
            elif isinstance(t, InboxTransition.Complete):
                self._put(replace(head, status=InboxStatus.COMPLETED, outcome=t.outcome, executed_pod=t.executed_pod,
                                  handed_off_at_ms=now, completed_at_ms=now, expires_at_ms=now + _ms(t.retention_sec), last_error=None))
                self._advance(lane)
            elif isinstance(t, InboxTransition.Fail):
                self._put(replace(head, status=InboxStatus.FAILED, outcome=t.outcome, last_error=t.error, completed_at_ms=now,
                                  outputs_complete=t.outputs_complete,
                                  expires_at_ms=now + _ms(t.retention_sec)))
                self._advance(lane)
            elif isinstance(t, InboxTransition.Retry):
                self._put(replace(head, status=InboxStatus.QUEUED, next_attempt_at_ms=t.next_attempt_at_ms, last_error=t.error))
                lane.claimed_by = None
                lane.claimed_until = None
                self._persist_lane(lane)
            elif isinstance(t, InboxTransition.Dead):
                dead = replace(head, status=InboxStatus.DEAD, outcome=InboxOutcome.INTERNAL_ERROR, last_error=t.error,
                               completed_at_ms=now, expires_at_ms=now + _ms(t.retention_sec))
                if t.block_lane:
                    # The blocked lane is written before the dead entry: a crash in between leaves a blocked lane whose
                    # head is still open, which `_restore` unblocks so the head is dead-lettered again.
                    lane.blocked = True
                    try:
                        self._persist_lane(lane)
                        self._put(dead)
                    except BaseException:
                        lane.blocked = False
                        raise
                    lane.claimed_by = None
                    lane.claimed_until = None
                else:
                    self._put(dead)
                    self._advance(lane)
            else:
                raise ValueError(f"Unknown inbox transition {transition!r}")
        self._notify(claim.scope)
        return True

    def release(self, claim: InboxClaim) -> None:
        with self._tx():
            held = self._holds(claim)
            if held is None:
                return
            lane, head = held
            self._put(replace(head, status=InboxStatus.QUEUED))
            lane.claimed_by = None
            lane.claimed_until = None
            self._persist_lane(lane)
        self._notify(claim.scope)

    def complete(self, scope: str, envelope_id: str, outputs_complete: bool, retention_sec: float) -> bool:
        with self._tx():
            e = self._entries.get((scope, envelope_id))
            if e is None or e.status != InboxStatus.HANDED_OFF:
                return False
            now = self._now()
            self._put(replace(e, status=InboxStatus.COMPLETED, outputs_complete=outputs_complete, next_attempt_at_ms=None,
                              completed_at_ms=now, expires_at_ms=now + _ms(retention_sec)))
            return True

    def renew_handoff(self, scope: str, envelope_id: str, lease_sec: float) -> bool:
        with self._tx():
            e = self._entries.get((scope, envelope_id))
            if e is None or e.status != InboxStatus.HANDED_OFF:
                return False
            self._put(replace(e, next_attempt_at_ms=self._now() + _ms(lease_sec)))
            return True

    def get(self, scope: str, envelope_id: str) -> InboxEntry | None:
        with self._lock:
            return self._entries.get((scope, envelope_id))

    def find_by_receipt(self, scope: str, receipt_id_sha256: str) -> InboxEntry | None:
        with self._lock:
            envelope_id = self._receipts.get((scope, receipt_id_sha256))
            return self._entries.get((scope, envelope_id)) if envelope_id is not None else None

    def lane_position(self, scope: str, envelope_id: str) -> int | None:
        with self._lock:
            e = self._entries.get((scope, envelope_id))
            lane = self._lanes.get((scope, e.lane_key)) if e is not None else None
            if e is None or not InboxStatus.is_open(e.status) or lane is None:
                return None
            return e.lane_seq - lane.head

    def stats(self, scope: str, top_lanes: int = 10) -> InboxStats:
        with self._lock:
            now = self._now()
            in_scope = [e for e in self._entries.values() if e.scope == scope]
            open_ = [e for e in in_scope if InboxStatus.is_open(e.status)]
            oldest = max(0.0, (now - min(e.admission.admitted_at_ms for e in open_)) / 1000.0) if open_ else 0.0
            top = sorted((lane for lane in self._lanes.values() if lane.scope == scope and lane.depth > 0),
                         key=lambda lane: (-lane.depth, _ordinal(lane.key)))[:top_lanes]
            return InboxStats(
                len(open_), oldest,
                sum(1 for e in in_scope if e.status == InboxStatus.HANDED_OFF),
                sum(1 for e in in_scope if e.status == InboxStatus.DEAD),
                tuple((lane.key, lane.depth) for lane in top),
                sum(1 for (s, _) in self._lanes if s == scope))

    def list_entries(self, scope: str, status: str | None, cursor: str | None, limit: int) -> InboxPage:
        with self._lock:
            page = sorted((e for e in self._entries.values()
                           if e.scope == scope and (status is None or e.status == status)
                           and (cursor is None or _ordinal(e.envelope_id) > _ordinal(cursor))),
                          key=lambda e: _ordinal(e.envelope_id))[:limit + 1]
            return InboxPage(page[:limit], page[limit - 1].envelope_id if len(page) > limit else None)

    def requeue(self, scope: str, envelope_id: str) -> bool:
        with self._tx():
            e = self._entries.get((scope, envelope_id))
            if e is None or e.status != InboxStatus.DEAD:
                return False
            lane = self._lane_for(scope, e.lane_key)
            reset = dict(status=InboxStatus.QUEUED, attempts=0, next_attempt_at_ms=None, outcome=None, completed_at_ms=None,
                         expires_at_ms=None)
            if lane.blocked and lane.head == e.lane_seq:
                self._put(replace(e, **reset))
                lane.blocked = False
            else:
                self._remove_seq(e)
                if lane.head > lane.tail:
                    lane.head = lane.tail + 1
                lane.tail += 1
                requeued = replace(e, lane_seq=lane.tail, **reset)
                self._put(requeued)
                self._add_seq(requeued)
            self._persist_lane(lane)
        self._notify(scope)
        return True

    def cancel(self, scope: str, envelope_id: str, retention_sec: float) -> bool:
        with self._tx():
            e = self._entries.get((scope, envelope_id))
            if e is None or e.status != InboxStatus.QUEUED:
                return False
            lane = self._lane_for(scope, e.lane_key)
            now = self._now()
            if lane.head == e.lane_seq and lane.claimed_by is not None and lane.claimed_until is not None and lane.claimed_until > now:
                return False
            self._put(replace(e, status=InboxStatus.CANCELLED, completed_at_ms=now, expires_at_ms=now + _ms(retention_sec)))
            if lane.head == e.lane_seq:
                self._advance(lane)
        self._notify(scope)
        return True

    def delete(self, scope: str, envelope_id: str) -> bool:
        with self._tx():
            e = self._entries.get((scope, envelope_id))
            if e is None or not InboxStatus.is_terminal(e.status):
                return False
            self._remove_locked(e)
            lane = self._lanes.get((scope, e.lane_key))
            if lane is not None and lane.blocked and lane.head == e.lane_seq:
                lane.blocked = False
                self._advance(lane)
        self._notify(scope)
        return True

    def _remove_locked(self, e: InboxEntry) -> None:
        self._entries.pop((e.scope, e.envelope_id), None)
        self._receipts.pop((e.scope, e.receipt_id_sha256), None)
        self._remove_seq(e)
        self._delete_entry(e.scope, e.envelope_id)

    def append_output(self, scope: str, output: InboxOutput) -> None:
        with self._tx():
            if (scope, output.envelope_id) in self._outputs:
                return
            self._persist_output(scope, output)
            self._outputs[(scope, output.envelope_id)] = output

    def list_outputs(self, scope: str, correlation_id: str, since_ms: int) -> list[InboxOutput]:
        with self._lock:
            return sorted((o for (s, _), o in self._outputs.items()
                           if s == scope and o.correlation_id == correlation_id and o.emitted_at_ms >= since_ms),
                          key=lambda o: (o.emitted_at_ms, _ordinal(o.envelope_id)))

    def sweep_handed_off(self, scope: str, older_than_sec: float, retention_sec: float) -> int:
        with self._tx():
            now = self._now()
            cutoff = now - _ms(older_than_sec)
            stuck = [e for e in self._entries.values() if e.scope == scope and e.status == InboxStatus.HANDED_OFF
                     and e.handed_off_at_ms is not None and e.handed_off_at_ms <= cutoff
                     and (e.next_attempt_at_ms is None or e.next_attempt_at_ms <= now)]
            for e in stuck:
                self._put(replace(e, status=InboxStatus.COMPLETED, outputs_complete=False, next_attempt_at_ms=None,
                                  completed_at_ms=now, expires_at_ms=now + _ms(retention_sec)))
            return len(stuck)

    def purge_expired(self, output_retention_sec: float, max_count: int) -> int:
        with self._tx():
            now = self._now()

            def blocking_head(e: InboxEntry) -> bool:
                lane = self._lanes.get((e.scope, e.lane_key))
                return e.status == InboxStatus.DEAD and lane is not None and lane.blocked and lane.head == e.lane_seq

            expired = [e for e in self._entries.values() if InboxStatus.is_terminal(e.status)
                       and e.expires_at_ms is not None and e.expires_at_ms <= now and not blocking_head(e)][:max_count]
            for e in expired:
                self._remove_locked(e)
            cutoff = now - _ms(output_retention_sec)
            old = [k for k, o in self._outputs.items() if o.emitted_at_ms <= cutoff][:max(0, max_count - len(expired))]
            for scope, envelope_id in old:
                del self._outputs[(scope, envelope_id)]
                self._delete_output(scope, envelope_id)
            return len(expired) + len(old)

    def get_scope_secret(self, scope: str) -> bytes:
        with self._tx():
            secret = self._secrets.get(scope)
            if secret is None:
                secret = secrets.token_bytes(32)
                self._persist_secret(scope, secret)
                self._secrets[scope] = secret
            return secret

    def start_wakeup_listener(self, on_ready: Callable[[str], None]) -> Callable[[], None]:
        with self._listeners_lock:
            self._listeners.append(on_ready)

        def unsubscribe() -> None:
            with self._listeners_lock:
                if on_ready in self._listeners:
                    self._listeners.remove(on_ready)

        return unsubscribe

    def _notify(self, scope: str) -> None:
        with self._listeners_lock:
            listeners = list(self._listeners)
        for cb in listeners:
            try:
                cb(scope)
            except Exception:
                pass


def _ordinal(s: str) -> bytes:
    """.NET `StringComparer.Ordinal` order (UTF-16 code units)."""
    return s.encode("utf-16-be")


class InMemoryInboxStore(LocalInboxStore):
    """Process-local inbox (`[actors] backend = "in_memory"`): strict FIFO lanes, not durable across restarts."""
    capabilities = "single-process;push-wakeup;fifo:strict"


class JsonDirInboxStore(LocalInboxStore):
    """Single-writer durable inbox under `<actors path>/_inbox/` (`[actors] backend = "json_dir"`), file-compatible
    with .NET `JsonDirInboxStore`: one atomically written file per entry, lane, output, and scope secret, reconciled
    from the entries on startup."""
    capabilities = "durable;single-writer;push-wakeup;fifo:strict"

    def __init__(self, directory: str | Path, clock: Callable[[], float] | None = None) -> None:
        super().__init__(clock)
        self._root = Path(directory).resolve()
        for sub in ("entries", "lanes", "outputs", "secrets"):
            (self._root / sub).mkdir(parents=True, exist_ok=True)

        def docs(kind: str) -> list[dict[str, Any]]:
            return [json.loads(p.read_text(encoding="utf-8")) for p in sorted((self._root / kind).glob("*.json"))]

        self._restore(
            [parse_entry(d) for d in docs("entries")],
            [(d["scope"], d["laneKey"], int(d["head"]), int(d["tail"]), int(d["epoch"]), bool(d["blocked"])) for d in docs("lanes")],
            [(d["scope"], parse_output(d["output"])) for d in docs("outputs")],
            [(d["scope"], base64.b64decode(d["secret"])) for d in docs("secrets")],
        )

    def _file(self, kind: str, *identity: str) -> Path:
        return self._root / kind / (sha256_hex(encode_length_prefixed(*identity))[:40] + ".json")

    @staticmethod
    def _write(path: Path, text: str) -> None:
        tmp = path.with_name(f"{path.name}.{uuid.uuid4().hex}.tmp")
        tmp.write_text(text, encoding="utf-8")
        os.replace(tmp, path)

    @staticmethod
    def _unlink(path: Path) -> None:
        try:
            path.unlink()
        except FileNotFoundError:
            pass

    def _persist_entry(self, entry: InboxEntry) -> None:
        self._write(self._file("entries", entry.scope, entry.envelope_id), serialize_entry(entry))

    def _delete_entry(self, scope: str, envelope_id: str) -> None:
        self._unlink(self._file("entries", scope, envelope_id))

    def _persist_lane(self, lane: _Lane) -> None:
        self._write(self._file("lanes", lane.scope, lane.key), write_json(
            {"scope": lane.scope, "laneKey": lane.key, "head": lane.head, "tail": lane.tail, "epoch": lane.epoch, "blocked": lane.blocked}))

    def _delete_lane(self, scope: str, lane_key: str) -> None:
        self._unlink(self._file("lanes", scope, lane_key))

    def _persist_output(self, scope: str, output: InboxOutput) -> None:
        self._write(self._file("outputs", scope, output.envelope_id), write_json({"scope": scope, "output": output_to_dict(output)}))

    def _delete_output(self, scope: str, envelope_id: str) -> None:
        self._unlink(self._file("outputs", scope, envelope_id))

    def _persist_secret(self, scope: str, secret: bytes) -> None:
        self._write(self._file("secrets", scope), write_json({"scope": scope, "secret": base64.b64encode(secret).decode("ascii")}))


class SqliteInboxStore(LocalInboxStore):
    """Single-writer durable inbox in the `[actors] backend = "sqlite"` database: each operation's writes commit in one
    SQLite transaction, and the in-process index is rebuilt from the tables on startup."""
    capabilities = "durable;single-writer;push-wakeup;fifo:strict"

    def __init__(self, db_path: str | Path, clock: Callable[[], float] | None = None) -> None:
        import sqlite3
        super().__init__(clock)
        path = Path(db_path).resolve()
        path.parent.mkdir(parents=True, exist_ok=True)
        self._conn = sqlite3.connect(str(path), timeout=30.0, check_same_thread=False)
        # Leases live only in memory; a reload after a rollback keeps those whose head the tables still show leased.
        self._leases: dict[tuple[str, str], tuple[str, int | None, int]] = {}
        self._dropped: list[tuple[str, str]] = []
        self._conn.execute("PRAGMA journal_mode=WAL")
        self._conn.executescript(
            """
            CREATE TABLE IF NOT EXISTS autoorg_inbox_entries (
                scope TEXT NOT NULL, envelope_id TEXT NOT NULL, entry_json TEXT NOT NULL, PRIMARY KEY (scope, envelope_id));
            CREATE TABLE IF NOT EXISTS autoorg_inbox_lanes (
                scope TEXT NOT NULL, lane_key TEXT NOT NULL, head_seq INTEGER NOT NULL, tail_seq INTEGER NOT NULL,
                epoch INTEGER NOT NULL, blocked INTEGER NOT NULL, PRIMARY KEY (scope, lane_key));
            CREATE TABLE IF NOT EXISTS autoorg_inbox_outputs (
                scope TEXT NOT NULL, envelope_id TEXT NOT NULL, output_json TEXT NOT NULL, PRIMARY KEY (scope, envelope_id));
            CREATE TABLE IF NOT EXISTS autoorg_inbox_scopes (scope TEXT PRIMARY KEY, secret BLOB NOT NULL);
            """
        )
        self._load()
        self._conn.commit()

    def _load(self) -> None:
        c = self._conn
        self._restore(
            [parse_entry(j) for (j,) in c.execute("SELECT entry_json FROM autoorg_inbox_entries")],
            [(s, k, int(h), int(t), int(ep), bool(b)) for s, k, h, t, ep, b in
             c.execute("SELECT scope, lane_key, head_seq, tail_seq, epoch, blocked FROM autoorg_inbox_lanes")],
            [(s, parse_output(j)) for s, j in c.execute("SELECT scope, output_json FROM autoorg_inbox_outputs")],
            [(s, bytes(k)) for s, k in c.execute("SELECT scope, secret FROM autoorg_inbox_scopes")],
        )

    def _claim_locked(self, lane: _Lane, owner: str, lease_sec: float, now: int) -> InboxClaim | None:
        claim = super()._claim_locked(lane, owner, lease_sec, now)
        if claim is not None:
            self._leases[(lane.scope, lane.key)] = (owner, lane.claimed_until, lane.epoch)
        return claim

    def renew(self, claim: InboxClaim, lease_sec: float) -> bool:
        with self._lock:
            renewed = super().renew(claim, lease_sec)
            lane = self._lanes.get((claim.scope, claim.lane_key))
            if renewed and lane is not None:
                self._leases[(claim.scope, claim.lane_key)] = (claim.owner, lane.claimed_until, lane.epoch)
            return renewed

    def _drop_if_empty(self, lane: _Lane) -> bool:
        dropped = super()._drop_if_empty(lane)
        if dropped:
            self._dropped.append((lane.scope, lane.key))
        return dropped

    def _reload(self) -> None:
        """Rebuilds the cache from the tables after a rolled-back transaction, keeping the leases still current there."""
        for cache in (self._entries, self._receipts, self._lanes, self._seqs, self._outputs, self._secrets):
            cache.clear()
        self._load()
        for k, (owner, until, epoch) in list(self._leases.items()):
            lane = self._lanes.get(k)
            head = self._head_entry(lane) if lane is not None else None
            if lane is not None and lane.epoch == epoch and head is not None and head.status == InboxStatus.LEASED:
                lane.claimed_by, lane.claimed_until = owner, until
            else:
                del self._leases[k]

    @contextmanager
    def _tx(self) -> Iterator[None]:
        """Each operation's writes commit in one transaction. The cache changes as the operation runs, so a rollback,
        including a failed commit, reloads it from the tables."""
        with self._lock:
            try:
                yield
                self._conn.commit()
                for k in self._dropped:
                    if k not in self._lanes:
                        self._leases.pop(k, None)
                self._dropped.clear()
            except BaseException:
                self._dropped.clear()
                try:
                    self._conn.rollback()
                    self._reload()
                except Exception:
                    _log.exception("Reloading the sqlite inbox cache after a rollback failed")
                raise

    def _persist_entry(self, entry: InboxEntry) -> None:
        self._conn.execute("INSERT OR REPLACE INTO autoorg_inbox_entries (scope, envelope_id, entry_json) VALUES (?, ?, ?)",
                           (entry.scope, entry.envelope_id, serialize_entry(entry)))

    def _delete_entry(self, scope: str, envelope_id: str) -> None:
        self._conn.execute("DELETE FROM autoorg_inbox_entries WHERE scope = ? AND envelope_id = ?", (scope, envelope_id))

    def _persist_lane(self, lane: _Lane) -> None:
        self._conn.execute(
            "INSERT OR REPLACE INTO autoorg_inbox_lanes (scope, lane_key, head_seq, tail_seq, epoch, blocked) VALUES (?, ?, ?, ?, ?, ?)",
            (lane.scope, lane.key, lane.head, lane.tail, lane.epoch, int(lane.blocked)))

    def _delete_lane(self, scope: str, lane_key: str) -> None:
        self._conn.execute("DELETE FROM autoorg_inbox_lanes WHERE scope = ? AND lane_key = ?", (scope, lane_key))

    def _persist_output(self, scope: str, output: InboxOutput) -> None:
        self._conn.execute("INSERT OR IGNORE INTO autoorg_inbox_outputs (scope, envelope_id, output_json) VALUES (?, ?, ?)",
                           (scope, output.envelope_id, write_json(output_to_dict(output))))

    def _delete_output(self, scope: str, envelope_id: str) -> None:
        self._conn.execute("DELETE FROM autoorg_inbox_outputs WHERE scope = ? AND envelope_id = ?", (scope, envelope_id))

    def _persist_secret(self, scope: str, secret: bytes) -> None:
        self._conn.execute("INSERT OR IGNORE INTO autoorg_inbox_scopes (scope, secret) VALUES (?, ?)", (scope, secret))

    def _commit(self) -> None:
        """`_restore` runs inside `_tx` or `__init__`, which commit (or roll back) its lane cleanup."""

    def close(self) -> None:
        with self._lock:
            self._conn.close()


_LOCAL_BACKENDS = ("in_memory", "memory", "", "json_dir", "sqlite")
_DOCUMENT_BACKENDS = ("postgres", "azure_table", "cosmos")


def inbox_supported(actors_cfg: dict[str, Any] | None) -> bool:
    """True when `[actors]` names a backend with an inbox store (built in or registered by a plugin)."""
    backend = str((actors_cfg or {}).get("backend", "in_memory")).strip().lower()
    if backend in _LOCAL_BACKENDS or backend in _DOCUMENT_BACKENDS:
        return True
    from .backends import has_inbox_store
    return has_inbox_store(backend)


def ensure_inbox_supported(actors_cfg: dict[str, Any] | None) -> None:
    """Fails fast, before any store is opened, when `[actors]` names a backend without an inbox store."""
    if inbox_supported(actors_cfg):
        return
    backend = str((actors_cfg or {}).get("backend", "in_memory")).strip().lower()
    raise NotImplementedError(
        f"[ingress] inbox = \"on\" needs an inbox store for [actors] backend '{backend}', and none is registered. Built-in "
        "backends: in_memory, json_dir, sqlite, postgres, azure_table, cosmos. Set [ingress] inbox = \"off\" to use the "
        "synchronous path.")


def inbox_enabled_for(mode: str, actors_cfg: dict[str, Any] | None) -> bool:
    """Whether the inbox runs for `[ingress] inbox = mode` (default `"auto"`). `"auto"` falls back to the synchronous path,
    with a warning, only for a plugin actor store without an inbox store; `"on"` fails fast instead."""
    if mode not in ("on", "auto"):
        return False
    if mode == "on":
        ensure_inbox_supported(actors_cfg)
        return True
    if inbox_supported(actors_cfg):
        return True
    import logging
    logging.getLogger(__name__).warning(
        "[ingress] inbox = \"auto\": [actors] backend '%s' has no inbox store; using the synchronous ingress path.",
        (actors_cfg or {}).get("backend"))
    return False


def create_inbox_store(actors_cfg: dict[str, Any] | None, base_dir: Path, clock: Callable[[], float] | None = None) -> InboxStore:
    """The inbox store that follows `[actors]`, like `create_reminder_store`."""
    ensure_inbox_supported(actors_cfg)
    cfg = actors_cfg or {}
    backend = str(cfg.get("backend", "in_memory")).strip().lower()
    if backend in ("in_memory", "memory", ""):
        return InMemoryInboxStore(clock=clock)
    if backend == "json_dir":
        rel = Path(cfg.get("path", "data/actors"))
        return JsonDirInboxStore((rel if rel.is_absolute() else (base_dir / rel)).resolve() / "_inbox", clock=clock)
    if backend == "sqlite":
        rel = Path(cfg.get("path", "data/actors.db"))
        return SqliteInboxStore(rel if rel.is_absolute() else (base_dir / rel).resolve(), clock=clock)
    from .backends import resolve_inbox_store
    resolved = resolve_inbox_store(backend, cfg, base_dir)
    if resolved is None:
        raise NotImplementedError(f"[actors] backend '{backend}' has no inbox store.")
    return resolved
