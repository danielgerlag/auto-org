"""Exclusive delivery of persisted batches for all LangGraph dispatch paths."""
from __future__ import annotations

from dataclasses import dataclass, field
from datetime import datetime, timezone
import logging
import os
import socket
import threading
import time
from typing import Any, Callable, Literal
import uuid

from autoorg_core.actor_store import ActorStateStore
from autoorg_core.internal_delivery import InternalDeliveryController
from autoorg_core.outbox_retry import FAILURE_FIELDS, BatchChange, BatchFailure, is_due
from autoorg_core.telemetry import delivery_metrics

_log = logging.getLogger(__name__)


@dataclass(eq=False)
class _Lease:
    """A single acquisition. Even a retry by the same engine gets a new object."""

    actor: str
    key: str
    batch_id: str
    correlation_id: str
    thread_id: str
    owner: str
    phase: Literal["acquiring", "active", "closing"] = "acquiring"
    operation: threading.Lock = field(default_factory=threading.Lock)
    closed: threading.Event = field(default_factory=threading.Event)
    acquired_at: float | None = None
    expires_at: float = 0.0
    stored: dict[str, Any] = field(default_factory=dict)
    """The batch's cursor and `FAILURE_FIELDS` as they were in the store when the lease was taken. A parked delivery that takes
    its batch back still has the ones from before it was parked."""


class OutboxDeliveryLeases:
    """Keep lease ownership independent of graph construction, approvals and adapter I/O.

    The engine supplies the current actor lookup (bundles may change), flight recorder and
    retry entry point. Parked threads retain their leases until resume, takeover or shutdown.
    """

    def __init__(
        self, store: ActorStateStore, delivery: InternalDeliveryController, org_name: str,
        *, is_stateless: Callable[[str], bool], record_flight: Callable[[str, str, str, str], None],
        retry: Callable[[str, str, str, str, str | None], None],
        now: Callable[[], datetime] = lambda: datetime.now(timezone.utc),
    ) -> None:
        self.actor_store = store
        self.internal_delivery = delivery
        self.org_name = org_name
        self._is_stateless = is_stateless
        self._record_flight = record_flight
        self._retry = retry
        self._now = now
        self.duration = 30.0
        self.owner = f"{socket.gethostname()}:{os.getpid()}:{uuid.uuid4().hex}"
        # The guard protects membership and phase. Never wait for a lease's operation
        # lock or call the store under it. An operation may briefly take the guard.
        self._held_batch_leases: dict[str, _Lease] = {}
        self._held_leases_guard = threading.Lock()
        self._lease_stop = threading.Event()
        self._lease_renewer: threading.Thread | None = None

    def close(self) -> None:
        with self._held_leases_guard:
            self._lease_stop.set()
            held = list(self._held_batch_leases.values())
            renewer = self._lease_renewer
        for lease in held:
            self._finish(lease)
        if renewer is not None and renewer is not threading.current_thread():
            renewer.join()

    def _lookup(
        self, actor: str, key: str, batch_id: str, expected: _Lease | None = None,
    ) -> _Lease | None:
        with self._held_leases_guard:
            lease = self._held_batch_leases.get(self.local_id(actor, key, batch_id))
            # The store owner is shared across this engine's acquisitions. A late
            # callback must never pick up a new lease for the same batch.
            return lease if expected is None or lease is expected else None

    def _active(self, lease: _Lease) -> bool:
        with self._held_leases_guard:
            return lease.phase == "active" and not self._lease_stop.is_set()

    def checkpoint(self, actor: str, key: str, batch_id: str, cursor: int, *, expected: _Lease | None = None) -> bool:
        lease = self._lookup(actor, key, batch_id, expected)
        if lease is None:
            return False
        with lease.operation:
            return self._active(lease) and self.actor_store.try_checkpoint_batch(
                actor, key, batch_id, lease.owner, cursor,
            )

    def record_failure(
        self, actor: str, key: str, batch_id: str, failure: BatchFailure, *, expected: _Lease | None = None,
    ) -> dict[str, Any] | None:
        lease = self._lookup(actor, key, batch_id, expected)
        if lease is None:
            return None
        with lease.operation:
            if not self._active(lease):
                return None
            updated = self.actor_store.record_batch_failure(
                actor, key, batch_id, failure, owner=lease.owner,
            )
            if updated is not None and updated.get("dead"):
                # Parking a dead batch drops the store claim, just like acknowledgement.
                self._retire(lease, release=False)
            return updated

    def change_for_operator(
        self, actor: str, key: str, batch_id: str, change: Callable[[dict[str, Any] | None, str], BatchChange],
    ) -> BatchChange:
        """Changes a batch while nobody delivers it. `change` gets the stored batch, or None when it is gone, and the owner to
        write as. A running attempt would record its result over the change, and may still succeed."""
        # Not the engine's own identity: that would take over the lease of a delivery in this process.
        owner = f"operator:{uuid.uuid4().hex}"
        if not self.actor_store.try_claim_batch(actor, key, batch_id, owner, self.duration):
            return BatchChange.DELIVERING
        try:
            entry = self.actor_store.load_one(actor, key)
            pending = entry.pending_batches if entry is not None else []
            return change(next((b for b in pending if b["batch_id"] == batch_id), None), owner)
        finally:
            self.actor_store.release_batch_claim(actor, key, batch_id, owner)

    @staticmethod
    def local_id(actor_name: str, key: str, batch_id: str) -> str:
        return f"{actor_name}\n{key}\n{batch_id}"

    @staticmethod
    def _earlier_tool_batch(pending: list[dict[str, Any]], candidate: dict[str, Any]) -> dict[str, Any] | None:
        """The persisted list is append-only at commit. A filtered reaper snapshot can omit the real head."""
        def has_tool(batch: dict[str, Any]) -> bool:
            return any(effect["kind"] == "invoke_tool" for effect in batch["effects"])

        if has_tool(candidate):
            for earlier in pending:
                if earlier["batch_id"] == candidate["batch_id"]:
                    break
                # A dead batch retains its position until an operator discards it or requeues it.
                if has_tool(earlier):
                    return earlier
        return None

    def try_acquire(
        self, actor_name: str, key: str, batch: dict[str, Any], thread_id: str,
        *, defer_if_blocked: bool = False, inbox_root_id: str | None = None,
    ) -> bool:
        return self._is_stateless(actor_name) or self.acquire_durable(
            actor_name, key, batch, thread_id, defer_if_blocked=defer_if_blocked, inbox_root_id=inbox_root_id,
        ) is not None

    def acquire_durable(
        self, actor_name: str, key: str, batch: dict[str, Any], thread_id: str,
        *, defer_if_blocked: bool = False, inbox_root_id: str | None = None, resumes: bool = False,
    ) -> _Lease | None:
        """Takes exclusive delivery of a persisted batch: skips it when this engine is already flushing it
        or another deliverer holds a live lease, and re-reads the store after claiming so a batch
        acknowledged since it was loaded is never flushed again. A thread that `resumes` with a role's answer doesn't wait
        for the batch's next attempt."""
        batch_id = batch["batch_id"]
        local_id = self.local_id(actor_name, key, batch_id)
        lease = _Lease(actor_name, key, batch_id, batch["correlation_id"], thread_id, self.owner)
        with lease.operation:
            with self._held_leases_guard:
                if self._lease_stop.is_set() or local_id in self._held_batch_leases:
                    return None
                self._held_batch_leases[local_id] = lease
            claimed = None
            activated = False
            try:
                claimed = self._claim(lease)
                if not claimed:
                    return None
                lease.acquired_at = time.monotonic()
                pending, fresh = self._pending(lease)
                if fresh is None or fresh.get("dead") or not (resumes or is_due(fresh, self._now())):
                    return None
                earlier = self._earlier_tool_batch(pending, fresh)
                if earlier is None:
                    for name in ("delivered_through", "hop_count", *FAILURE_FIELDS):
                        if name in fresh:
                            batch[name] = fresh[name]
                        elif name in FAILURE_FIELDS:
                            batch.pop(name, None)
                    with self._held_leases_guard:
                        if lease.phase != "acquiring" or self._lease_stop.is_set():
                            return None
                        lease.stored = {name: fresh[name] for name in ("delivered_through", *FAILURE_FIELDS) if name in fresh}
                        self._ensure_lease_renewer()
                        lease.phase = "active"
                        activated = True
                        return lease
            finally:
                if not activated:
                    # A cancelled claim may have reached the store before it raised.
                    self._retire(lease, release=claimed is not False)
        # Behind a batch that is dead or waits for its next attempt, a retry could only be refused again. Recovery finds it.
        if defer_if_blocked and is_due(earlier, self._now()):
            # Release both claims before scheduling. Never wait under the turn lock or hold up callbacks.
            corr = batch["correlation_id"]
            self.internal_delivery.record_deferred()
            self.internal_delivery.schedule_deferred_retry(
                local_id, lambda: self._retry(actor_name, key, batch_id, corr, inbox_root_id)
            )
        return None

    def pending_batch(self, lease: _Lease) -> dict[str, Any] | None:
        """The leased batch as it is stored now."""
        return self._pending(lease)[1]

    def _pending(self, lease: _Lease) -> tuple[list[dict[str, Any]], dict[str, Any] | None]:
        current = self.actor_store.load_one(lease.actor, lease.key)
        pending = current.pending_batches if current is not None else []
        return pending, next((b for b in pending if b["batch_id"] == lease.batch_id and not b.get("dead")), None)

    def _claim(self, lease: _Lease) -> bool:
        duration = self.duration
        expires_at = time.time() + duration
        if not self.actor_store.try_claim_batch(lease.actor, lease.key, lease.batch_id, lease.owner, duration):
            return False
        lease.expires_at = expires_at
        return True

    def _retire(self, lease: _Lease, *, release: bool) -> None:
        """Called under lease.operation. Reserve the slot through the final store call."""
        local_id = self.local_id(lease.actor, lease.key, lease.batch_id)
        with self._held_leases_guard:
            if self._held_batch_leases.get(local_id) is not lease:
                return
            lease.phase = "closing"
        try:
            if release:
                self.actor_store.release_batch_claim(lease.actor, lease.key, lease.batch_id, lease.owner)
        except Exception:
            _log.exception("Releasing outbox lease on %s[%s] batch %s failed; it expires on its own",
                           lease.actor, lease.key, lease.batch_id)
        finally:
            with self._held_leases_guard:
                del self._held_batch_leases[local_id]
                lease.closed.set()
        if lease.acquired_at is not None:
            delivery_metrics().record_lease_hold(time.monotonic() - lease.acquired_at, self.org_name)

    def _finish(self, lease: _Lease, *, acknowledge: bool = False) -> bool:
        # Publish closing before waiting for a pending claim or verification. A second
        # terminal caller waits for this acquisition, never a successor in the same slot.
        with self._held_leases_guard:
            if acknowledge and (lease.phase != "active" or self._lease_stop.is_set()):
                return False
            closing = lease.phase == "closing"
            lease.phase = "closing"
        if closing:
            lease.closed.wait()
            return False
        return self._drain(lease, acknowledge)

    def _drain(self, lease: _Lease, acknowledge: bool) -> bool:
        with lease.operation:
            if lease.closed.is_set():  # The in-flight operation already retired it.
                return False
            removed = False
            try:
                if acknowledge:
                    removed = self.actor_store.acknowledge(lease.actor, lease.key, lease.batch_id, owner=lease.owner)
                    if removed:
                        self.internal_delivery.mark_acknowledged(self.local_id(lease.actor, lease.key, lease.batch_id))
                return removed
            finally:
                self._retire(lease, release=not removed)

    def thread_leases(self, thread_id: str) -> tuple[_Lease, ...]:
        """Capture acquisitions before handing control to an approval handler."""
        with self._held_leases_guard:
            return tuple(lease for lease in self._held_batch_leases.values() if lease.thread_id == thread_id)

    def release_acquisitions(self, leases: tuple[_Lease, ...]) -> None:
        # _finish only drains the captured object, even after a same-thread takeover.
        for lease in leases:
            self._finish(lease)

    def release_thread(self, thread_id: str) -> None:
        self.release_acquisitions(self.thread_leases(thread_id))

    def acknowledge(self, actor_name: str, key: str, batch_id: str, *, expected: _Lease | None = None) -> bool:
        lease = self._lookup(actor_name, key, batch_id, expected)
        return lease is not None and self._finish(lease, acknowledge=True)

    def release(self, actor_name: str, key: str, batch_id: str, *, expected: _Lease | None = None) -> None:
        lease = self._lookup(actor_name, key, batch_id, expected)
        if lease is not None:
            self._finish(lease)

    def owns(
        self, actor_name: str, key: str, batch_id: str, correlation_id: str, thread_id: str, verify: bool = False,
    ) -> bool:
        return self._is_stateless(actor_name) or self.delivery_lease(
            actor_name, key, batch_id, correlation_id, thread_id, verify,
        ) is not None

    def delivery_lease(
        self, actor_name: str, key: str, batch_id: str, correlation_id: str, thread_id: str, verify: bool = False,
    ) -> _Lease | None:
        """Whether `thread_id` may keep delivering the batch. A lease lost to another deliverer (or never held
        here, e.g. a gate resumed after a restart) must be re-established first; `verify` re-checks a held
        lease against the store before irreversible steps (resuming an approval, acknowledging)."""
        lease = self._lookup(actor_name, key, batch_id)
        if lease is None:
            return self.acquire_durable(actor_name, key, {"batch_id": batch_id, "correlation_id": correlation_id}, thread_id,
                                        resumes=True)
        if lease.thread_id != thread_id or not self._active(lease):
            return None
        if verify and not self._renew(lease, verify=True):
            return None
        return lease

    def verify_acquisition(self, lease: _Lease) -> bool:
        """Recheck the original acquisition after an external callback, without reacquiring."""
        return self._renew(lease, verify=True)

    def _renew(self, lease: _Lease, *, verify: bool = False) -> bool:
        # Explicit verification must serialize with writes. The shared renewer can
        # revisit a busy acquisition next tick without delaying other parked keys.
        if not lease.operation.acquire(blocking=verify):
            return False
        try:
            if not self._active(lease):
                return False
            previous_expiry = lease.expires_at
            kept = self._claim(lease)
            # After a lapse a successful claim can be a new acquisition, even
            # for a batch that a replacement has already acknowledged.
            if kept:
                if not verify and time.time() < previous_expiry:
                    return self._active(lease)
                try:
                    _, fresh = self._pending(lease)
                except BaseException:
                    lease.expires_at = 0.0  # Retry verification on the next pulse.
                    raise
                if fresh is not None:
                    return self._active(lease)
            self._retire(lease, release=kept)
        finally:
            lease.operation.release()
        delivery_metrics().add_outbox_recovered(self.org_name, "lease_lost")
        self._record_flight(lease.correlation_id, f"{lease.actor}[{lease.key}]", "OUTBOX_LEASE_LOST",
                            f"batch {lease.batch_id} lease was taken by another deliverer")
        return False

    def _ensure_lease_renewer(self) -> None:
        """Called under the dictionary guard when publishing an active acquisition."""
        if self._lease_renewer is None or not self._lease_renewer.is_alive():
            renewer = threading.Thread(target=self._renew_leases, name="aorg-outbox-lease", daemon=True)
            renewer.start()
            self._lease_renewer = renewer

    def _renew_leases(self) -> None:
        while not self._lease_stop.wait(max(0.1, self.duration / 3)):
            with self._held_leases_guard:
                held = [lease for lease in self._held_batch_leases.values() if lease.phase == "active"]
            for lease in held:
                try:
                    self._renew(lease)
                except Exception:
                    _log.exception("Renewing outbox lease on %s[%s] failed", lease.actor, lease.key)
