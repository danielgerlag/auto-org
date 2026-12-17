---
title: OpenTelemetry & Deterministic Replay
description: W3C distributed tracing (org.turn, org.judge, org.agent, org.outbox, org.human_gate) and deterministic offline aorg replay.
---

# OpenTelemetry and deterministic replay

`auto-org` emits structured W3C TraceContext spans across both `.NET 10` and `Python 3.12` runtimes and streams deterministic JSONL flight traces that replay offline through `aorg replay` with zero LLM calls.

---

## 1. Standard W3C spans

Both `OrgFabricEngine` (`.NET`, via built-in `System.Diagnostics.ActivitySource("AutoOrg.Runtime")`) and `AutoOrgLangGraphEngine` (`Python`, via optional `opentelemetry-api`) emit the same five span names correlated by `org.correlation_id`, `org.envelope_id`, and `org.law_sha256`:

| Span | Key attributes |
| :--- | :--- |
| `org.delivery` | `org.name`, `org.correlation_id`, `org.envelope_id`, `org.sender`, `org.target`, `org.target.kind`, `org.msg_type`, `org.cascade.depth` |
| `org.turn` | `org.name`, `org.law_sha256`, `org.actor`, `org.key`, `org.correlation_id`, `org.envelope_id`, `org.msg_type`, `org.sender`, `org.outcome` |
| `org.judge` | `org.name`, `org.correlation_id`, `org.actor`, `org.judge`, `org.latency_ms`, `org.summary` |
| `org.agent` | `org.name`, `org.law_sha256`, `org.correlation_id`, `org.agent`, `org.model`, `org.provider`, `org.msg_type` |
| `org.outbox` | `org.name`, `org.correlation_id`, `org.actor`, `org.outbox.kind`, `org.tool`, `org.idempotency_key` |
| `org.human_gate` | `org.name`, `org.correlation_id`, `org.actor`, `org.role`, `org.bound_hash`, `org.approved`, `org.principal` |

### Ingress metrics

Both runtimes publish ingress admission metrics on a meter named `AutoOrg.Runtime`: `System.Diagnostics.Metrics.Meter` in .NET (`OrgTelemetry.MeterName`; subscribe with `AddMeter("AutoOrg.Runtime")`), and the optional `opentelemetry-api` global meter provider in Python (no-op when it is not installed). Every instrument carries `org.name`.

| Instrument | Type | Extra tags | Meaning |
| :--- | :--- | :--- | :--- |
| `aorg.ingress.admitted` | counter | | Public ingress requests admitted |
| `aorg.ingress.rejected` | counter | `reason` = `ingress_saturated` \| `key_saturated` | Requests shed with `429` by `[ingress]` admission control |
| `aorg.ingress.inflight` | up-down counter | | Public ingress requests currently executing |
| `aorg.ingress.sync_waiters` | observable gauge | | Ingress requests queued behind a busy actor key or `thread_by` thread |

With the durable inbox on (the default; `[ingress] inbox`), the same meter also publishes:

| Instrument | Type | Extra tags | Meaning |
| :--- | :--- | :--- | :--- |
| `aorg.ingress.admitted` | counter | `decision` = `admitted` \| `duplicate` | Entries written to the inbox, or matched to an existing entry |
| `aorg.ingress.rejected` | counter | `reason` = `lane_full` \| `scope_full` \| `conflict` \| `inbox_unavailable` \| `shutting_down` | Submissions refused with `429`/`503`/`409` |
| `aorg.ingress.depth` | observable gauge | | Queued and leased entries per org (refreshed about once a second) |
| `aorg.ingress.oldest_age_seconds` | observable gauge | | Age of the oldest open entry: the best saturation alarm |
| `aorg.ingress.queue_wait` | histogram (s) | | Admission to first claim |
| `aorg.ingress.handoff_latency` | histogram (s) | | Claim to the durable receiver point |
| `aorg.ingress.end_to_end` | histogram (s) | | Admission to completed |
| `aorg.ingress.attempts` | counter | | Dispatch attempts (claims) |
| `aorg.ingress.dead_lettered` | counter | | Entries dead-lettered after `max_attempts` |
| `aorg.ingress.lease_lost` | counter | | Lane leases taken over by another dispatcher |
| `aorg.ingress.inflight` | up-down counter | | Inbox entries currently dispatching |

Inbox spans (published in both .NET and Python via `AutoOrg.Runtime`): `org.ingress.admit` (`org.lane`, `org.ingress.decision` = `admitted|duplicate|conflict|rejected`, `org.ingress.depth`; its `traceparent` is stored in the entry), `org.ingress.dispatch` (`org.attempt`, `org.outcome`), and `org.ingress.cascade`. Both runtimes publish the same `aorg.ingress.*` meter instruments (`admitted`, `rejected`, `depth`, `oldest_age_seconds`, `queue_wait`, `handoff_latency`, `end_to_end`, `attempts`, `dead_lettered`, `lease_lost`, `inflight`, `sync_waiters`). Flight events: `INGRESS_QUEUED`, `INGRESS_DEDUP`, `INGRESS_REJECTED`, `INGRESS_HANDOFF`, `INGRESS_RETRY`, `INGRESS_FAILED`, `INGRESS_DEAD`, `INGRESS_LEASE_LOST`, `INGRESS_CASCADE_DEFERRED`, `AGENT_DUPLICATE_IGNORED`. Suggested alerts: `oldest_age_seconds` well above the p99 handoff latency, any `dead_lettered`, and the `rejected{reason=lane_full}` rate. Readiness should never depend on depth; shed with `429` instead.

See `docs/server.md` ("Ingress admission control") for the limits behind these metrics.

### Internal delivery metrics

Both runtimes also publish internal delivery, outbox, and cluster-forwarding metrics on the same `AutoOrg.Runtime` meter (via `OrgTelemetry.Meter` in .NET and optional `autoorg_core.telemetry.delivery_metrics()` in Python):

| Instrument | Type | Tags | Meaning |
| :--- | :--- | :--- | :--- |
| `aorg.delivery.receiver_wait` | histogram (s) | `org.name`, `target.kind` (`actor` \| `agent`) | Time a hop waits for the receiver's actor lock or `thread_by` thread lock |
| `aorg.delivery.lease_hold` | histogram (s) | `org.name` | Duration an outbox batch delivery lease is held |
| `aorg.delivery.effect_latency` | histogram (s) | `org.name`, `effect.kind` | Execution duration of each outbox effect (`irreversible_tool`, `emit_message`, `assign_role_task`, etc.) |
| `aorg.outbox.pending` | observable gauge | `org.name` | Pending outbox batches awaiting delivery (cheap count query, not the reaper's JSON scan) |
| `aorg.outbox.oldest_pending_age_seconds` | observable gauge (s) | `org.name` | Age of the oldest pending outbox batch |
| `aorg.outbox.recovered` | counter | `org.name`, `reason` (`reaper` \| `startup` \| `lease_lost`) | Outbox batches recovered or lost to lease takeover |
| `aorg.delivery.waiters` | up-down counter | `org.name`, `target.kind` (`actor` \| `agent`) | Current actor/thread lock waiters per pod |
| `aorg.agent.reruns` | counter | `org.name`, `org.agent` | Agent runs whose inbound `envelope_id` was already executed on this pod (bounded per-pod LRU) |
| `aorg.cluster.forward_latency` | histogram (s) | `outcome` (`ok` \| `timeout` \| `error`) | Rendezvous `/internal/deliver` forward HTTP attempt latency |
| `aorg.cluster.forward_timeouts` | counter | | Rendezvous forward HTTP attempts that timed out |
| `aorg.cascade.depth` | histogram | `org.name` | Maximum hop depth reached by a delivery cascade |
| `aorg.db.pool_wait` | histogram (s) | | Time spent acquiring a PostgreSQL connection from the pool |
| `aorg.db.lock_wait` | histogram (s) | `lock.kind` | PostgreSQL advisory lock acquisition attempts, including connection admission and failed waits |
| `aorg.db.lock_hold` | histogram (s) | `lock.kind` | Time from successful acquisition through local release, including model calls for threaded agents |
| `aorg.orleans.flush_failures` | counter | `org.name`, `org.actor`, `effect.kind` | Orleans grain outbox flush failures |

Each hop is wrapped in an `org.delivery` span. When a cascade's hop depth exceeds the bundle's verified `MaxMailboxes` bound, the runtime records a `CASCADE_BOUND_EXCEEDED` flight event.

`/healthz` includes a `delivery` block summarizing pod-local delivery pressure and outbox backlog:

```json
{
  "delivery": {
    "pendingBatches": 0,
    "oldestPendingAgeSec": 0,
    "waiters": 0
  }
}
```

---

## 2. Declarative `[telemetry]` bindings

Configure OTLP export and deterministic replay recording per environment in `bindings/aorg.<env>.toml` (with `${ENV_VAR}` expansion supported for endpoints and secrets):

```toml
[telemetry]
otlp_endpoint = "http://127.0.0.1:14318"
service_name = "micro-saas-company"
replay_log = "../data/flight-replay.jsonl"
```

### .NET 10 (`AutoOrg.Telemetry.Otlp`)

Install the optional OTLP package and start the exporter from your parsed bindings:

```bash
dotnet add package AutoOrg.Telemetry.Otlp --prerelease
```

```csharp
using AutoOrg.Telemetry.Otlp;

var foundry = FoundryRuntimeConfig.FromBindingsFile("bindings/aorg.prod.toml", spec);
using var tracerProvider = AutoOrgOtlpTelemetry.StartFromBindings(foundry.TelemetryBinding, spec.Name);
```

### Python 3.12 (`autoorg-langgraph[otel]`)

Install the optional `[otel]` extra. `AutoOrgLangGraphEngine` reads `[telemetry]` automatically and flushes spans on `engine.close()` (or context manager exit):

```bash
pip install --pre "autoorg-langgraph[otel]"
```

```python
with AutoOrgLangGraphEngine.from_files("company.orgir.json", "bindings/aorg.prod.toml", tools=tools) as engine:
    engine.submit_external("T-101", "Customer", "SupportDeskActor", "CustomerInbound", payload)
```

---

## 3. Deterministic offline time-travel replay (`aorg replay`)

When `[telemetry].replay_log` is configured, every actor turn appends one JSON line containing the inbound envelope and the exact ordered pre-commit `effectResults` returned by System-1 judges, `read_only` tools, and `extern fn` helpers.

Replay any production or test trace offline through the verified Sans-I/O `OrgStepKernel` without touching LLMs, databases, or external APIs:

```bash
aorg replay examples/MicroSaaSCompany/langgraph/company.orgir.json data/flight-replay.jsonl
```

Because both `.NET` and `Python` write the identical JSONL schema, a flight trace recorded in Python LangGraph replays directly through the `.NET` `aorg replay` CLI and vice versa.

---

## 4. Running local emulators (Jaeger, Azurite, Postgres + pgvector)

Start the local emulator stack included in `infra/docker-compose.emulators.yml` (uses non-conflicting host ports and native `arm64`/`amd64` images):

```bash
# Start Azurite (11000-11002), Postgres + pgvector (15432), and Jaeger OTLP (14317/14318/16686)
docker compose -f infra/docker-compose.emulators.yml up -d

# Run full .NET and Python emulator E2E suites
AUTOORG_RUN_EMULATORS=1 dotnet test tests/AutoOrg.Tests/AutoOrg.Tests.csproj --filter EmulatorIntegrationTests
cd src/langgraph && AUTOORG_RUN_EMULATORS=1 .venv/bin/pytest -v tests/test_emulator_e2e.py

# Inspect live traces in Jaeger UI
open http://127.0.0.1:16686
```

Stop and remove containers when finished:

```bash
docker compose -f infra/docker-compose.emulators.yml --profile cosmos down -v
```

### Foundry model integration with llm-mock

The emulator suite runs the same Foundry-backed agent in .NET and Python using a pinned, local [llm-mock](https://llm-mock.dev/) container. Its test-only gateway requests a tool call on the first model request and lets the follow-up complete normally. The agent's tool emits a message to an actor, and both tests check the actor's output. No hosted LLM or real API key is needed.

Run just these tests from the repository root:

```bash
docker compose -f infra/docker-compose.emulators.yml up -d --wait llm-mock-gateway
AUTOORG_RUN_EMULATORS=1 dotnet test tests/AutoOrg.Tests/AutoOrg.Tests.csproj --filter FullyQualifiedName~LlmMockIntegrationTests
AUTOORG_RUN_EMULATORS=1 python -m pytest src/langgraph/tests/test_llm_mock_integration.py
```
