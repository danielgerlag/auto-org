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
