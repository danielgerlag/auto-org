"""Bridge broker settlement to the shared ingress inbox and the actor's committed outbox."""
from __future__ import annotations

from collections.abc import Callable
from concurrent.futures import Future
from contextlib import ExitStack
from dataclasses import replace
from functools import partial
import logging
from threading import Condition, Event, Thread
from time import monotonic
from typing import Any

from . import messaging
from .bindings import OrgBindingsValidationError
from .effects import _statements
from .ingress_inbox import (
    IngressInbox, IngressRejectedError, IngressSubmission, acquire_shared_inbox, encode_length_prefixed,
    envelope_to_dict, recover_outboxes_until_stopped, release_shared_inbox, sha256_hex,
)
from .kernel import OrgEnvelope
from .messaging import AdmissionDisposition, BrokerMessage, MessagingInput, MessagingProvider
from .outbox_retry import TemporaryFailure
from .proof import canonical_sha256
from .value_types import to_json_value

_log = logging.getLogger(__name__)


class MessagingHost:
    shutdown_grace = 3.0

    def __init__(self, engine: Any):
        self.engine = engine
        self.bindings = engine.bindings.messaging
        self.providers: dict[str, MessagingProvider] = {}
        self.inbox: IngressInbox | None = None
        self._resources = ExitStack()
        self._workers: list[Thread] = []
        self._stop = Event()
        self._publishing = Condition()
        self._active = 0
        self._cancel_sends = False

    def validate_emitters(self, ir: dict[str, Any]) -> None:
        messages = {out.message for out in self.bindings.outputs.values()}
        if not messages:
            return

        def bound(route: dict[str, Any]) -> bool:
            return route["msgType"] in messages and "External" in route["targets"]

        if (any(bound(route) for agent in ir.get("agents") or [] for route in agent.get("emits") or [])
                or any(stmt["$type"] == "emit" and bound(stmt)
                       for actor in ir.get("actors") or [] if actor.get("isStateless")
                       for handler in actor["handlers"] for stmt in _statements(handler["body"]))):
            raise OrgBindingsValidationError("Messaging outputs require stateful actor emitters with a durable outbox.")

    def start(self) -> None:
        self.validate_emitters(self.engine.ir)
        if self.bindings.outputs and self.engine.actor_store.capabilities.get("durability") in (None, "process", "backend-defined"):
            raise OrgBindingsValidationError("Messaging outputs require a durable actor store.")
        if self.bindings.inputs:
            if self.engine.bindings.ingress.effective_inbox == "off":
                raise OrgBindingsValidationError("Messaging inputs cannot use [ingress] inbox = 'off'.")
            self.inbox = acquire_shared_inbox(
                self.engine, lambda: self.engine.create_ingress_inbox(recover_outboxes=True))
            if self.inbox is None or "durable" not in self.inbox.store.capabilities.split(";"):
                raise OrgBindingsValidationError("Messaging inputs require a durable ingress inbox.")
        for conn in self.bindings.connections.values():
            provider = messaging.discover_provider(conn.provider).create(conn)
            self.providers[conn.name] = provider
            self._resources.callback(provider.close)
        if self.inbox is not None:
            self.inbox.start()
            for source in self.bindings.inputs.values():
                worker = Thread(target=self._consume, args=(source,), name=f"aorg-input-{source.name}", daemon=True)
                worker.start()
                self._workers.append(worker)
        elif self.bindings.outputs:
            reaper = Thread(target=recover_outboxes_until_stopped, args=(self.engine, self._stop),
                            name="aorg-messaging-recovery", daemon=True)
            reaper.start()
            self._workers.append(reaper)

    def _consume(self, source: MessagingInput) -> None:
        provider = self.providers[source.connection]
        while not self._stop.is_set():
            try:
                provider.run(source, partial(self._admit, source), self._stop)
                reason = "unexpected return"
            except Exception as exc:
                reason = type(exc).__name__
            if self._stop.is_set():
                return
            _log.error("Messaging input '%s' stopped (%s); restarting.", source.name, reason)
            self._stop.wait(1)

    def _admit(self, source: MessagingInput, message: BrokerMessage) -> AdmissionDisposition:
        inbox = self.inbox
        if self._stop.is_set() or inbox is None:
            return AdmissionDisposition.RETRY
        if not isinstance(message.id, str) or not message.id.strip():
            return AdmissionDisposition.REJECT
        try:
            # map_input checks the current bundle's external sender, target and route before mapping.
            envelope = messaging.map_input(self.engine.ir, source, message)
            if envelope is None:
                return AdmissionDisposition.ACCEPT
            identity = encode_length_prefixed(self.engine.org_name, source.connection, source.name, message.id)
            envelope_id = "mb_" + sha256_hex(identity)
            envelope = replace(envelope, envelope_id=envelope_id, root_envelope_id=envelope_id)
            digest = canonical_sha256(to_json_value(envelope_to_dict(envelope)))
        except (ValueError, TypeError, OverflowError, RecursionError):
            return AdmissionDisposition.REJECT
        except Exception:
            return AdmissionDisposition.RETRY
        try:
            inbox.admit(IngressSubmission(envelope, digest, inbox.pod_id, f"messaging:{source.name}", "async"))
        except IngressRejectedError as exc:
            if exc.code in (IngressRejectedError.IDEMPOTENCY_CONFLICT, IngressRejectedError.INVALID_PAYLOAD):
                return AdmissionDisposition.REJECT
            return AdmissionDisposition.RETRY
        except Exception:
            return AdmissionDisposition.RETRY
        return AdmissionDisposition.ACCEPT

    def _send(self, provider: MessagingProvider, output: messaging.MessagingOutput, message: BrokerMessage) -> None:
        # A synchronous driver may never return. Only the delivery thread can advance the outbox.
        confirmation: Future[None] = Future()

        def publish() -> None:
            try:
                provider.send(output, message)
            except BaseException as exc:
                confirmation.set_exception(exc)
            else:
                confirmation.set_result(None)
            with self._publishing:
                self._publishing.notify_all()

        with self._publishing:
            if not self._cancel_sends:
                Thread(target=publish, name=f"aorg-output-{output.name}", daemon=True).start()
                self._publishing.wait_for(lambda: confirmation.done() or self._cancel_sends)
            if self._cancel_sends:
                raise TemporaryFailure("Messaging shutdown interrupted confirmation.")
        confirmation.result()

    def deliver(self, envelope: OrgEnvelope, record: Callable[[OrgEnvelope], None]) -> None:
        with self._publishing:
            if self._stop.is_set():
                raise TemporaryFailure("Messaging host has closed.")
            self._active += 1
        try:
            failed = []
            invalid = []
            for output in self.bindings.outputs.values():
                if output.message != envelope.msg_type:
                    continue
                try:
                    message = messaging.map_output(output, envelope)
                except ValueError:
                    invalid.append(output.name)
                    continue
                if message is None:
                    continue
                identity = encode_length_prefixed(
                    self.engine.org_name, output.connection, output.name, envelope.envelope_id)
                try:
                    self._send(self.providers[output.connection], output, replace(message, id="mo_" + sha256_hex(identity)))
                except Exception:
                    failed.append(output.name)
            if failed:
                raise TemporaryFailure(f"Messaging outputs not confirmed: {', '.join(failed)}.")
            if invalid:
                raise ValueError(f"Cannot map messaging outputs: {', '.join(invalid)}.")
            record(envelope)
        finally:
            with self._publishing:
                self._active -= 1
                self._publishing.notify_all()

    def close(self) -> None:
        deadline = monotonic() + self.shutdown_grace
        with self._publishing:
            if self._stop.is_set():
                return
            self._stop.set()
        for worker in self._workers:
            worker.join(max(0, deadline - monotonic()))
        with self._publishing:
            if not self._publishing.wait_for(lambda: not self._active, max(0, deadline - monotonic())):
                self._cancel_sends = True
                self._publishing.notify_all()

        # Never detach the inbox hook underneath a delivery already recording its confirmation.
        cleanup = Thread(target=self._finish_close, name="aorg-messaging-close", daemon=True)
        cleanup.start()
        cleanup.join(max(0, deadline - monotonic()))
        if cleanup.is_alive():
            _log.warning("Messaging shutdown grace expired; finishing cleanup in the background.")

    def _finish_close(self) -> None:
        with self._publishing:
            self._publishing.wait_for(lambda: not self._active)
        try:
            if self.inbox is not None:
                release_shared_inbox(self.engine, self.inbox)
                self.inbox = None
        finally:
            try:
                self._resources.close()
            except Exception:
                _log.error("Closing messaging providers failed.")
