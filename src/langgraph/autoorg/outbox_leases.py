"""Exclusive delivery of persisted batches for all LangGraph dispatch paths."""
from __future__ import annotations

import logging
import os
import socket
import threading
import time
from typing import Any, Callable
import uuid

from autoorg_core.actor_store import ActorStateStore
from autoorg_core.internal_delivery import InternalDeliveryController
from autoorg_core.telemetry import delivery_metrics

_log = logging.getLogger(__name__)


class OutboxDeliveryLeases:
    """Keep lease ownership independent of graph construction, approvals and adapter I/O.

    The engine supplies the current actor lookup (bundles may change), flight recorder and
    retry entry point. Parked threads retain their leases until resume, takeover or shutdown.
    """

    def __init__(
        self, store: ActorStateStore, delivery: InternalDeliveryController, org_name: str,
        *, is_stateless: Callable[[str], bool], record_flight: Callable[[str, str, str, str], None],
        retry: Callable[[str, str, str, str, str | None], None],
    ) -> None:
        self.actor_store = store
        self.internal_delivery = delivery
        self.org_name = org_name
        self._is_stateless = is_stateless
        self._record_flight = record_flight
        self._retry = retry
        self.duration = 30.0
        self.owner = f"{socket.gethostname()}:{os.getpid()}:{uuid.uuid4().hex}"
        self._held_batch_leases: dict[str, dict[str, Any]] = {}
        self._held_leases_guard = threading.Lock()
        self._lease_stop = threading.Event()
        self._lease_renewer: threading.Thread | None = None

    def close(self) -> None:
        self._lease_stop.set()
        if self._lease_renewer is not None:
            self._lease_renewer.join(timeout=2.0)
        with self._held_leases_guard:
            held = list(self._held_batch_leases.values())
            self._held_batch_leases.clear()
        for lease in held:
            self._release_lease(lease)

    def checkpoint(self, actor: str, key: str, batch_id: str, cursor: int) -> bool:
        return self.actor_store.try_checkpoint_batch(actor, key, batch_id, self.owner, cursor)

    def record_failure(
        self, actor: str, key: str, batch_id: str, error: str, max_attempts: int, permanent: bool,
    ) -> dict[str, Any] | None:
        return self.actor_store.record_batch_failure(
            actor, key, batch_id, error, max_attempts, permanent=permanent, owner=self.owner,
        )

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
        """Takes exclusive delivery of a persisted batch: skips it when this engine is already flushing it
        or another deliverer holds a live lease, and re-reads the store after claiming so a batch
        acknowledged since it was loaded is never flushed again."""
        if self._is_stateless(actor_name):
            return True
        batch_id = batch["batch_id"]
        local_id = self.local_id(actor_name, key, batch_id)
        lease = {"actor": actor_name, "key": key, "batch_id": batch_id,
                 "correlation_id": batch["correlation_id"], "thread_id": thread_id,
                 "acquired_at": time.monotonic()}
        with self._held_leases_guard:
            if local_id in self._held_batch_leases:
                return False
            self._held_batch_leases[local_id] = lease
        claimed = False
        earlier = None
        try:
            claimed = self.actor_store.try_claim_batch(actor_name, key, batch_id, self.owner, self.duration)
            if claimed:
                current = self.actor_store.load_one(actor_name, key)
                fresh = next((b for b in current.pending_batches if b["batch_id"] == batch_id and not b.get("dead")), None) if current is not None else None
                if fresh is not None:
                    earlier = self._earlier_tool_batch(current.pending_batches, fresh)
                if fresh is not None and earlier is None:
                    if "delivered_through" in fresh:
                        batch["delivered_through"] = fresh["delivered_through"]
                    if "hop_count" in fresh:
                        batch["hop_count"] = fresh["hop_count"]
                    self._ensure_lease_renewer()
                    return True
                self.actor_store.release_batch_claim(actor_name, key, batch_id, self.owner)
        except BaseException:
            if claimed:
                self._release_lease(lease)
            with self._held_leases_guard:
                self._held_batch_leases.pop(local_id, None)
            raise
        with self._held_leases_guard:
            self._held_batch_leases.pop(local_id, None)
        if earlier is not None and defer_if_blocked and not earlier.get("dead"):
            # Release both claims before scheduling. Never wait under the turn lock or hold up callbacks.
            corr = batch["correlation_id"]
            self.internal_delivery.record_deferred()
            self.internal_delivery.schedule_deferred_retry(
                local_id, lambda: self._retry(actor_name, key, batch_id, corr, inbox_root_id)
            )
        return False

    def _release_lease(self, lease: dict[str, Any]) -> None:
        if "acquired_at" in lease:
            delivery_metrics().record_lease_hold(time.monotonic() - lease["acquired_at"], self.org_name)
        try:
            self.actor_store.release_batch_claim(lease["actor"], lease["key"], lease["batch_id"], self.owner)
        except Exception:
            _log.exception("Releasing outbox lease on %s[%s] batch %s failed; it expires on its own",
                           lease["actor"], lease["key"], lease["batch_id"])

    def release_thread(self, thread_id: str) -> None:
        with self._held_leases_guard:
            mine = [lid for lid, lease in self._held_batch_leases.items() if lease["thread_id"] == thread_id]
            leases = [self._held_batch_leases.pop(lid) for lid in mine]
        for lease in leases:
            self._release_lease(lease)

    def acknowledge(self, actor_name: str, key: str, batch_id: str) -> bool:
        removed = self.actor_store.acknowledge(actor_name, key, batch_id, owner=self.owner)
        with self._held_leases_guard:
            lease = self._held_batch_leases.pop(self.local_id(actor_name, key, batch_id), None)
        if lease is not None and "acquired_at" in lease:
            delivery_metrics().record_lease_hold(time.monotonic() - lease["acquired_at"], self.org_name)
        if removed:
            self.internal_delivery.mark_acknowledged(self.local_id(actor_name, key, batch_id))
        return removed

    def release(self, actor_name: str, key: str, batch_id: str) -> None:
        with self._held_leases_guard:
            lease = self._held_batch_leases.pop(self.local_id(actor_name, key, batch_id), None)
        if lease is not None:
            self._release_lease(lease)

    def _drop_lost_lease(self, lease: dict[str, Any]) -> None:
        with self._held_leases_guard:
            local_id = self.local_id(lease["actor"], lease["key"], lease["batch_id"])
            if self._held_batch_leases.get(local_id) is lease:
                del self._held_batch_leases[local_id]
        if "acquired_at" in lease:
            delivery_metrics().record_lease_hold(time.monotonic() - lease["acquired_at"], self.org_name)
        delivery_metrics().add_outbox_recovered(self.org_name, "lease_lost")
        self._record_flight(lease["correlation_id"], f"{lease['actor']}[{lease['key']}]", "OUTBOX_LEASE_LOST",
                            f"batch {lease['batch_id']} lease was taken by another deliverer")

    def owns(
        self, actor_name: str, key: str, batch_id: str, correlation_id: str, thread_id: str, verify: bool = False,
    ) -> bool:
        """Whether `thread_id` may keep delivering the batch. A lease lost to another deliverer (or never held
        here, e.g. a gate resumed after a restart) must be re-established first; `verify` re-checks a held
        lease against the store before irreversible steps (resuming an approval, acknowledging)."""
        if self._is_stateless(actor_name):
            return True
        with self._held_leases_guard:
            lease = self._held_batch_leases.get(self.local_id(actor_name, key, batch_id))
        if lease is None:
            return self.try_acquire(actor_name, key, {"batch_id": batch_id, "correlation_id": correlation_id}, thread_id)
        if lease["thread_id"] != thread_id:
            return False
        if not verify:
            return True
        if self.actor_store.try_claim_batch(actor_name, key, batch_id, self.owner, self.duration):
            current = self.actor_store.load_one(actor_name, key)
            if current is not None and any(b["batch_id"] == batch_id and not b.get("dead") for b in current.pending_batches):
                return True
            # Another deliverer finished the batch while this one's lease had lapsed.
            self._release_lease(lease)
        self._drop_lost_lease(lease)
        return False

    def _ensure_lease_renewer(self) -> None:
        with self._held_leases_guard:
            if self._lease_renewer is not None and self._lease_renewer.is_alive():
                return
            self._lease_renewer = threading.Thread(target=self._renew_leases, name="aorg-outbox-lease", daemon=True)
            self._lease_renewer.start()

    def _renew_leases(self) -> None:
        while not self._lease_stop.wait(max(0.1, self.duration / 3)):
            with self._held_leases_guard:
                held = list(self._held_batch_leases.values())
            for lease in held:
                try:
                    kept = self.actor_store.try_claim_batch(
                        lease["actor"], lease["key"], lease["batch_id"], self.owner, self.duration)
                except Exception:
                    _log.exception("Renewing outbox lease on %s[%s] failed", lease["actor"], lease["key"])
                    continue
                if not kept:
                    self._drop_lost_lease(lease)
