---
title: No-Code Server (aorg-server)
description: Run any .aorg spec or sealed .orgir.json bundle in Appliance Mode without writing host code, with declarative HTTP/MCP/CLI tools, HTTP extern functions, live Visualizer UI, and Rendezvous or Microsoft Orleans horizontal scaling.
---

# No-code server (`aorg-server`)

`aorg-server` (`src/maf/AutoOrg.Server`) is a turnkey `.NET 10` server binary and chiseled container image that hosts any `.aorg` source file or sealed `.orgir.json` `OrgBundle` without writing C# or Python host code.

It bundles the `.aorg` compiler and verifier, `OrgFabricEngine`, Microsoft Orleans 10.4.2, `OrgClusterRouter`, declarative `http`/`mcp`/`cli` tools, HTTP `extern fn` dispatch, Postgres/Cosmos/Azure Storage/`git_memory_graph` persistence, OpenTelemetry OTLP export, HMAC ingress/egress, an Approval Inbox, and the live SVG Visualizer UI.

---

## 1. Quick start: local dev with live UI and hot reload

Point `aorg-server` at a `.aorg` file with `--ui` and `--watch`:

```bash
dotnet run --project src/maf/AutoOrg.Server -- \
  --spec examples/ExternContractGate/refund-calculator.aorg \
  --bindings aorg.dev.toml \
  --port 8080 \
  --ui \
  --watch
```

- On startup, `aorg-server` parses, statically analyzes, and BFS-verifies the `.aorg` spec.
- Editing the `.aorg` file triggers debounced re-verification and live hot-swap (`HotSwapBundle` for law-only changes or `UpgradeBundleAsync(MigrateInPlace)` for compatible schema migrations) without dropping in-memory or persisted actor state.
- Open `http://127.0.0.1:8080/ui` for the live SVG topology, SSE packet stream, quarantine curation buttons, and interactive Approval Inbox.

---

## 2. Production appliance mode (`--bundle`)

In production, deploy a sealed proof-carrying `.orgir.json` bundle built by `aorg build --backend tlc` in CI:

```bash
aorg-server \
  --mode appliance \
  --bundle /app/org.orgir.json \
  --bindings /app/aorg.prod.toml \
  --cluster rendezvous \
  --port 8080
```

- `--bundle` defaults to `--proof-policy strict-formal`, rejecting unverified or dev-only bundles at boot (pass `--proof-policy dev` only for staging/dev bundles).
- All CLI options also accept environment variables (`AORG_MODE`, `AORG_SPEC`, `AORG_BUNDLE`, `AORG_BINDINGS`, `AORG_CLUSTER`, `AORG_HOST`, `AORG_PORT`, `AORG_UI`, `AORG_WATCH`, `AORG_APPROVALS`, `POD_IP`, `POD_NAME`, `CLUSTER_HEADLESS_HOST`, `ORLEANS_STORAGE_CONN`, `ORLEANS_TABLE_URI`).

### Minimal container image

Build the multi-stage chiseled Linux image from the repository root:

```bash
docker build -f src/maf/AutoOrg.Server/Dockerfile -t aorg-server:latest .
```

---

## 3. Declarative TOML bindings (zero host code)

Bind tools, `extern fn`s, storage, ingress security, webhook egress, and human approval rules entirely in `aorg.<env>.toml`:

```toml
[actors]
backend = "postgres"
connection_string = "${POSTGRES_CONN}"

[memories.OrderLog]
backend = "postgres_log"
connection_string = "${POSTGRES_CONN}"

# Declarative HTTP tool (also supports backend = "mcp" and backend = "cli")
# Sends POST JSON with Idempotency-Key and X-AutoOrg-Correlation-Id headers
[tools.PayoutApi]
backend = "http"
url = "https://payments.internal/v1"
header.Authorization = "Bearer ${PAYMENTS_TOKEN}"
# Optional per-op path mapping (defaults to POST {url}/{opName}):
# map.pay = "/payouts/execute"

# Declarative Streamable HTTP MCP tool (supports custom auth headers, Mcp-Session-Id, and op->tool mapping)
# [tools.GitHubMcp]
# backend = "mcp"
# transport = "http"
# url = "https://mcp.internal/github"
# header.Authorization = "Bearer ${MCP_TOKEN}"
# map.open_pr = "create_pull_request"

# Declarative HTTP extern fn (returns JSON {"result": <scalar>}; .aorg ensures rollback still enforced!)
[externs.calc_discount]
backend = "http"
url = "https://pricing.internal/externs/calc_discount"
timeout_sec = 10

[server]
ingress_hmac_secret = "${INGRESS_HMAC_SECRET}"
egress_webhook_url = "https://webhooks.internal/autoorg-events"
egress_hmac_secret = "${EGRESS_HMAC_SECRET}"
approval_mode = "interactive"          # "interactive" | "auto" | "deferred" | "webhook"
approval_hmac_secret = "${APPROVAL_HMAC_SECRET}"
approval_role.FinanceLead = "*@finance.corp"
```

---

## 4. Clustering modes (`--cluster`)

| Mode | Flag | How it scales |
| :--- | :--- | :--- |
| **Single-node** | `--cluster none` (default) | Local `OrgFabricEngine` with `in_memory`, `json_dir`, or cloud DB stores |
| **Rendezvous cluster** | `--cluster rendezvous` | Kubernetes Headless Service DNS (`CLUSTER_HEADLESS_HOST`) + `OrgClusterRouter` (`POST /internal/deliver`) + Postgres `pg_advisory_lock` + 2-second autonomous stale-outbox reaper |
| **Microsoft Orleans** | `--cluster orleans` | Real Microsoft Orleans 10.4.2 silo mesh (`OrgActorGrain` + `"AutoOrgStore"` Azure Table persistence/clustering/reminders + `DeclarativeOrleansEffectHost`). Pass `--orleans-localhost` for single-node dev/test |

See [Deploying to Azure](/deploy-azure) for AKS deployment manifests, `topologySpreadConstraints`, and `ClusterMembershipOptions` details.

---

## 5. HTTP API surface

| Endpoint | Description |
| :--- | :--- |
| `GET /healthz` | Health, active org name/version, `contractSha256`, `lawSha256`, cluster mode, pod identity |
| `GET /ring` | Live Rendezvous or Orleans silo membership ring |
| `POST /v1/ingress/{target}/{msgType}` | Submit external message (`correlationId`, `sender`, `envelopeId`, `payload`). Checks `X-AutoOrg-Signature` HMAC-SHA256 when `[server].ingress_hmac_secret` is set; returns `422` on contract/ACL/`ensures` violation |
| `POST /internal/deliver` | Internal Rendezvous peer forwarding endpoint |
| `GET /v1/state` / `GET /v1/state/{actor}/{key}` | Inspect persisted actor state (loads fresh state on distributed stores or Orleans grains) |
| `GET /v1/memories/{storeName}` | Inspect canonical and quarantined staged entries |
| `POST /v1/memories/{storeName}/curate` | Promote or discard quarantined staged entries (`{ "action": "promote" \| "discard", "index": 0 }`) |
| `GET /v1/approvals/pending` | List parked interactive approval requests |
| `POST /v1/approvals/{requestId}/decide` | Approve or reject a parked request (verifies `SignedApprovalVerifier` HMAC + role principals when configured) |
| `GET /v1/flights` | Flight log of recent turns, tool calls, and decisions |
| `GET /ui` | Embedded live SVG Visualizer UI (when `--ui` is enabled) |
