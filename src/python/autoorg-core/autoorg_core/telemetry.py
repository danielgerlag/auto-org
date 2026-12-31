"""
OpenTelemetry W3C TraceContext spans + deterministic `aorg replay`-compatible JSONL recorder
for Python LangGraph auto-org runtimes.

Zero hard dependency on `opentelemetry-*`: when `[otel]` extra is installed and `[telemetry].otlp_endpoint`
is configured, spans export over OTLP HTTP to Jaeger / Aspire / OTel Collector; otherwise spans are zero-overhead no-ops.
"""
from __future__ import annotations

from contextlib import contextmanager
import json
from pathlib import Path
import threading
from typing import Any, Iterator
import weakref


class _NoOpSpan:
    def set_attribute(self, key: str, value: Any) -> None:
        pass


class OrgTelemetry:
    def __init__(self, otlp_endpoint: str | None = None, service_name: str = "auto-org") -> None:
        self._tracer: Any = None
        self._provider: Any = None
        if otlp_endpoint:
            self._init_otlp(otlp_endpoint, service_name)
        else:
            try:
                from opentelemetry import trace  # type: ignore[import-not-found]
                self._tracer = trace.get_tracer("AutoOrg.Runtime", "0.1.0")
            except Exception:
                self._tracer = None

    def _init_otlp(self, otlp_endpoint: str, service_name: str) -> None:
        try:
            from opentelemetry.exporter.otlp.proto.http.trace_exporter import OTLPSpanExporter  # type: ignore[import-not-found]
            from opentelemetry.sdk.resources import Resource  # type: ignore[import-not-found]
            from opentelemetry.sdk.trace import TracerProvider  # type: ignore[import-not-found]
            from opentelemetry.sdk.trace.export import BatchSpanProcessor  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError(
                "Telemetry OTLP export requires the [otel] extra: pip install 'autoorg-langgraph[otel]'"
            ) from exc

        ep = otlp_endpoint.strip().rstrip("/")
        if not ep.endswith("/v1/traces"):
            ep = ep + "/v1/traces"

        provider = TracerProvider(resource=Resource.create({"service.name": service_name}))
        provider.add_span_processor(BatchSpanProcessor(OTLPSpanExporter(endpoint=ep)))
        self._provider = provider
        self._tracer = provider.get_tracer("AutoOrg.Runtime", "0.1.0")

    @contextmanager
    def start_span(self, name: str, attributes: dict[str, Any] | None = None) -> Iterator[Any]:
        if self._tracer is None:
            yield _NoOpSpan()
            return
        with self._tracer.start_as_current_span(name) as span:
            if attributes:
                for k, v in attributes.items():
                    if v is not None:
                        span.set_attribute(k, v if isinstance(v, (bool, int, float, str)) else str(v))
            yield span

    @staticmethod
    def record_error(span: Any, exc: BaseException) -> None:
        """Marks a span failed when its error is handled instead of leaving the span's block."""
        if isinstance(span, _NoOpSpan):
            return
        from opentelemetry.trace import Status, StatusCode  # type: ignore[import-not-found]
        span.record_exception(exc)
        span.set_status(Status(StatusCode.ERROR, str(exc)))

    def flush_and_close(self) -> None:
        if self._provider is not None:
            try:
                self._provider.force_flush(timeout_millis=5000)
                self._provider.shutdown()
            except Exception:
                pass


class IngressMetrics:
    """`aorg.ingress.*` instruments on the `AutoOrg.Runtime` meter (mirrors .NET `OrgTelemetry.Meter`).

    No-ops when `opentelemetry-api` is not installed; otherwise measurements go to the global `MeterProvider`.
    """

    def __init__(self) -> None:
        self._controllers: weakref.WeakSet[Any] = weakref.WeakSet()
        self._inboxes: weakref.WeakSet[Any] = weakref.WeakSet()
        self._admitted: Any = None
        self._rejected: Any = None
        self._inflight: Any = None
        self._queue_wait: Any = None
        self._handoff_latency: Any = None
        self._end_to_end: Any = None
        self._attempts: Any = None
        self._dead_lettered: Any = None
        self._lease_lost: Any = None
        try:
            from opentelemetry import metrics  # type: ignore[import-not-found]
            from opentelemetry.metrics import Observation  # type: ignore[import-not-found]
        except Exception:
            return
        meter = metrics.get_meter("AutoOrg.Runtime", "0.1.0")
        self._admitted = meter.create_counter("aorg.ingress.admitted", description="Public ingress requests admitted.")
        self._rejected = meter.create_counter("aorg.ingress.rejected", description="Public ingress requests rejected with 429, by reason.")
        self._inflight = meter.create_up_down_counter("aorg.ingress.inflight", description="Public ingress requests currently executing.")
        self._queue_wait = meter.create_histogram("aorg.ingress.queue_wait", unit="s", description="Inbox: admission to first claim.")
        self._handoff_latency = meter.create_histogram("aorg.ingress.handoff_latency", unit="s", description="Inbox: claim to durable receiver point.")
        self._end_to_end = meter.create_histogram("aorg.ingress.end_to_end", unit="s", description="Inbox: admission to completed.")
        self._attempts = meter.create_counter("aorg.ingress.attempts", description="Inbox: dispatch attempts (claims).")
        self._dead_lettered = meter.create_counter("aorg.ingress.dead_lettered", description="Inbox: entries dead-lettered after max_attempts.")
        self._lease_lost = meter.create_counter("aorg.ingress.lease_lost", description="Inbox: lane leases lost to another dispatcher.")

        def observe_waiters(_options: Any) -> list[Any]:
            return [Observation(c.sync_waiters, {"org.name": c.org_name}) for c in list(self._controllers)]

        def observe_depth(_options: Any) -> list[Any]:
            return [Observation(i.dispatcher.cached_stats.depth, {"org.name": i.scope}) for i in list(self._inboxes)]

        def observe_oldest(_options: Any) -> list[Any]:
            return [Observation(i.dispatcher.cached_stats.oldest_age_sec, {"org.name": i.scope}) for i in list(self._inboxes)]

        meter.create_observable_gauge("aorg.ingress.sync_waiters", callbacks=[observe_waiters],
                                      description="Public ingress roots waiting on a per-key lock.")
        meter.create_observable_gauge("aorg.ingress.depth", callbacks=[observe_depth],
                                      description="Inbox: queued and leased entries per scope.")
        meter.create_observable_gauge("aorg.ingress.oldest_age_seconds", callbacks=[observe_oldest], unit="s",
                                      description="Inbox: age of the oldest queued or leased entry per scope.")

    def register(self, controller: Any) -> None:
        self._controllers.add(controller)

    def register_inbox(self, inbox: Any) -> None:
        self._inboxes.add(inbox)

    def admitted(self, attrs: dict[str, str]) -> None:
        if self._admitted is not None:
            self._admitted.add(1, attrs)

    def rejected(self, attrs: dict[str, str]) -> None:
        if self._rejected is not None:
            self._rejected.add(1, attrs)

    def inflight(self, delta: int, attrs: dict[str, str]) -> None:
        if self._inflight is not None:
            self._inflight.add(delta, attrs)

    def queue_wait(self, seconds: float, attrs: dict[str, str]) -> None:
        if self._queue_wait is not None:
            self._queue_wait.record(max(0.0, seconds), attrs)

    def handoff_latency(self, seconds: float, attrs: dict[str, str]) -> None:
        if self._handoff_latency is not None:
            self._handoff_latency.record(max(0.0, seconds), attrs)

    def end_to_end(self, seconds: float, attrs: dict[str, str]) -> None:
        if self._end_to_end is not None:
            self._end_to_end.record(max(0.0, seconds), attrs)

    def attempt(self, attrs: dict[str, str]) -> None:
        if self._attempts is not None:
            self._attempts.add(1, attrs)

    def dead_lettered(self, attrs: dict[str, str]) -> None:
        if self._dead_lettered is not None:
            self._dead_lettered.add(1, attrs)

    def lease_lost(self, attrs: dict[str, str]) -> None:
        if self._lease_lost is not None:
            self._lease_lost.add(1, attrs)


_ingress_metrics: IngressMetrics | None = None
_ingress_metrics_lock = threading.Lock()


def ingress_metrics() -> IngressMetrics:
    global _ingress_metrics
    with _ingress_metrics_lock:
        if _ingress_metrics is None:
            _ingress_metrics = IngressMetrics()
        return _ingress_metrics


class DeliveryMetrics:
    """Internal delivery metrics (`aorg.delivery.*`, `aorg.outbox.*`, `aorg.agent.reruns`,
    `aorg.cluster.forward_*`, `aorg.cascade.depth`, `aorg.db.pool_wait`, `aorg.orleans.flush_failures`)
    on the `AutoOrg.Runtime` meter (mirrors .NET `OrgTelemetry.Meter`).

    No-ops when `opentelemetry-api` is not installed; otherwise measurements go to the global `MeterProvider`.
    """

    def __init__(self) -> None:
        self._outbox_sources: weakref.WeakSet[Any] = weakref.WeakSet()
        self._dropped_unknown_target: Any = None
        self._batch_late: Any = None
        self._batch_dead_lettered: Any = None
        self._receiver_wait: Any = None
        self._lease_hold: Any = None
        self._effect_latency: Any = None
        self._outbox_recovered: Any = None
        self._waiters: Any = None
        self._agent_reruns: Any = None
        self._forward_latency: Any = None
        self._forward_timeouts: Any = None
        self._cascade_depth: Any = None
        self._db_pool_wait: Any = None
        self._db_lock_wait: Any = None
        self._db_lock_hold: Any = None
        self._orleans_flush_failures: Any = None
        try:
            from opentelemetry import metrics  # type: ignore[import-not-found]
            from opentelemetry.metrics import Observation  # type: ignore[import-not-found]
        except Exception:
            return
        meter = metrics.get_meter("AutoOrg.Runtime", "0.1.0")
        self._dropped_unknown_target = meter.create_counter(
            "aorg.delivery.dropped_unknown_target",
            description="Internal emits dropped because the target does not exist.",
        )
        self._batch_late = meter.create_counter(
            "aorg.delivery.batch_late",
            description="How often an outbox delivery became late: it kept failing until the first warning, and is still retried.",
        )
        self._batch_dead_lettered = meter.create_counter(
            "aorg.delivery.batch_dead_lettered",
            description="Outbox batches parked as dead after permanent failure or max attempts.",
        )
        self._receiver_wait = meter.create_histogram("aorg.delivery.receiver_wait", unit="s",
                                                     description="Time a hop waits for the receiver's actor or thread lock.")
        self._lease_hold = meter.create_histogram("aorg.delivery.lease_hold", unit="s",
                                                  description="Duration an outbox batch delivery lease is held.")
        self._effect_latency = meter.create_histogram("aorg.delivery.effect_latency", unit="s",
                                                      description="Duration of an outbox effect execution, by effect kind.")
        self._outbox_recovered = meter.create_counter("aorg.outbox.recovered",
                                                      description="Outbox batches recovered, by reason (reaper, startup, lease_lost).")
        self._waiters = meter.create_up_down_counter("aorg.delivery.waiters",
                                                     description="Current actor/thread lock waiters per pod.")
        self._agent_reruns = meter.create_counter("aorg.agent.reruns",
                                                  description="Agent runs whose inbound envelope id was already run on this pod.")
        self._forward_latency = meter.create_histogram("aorg.cluster.forward_latency", unit="s",
                                                       description="Rendezvous cluster forward HTTP attempt duration.")
        self._forward_timeouts = meter.create_counter("aorg.cluster.forward_timeouts",
                                                      description="Rendezvous cluster forward HTTP attempts that timed out.")
        self._cascade_depth = meter.create_histogram("aorg.cascade.depth",
                                                     description="Maximum hop depth reached by a delivery cascade.")
        self._db_pool_wait = meter.create_histogram("aorg.db.pool_wait", unit="s",
                                                    description="Time waiting to acquire a PostgreSQL connection.")
        self._db_lock_wait = meter.create_histogram("aorg.db.lock_wait", unit="s",
                                                    description="PostgreSQL advisory lock acquisition including connection admission.")
        self._db_lock_hold = meter.create_histogram("aorg.db.lock_hold", unit="s",
                                                    description="PostgreSQL advisory lock lifetime through release.")
        self._orleans_flush_failures = meter.create_counter("aorg.orleans.flush_failures",
                                                            description="Orleans grain outbox flush failures.")

        def observe_pending(_options: Any) -> list[Any]:
            return [Observation(s.cached_outbox_stats()[0], {"org.name": s.org_name}) for s in list(self._outbox_sources)]

        def observe_oldest(_options: Any) -> list[Any]:
            return [Observation(s.cached_outbox_stats()[1], {"org.name": s.org_name}) for s in list(self._outbox_sources)]

        meter.create_observable_gauge("aorg.outbox.pending", callbacks=[observe_pending],
                                      description="Pending outbox batches awaiting delivery.")
        meter.create_observable_gauge("aorg.outbox.oldest_pending_age_seconds", callbacks=[observe_oldest], unit="s",
                                      description="Age of the oldest pending outbox batch.")

    def dropped_unknown_target(self, attrs: dict[str, Any]) -> None:
        if self._dropped_unknown_target is not None:
            self._dropped_unknown_target.add(1, attrs)

    def batch_late(self, attrs: dict[str, Any]) -> None:
        if self._batch_late is not None:
            self._batch_late.add(1, attrs)

    def batch_dead_lettered(self, attrs: dict[str, Any]) -> None:
        if self._batch_dead_lettered is not None:
            self._batch_dead_lettered.add(1, attrs)

    def register_outbox_source(self, source: Any) -> None:
        self._outbox_sources.add(source)

    def record_receiver_wait(self, seconds: float, org_name: str, target_kind: str) -> None:
        if self._receiver_wait is not None:
            self._receiver_wait.record(seconds, {"org.name": org_name, "target.kind": target_kind})

    def record_lease_hold(self, seconds: float, org_name: str) -> None:
        if self._lease_hold is not None:
            self._lease_hold.record(seconds, {"org.name": org_name})

    def record_effect_latency(self, seconds: float, org_name: str, effect_kind: str) -> None:
        if self._effect_latency is not None:
            self._effect_latency.record(seconds, {"org.name": org_name, "effect.kind": effect_kind})

    def add_outbox_recovered(self, org_name: str, reason: str, count: int = 1) -> None:
        if self._outbox_recovered is not None:
            self._outbox_recovered.add(count, {"org.name": org_name, "reason": reason})

    def add_waiters(self, delta: int, org_name: str, target_kind: str) -> None:
        if self._waiters is not None:
            self._waiters.add(delta, {"org.name": org_name, "target.kind": target_kind})

    def add_agent_rerun(self, org_name: str, agent_name: str) -> None:
        if self._agent_reruns is not None:
            self._agent_reruns.add(1, {"org.name": org_name, "org.agent": agent_name})

    def record_forward_latency(self, seconds: float, outcome: str) -> None:
        if self._forward_latency is not None:
            self._forward_latency.record(seconds, {"outcome": outcome})

    def add_forward_timeout(self) -> None:
        if self._forward_timeouts is not None:
            self._forward_timeouts.add(1)

    def record_cascade_depth(self, depth: int, org_name: str) -> None:
        if self._cascade_depth is not None:
            self._cascade_depth.record(depth, {"org.name": org_name})

    def record_db_pool_wait(self, seconds: float) -> None:
        if self._db_pool_wait is not None:
            self._db_pool_wait.record(seconds)

    def record_db_lock_wait(self, seconds: float, kind: str) -> None:
        if self._db_lock_wait is not None:
            self._db_lock_wait.record(seconds, {"lock.kind": kind})

    def record_db_lock_hold(self, seconds: float, kind: str) -> None:
        if self._db_lock_hold is not None:
            self._db_lock_hold.record(seconds, {"lock.kind": kind})

    def add_orleans_flush_failure(self, org_name: str, actor_name: str, effect_kind: str) -> None:
        if self._orleans_flush_failures is not None:
            self._orleans_flush_failures.add(1, {"org.name": org_name, "org.actor": actor_name, "effect.kind": effect_kind})


_delivery_metrics: DeliveryMetrics | None = None
_delivery_metrics_lock = threading.Lock()


def delivery_metrics() -> DeliveryMetrics:
    global _delivery_metrics
    with _delivery_metrics_lock:
        if _delivery_metrics is None:
            _delivery_metrics = DeliveryMetrics()
        return _delivery_metrics


class JsonlReplayRecorder:
    """Appends actor turns in exact `aorg replay <bundle.orgir.json> <trace.jsonl>` format."""

    def __init__(self, file_path: str | Path) -> None:
        self.file_path = Path(file_path).resolve()
        self.file_path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = threading.Lock()

    def record_actor_turn(
        self,
        envelope_id: str,
        correlation_id: str,
        sender: str,
        target: str,
        msg_type: str,
        payload: dict[str, Any],
        effect_results: list[Any],
    ) -> None:
        line = json.dumps({
            "envelopeId": envelope_id,
            "correlationId": correlation_id,
            "sender": sender,
            "target": target,
            "msgType": msg_type,
            "payload": payload,
            "effectResults": effect_results,
        })
        with self._lock, open(self.file_path, "a", encoding="utf-8") as f:
            f.write(line + "\n")
