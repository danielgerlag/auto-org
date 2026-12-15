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
    """`aorg.delivery.*` instruments on the `AutoOrg.Runtime` meter (mirrors .NET `OrgTelemetry.Meter`)."""

    def __init__(self) -> None:
        self._dropped_unknown_target: Any = None
        self._batch_dead_lettered: Any = None
        try:
            from opentelemetry import metrics  # type: ignore[import-not-found]
        except Exception:
            return
        meter = metrics.get_meter("AutoOrg.Runtime", "0.1.0")
        self._dropped_unknown_target = meter.create_counter(
            "aorg.delivery.dropped_unknown_target",
            description="Internal emits dropped because the target does not exist.",
        )
        self._batch_dead_lettered = meter.create_counter(
            "aorg.delivery.batch_dead_lettered",
            description="Outbox batches parked as dead after permanent failure or max attempts.",
        )

    def dropped_unknown_target(self, attrs: dict[str, Any]) -> None:
        if self._dropped_unknown_target is not None:
            self._dropped_unknown_target.add(1, attrs)

    def batch_dead_lettered(self, attrs: dict[str, Any]) -> None:
        if self._batch_dead_lettered is not None:
            self._batch_dead_lettered.add(1, attrs)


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
