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
| `aorg.ingress.sync_waiters` | observable gauge | | Ingress requests queued behind a busy actor key or agent thread |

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

See [Ingress admission control](/server/http-api#ingress-admission-control-ingress-429) for the limits behind these metrics.

### Internal delivery metrics

Both runtimes also publish internal delivery, outbox, and cluster-forwarding metrics on the same `AutoOrg.Runtime` meter (via `OrgTelemetry.Meter` in .NET and optional `autoorg_core.telemetry.delivery_metrics()` in Python):

| Instrument | Type | Tags | Meaning |
| :--- | :--- | :--- | :--- |
| `aorg.delivery.receiver_wait` | histogram (s) | `org.name`, `target.kind` (`actor` \| `agent`) | Time a hop waits for the receiver's actor lock or agent thread lock |
| `aorg.delivery.lease_hold` | histogram (s) | `org.name` | Duration an outbox batch delivery lease is held |
| `aorg.delivery.effect_latency` | histogram (s) | `org.name`, `effect.kind` | Execution duration of each outbox effect (`irreversible_tool`, `emit_message`, `assign_role_task`, etc.) |
| `aorg.delivery.batch_late` | counter | `org.name`, `org.actor` | How often an outbox delivery became late: its 5th attempt failed (about 15 seconds), and it is still retried. The hourly warnings don't count. A batch counts again if a later effect gets stuck too, or if it is still failing after an operator retried it. On Orleans each effect counts by itself. Alert on this to hear about an outage early |
| `aorg.delivery.batch_dead_lettered` | counter | `org.name`, `org.actor`, `org.permanent` | Outbox batches that were given up and need a person |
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
| `aorg.orleans.flush_failures` | counter | `org.name`, `org.actor`, `effect.kind` | Failed delivery attempts of Orleans grain outboxes |

Each hop is wrapped in an `org.delivery` span. When a cascade's hop depth exceeds the bundle's verified `max_mailboxes` bound, the runtime records a `CASCADE_BOUND_EXCEEDED` flight event.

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

When `[telemetry].replay_log` is configured, every actor turn appends one JSON line containing the inbound envelope and the exact ordered pre-commit `effectResults` returned by System-1 judges, `readonly` tools, and `extern` helpers. Turns of stateless actors are recorded too. With several replicas or silos, each one records the turns it ran. Replay runs whole turns one after another, in the order they committed. A `reentrant` turn that read state before another turn changed it can therefore replay differently.

Replay any production or test trace offline through the verified Sans-I/O `OrgStepKernel` without touching LLMs, databases, or external APIs:

```bash
aorg replay examples/SimpleSupportDesk/langgraph/desk.orgir.json data/flight-replay.jsonl
```

Because both `.NET` and `Python` write the identical JSONL schema, a flight trace recorded in Python LangGraph replays directly through the `.NET` `aorg replay` CLI and vice versa.

### Counterfactual replay in Mission Control ("What if")

The **Evidence → What if** page in Mission Control turns the replay log into a counterfactual time machine. An operator picks a recorded request (correlation), forks the law, and sees the baseline and the candidate side by side for that request and for every other request in the recording:

1. **Pick a recorded request** from this host's `replay_log` (most recent first, searchable by correlation ID, message, or actor), or upload a replay JSONL trace. Uploaded traces are processed in memory for that comparison only and are not stored. `#whatif?correlation=TX-103` preselects a request, and the command palette offers *What if…* for any typed correlation ID.
2. **Fork the law.** Either *tune a rule* (sliders for every declared `tunable`, limited to the bounds the law was proven for) or *edit the law* (a highlighted editor prefilled with the active source). Optionally enter reviewer minutes per approval.
3. **Compare.** The host replays the trace twice through the real `OrgStepKernel`: once under the active law, once under the candidate. Each run uses its own in-memory state store.

The result answers *does the outcome or the action change for this request*, *how many recorded requests would be affected*, and *what it costs*. Each panel is labelled with the kind of evidence it shows:

| Label | Meaning |
|---|---|
| **Recorded input** | What the log contains: external ingress, recorded human responses, and how faithfully the baseline reproduces the recording. |
| **Replayed outcome** | Computed by the kernel from recorded inputs and recorded pre-commit effect results only. |
| **Estimate** | Spend and human workload derived from replayed call counts. Judge and agent prices are the mean cost reported by this host's own flights; tool prices come from declared `cost_usd`. Calls with no known price are counted, never guessed. |
| **Formal proof** | What is formally established. The comparison itself never proves anything. A tunable fork inside the declared bounds keeps the properties the active law was verified for (`tunable_envelope`), but that covers the declared properties only, not unchanged behaviour; the statement always repeats how many replayed requests changed. A source change needs `aorg verify`. The *Deploy:* chip is the `StateMigrator` upgrade classification (for example *Deploy: same bundle* for a tunable-only fork). It describes how the candidate deploys, not whether behaviour changes. |

Nothing is invented when the recording runs out. Every request gets one of these statuses:

- `replayed`: both sides are fully determined by the recording.
- `uncertain`: the candidate makes a new or different tool, judge, or extern request, sends an agent different input, or sends an approval request with different arguments. Recorded results and human decisions are reused only for identical requests.
- `incompatible`: the candidate cannot accept the recorded traffic, because of a missing actor or message, an ACL denial, or a type mismatch. The comparison also shows the `StateMigrator` upgrade classification and the static diagnostics.
- `incomplete_trace`: the baseline itself cannot be reproduced, for example because effect results are missing.

*Affected* counts replayed requests whose outcome or actions changed. Actions include pre-commit judge, tool and extern requests, even if their results were unused. A contract violation takes precedence over earlier outputs in the same request. *Could be affected* also includes uncertain, incompatible and incomplete requests.

**Safety.** Comparisons are read-only with respect to the running org. Nothing is dispatched: no tools, LLMs, judges, outboxes, or timers. Live state and the replay log are never written.

The endpoint enforces these limits:

| Area | Behavior |
|---|---|
| Replay log path | Comes from host bindings, never from a request, and is never returned. Only the last 32 MB of the log and the last 50,000 turns are read. |
| Candidate source | Must be self-contained. `import`, file-backed `domain … from`, `skill` blocks, and deeply nested input are rejected (HTTP 422, with diagnostics). |
| Request size | Uploaded traces are capped at 16 MB and candidate source at 512 KB. |
| Concurrency and time | At most two comparisons run at once, and each times out after 20 s (HTTP 504). |
| Authorization | `POST` uses the same same-origin and JSON checks as other Mission Control writes. Both verbs honor the host's read authorization. |
| Responses | Omit raw envelopes and recorded effect results. Treat reports as sensitive: they can include correlation IDs, actor keys, decision results, status values, and diagnostics. |

**Hosts.** The page is served by .NET hosts that embed Mission Control: `aorg viz` and `aorg-server` with the UI enabled. Both advertise the `counterfactual` discovery capability. Control planes, fleet gateways, and the Python visualizer do not, so the navigation entry is hidden there and a direct link explains why.

**API.** `GET /api/counterfactual` returns recording metadata, the active law (tunables with bounds, and the source when it is self-contained), up to 500 correlations, and limits. `POST /api/counterfactual` accepts this body:

```json
{ "correlationId": "TX-103", "candidateTunables": { "FraudRoute#0": 0.55 }, "minutesPerApproval": 10 }
```

Use `candidateSource` instead of, or in addition to, the tunables. Pass `trace` (JSONL text) to compare against an uploaded recording instead of the host log. The response is an `autoorg.counterfactual.v1` report. The same comparison is available in .NET through `AutoOrg.Verify.CounterfactualComparer.Compare(baseline, candidate, records, options)`.

**Limitations.**

- The replay log does not record which law produced it, so the active law is assumed to be the baseline.
- Agents are opaque, because their turns are not in the log: reusing a reply requires matching inputs, declarations, decisions (including delegated approver decisions) and tunable overrides.
- When the result of a turn, reply or approval is unknown, or the log doesn't show what caused a message, so is everything that could follow from it. The rest of that request is uncertain, and so are later requests that use the state of an actor it reaches after that. An actor that only an unrecorded message could reach isn't marked.
- Turns of stateless actors are replayed like those of other actors. A turn that was retried counts once. If its records differ, the request is `incomplete_trace`, because the log doesn't show which attempt took effect. A log from a version that didn't record these turns is `incomplete_trace` for the requests that used them.
- Ordering follows turn-completion order in the log.
- Turns that exist only under the candidate are executed (at most 2,000 per comparison) but have no recorded effect results. Any effect they need makes the request uncertain.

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
