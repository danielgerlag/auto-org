---
title: No-Code Server (aorg-server)
description: Run any .aorg spec or sealed .orgir.json bundle in Appliance Mode without writing host code, with declarative HTTP/MCP/CLI tools, HTTP extern functions, live Visualizer UI, and Rendezvous or Microsoft Orleans horizontal scaling.
---

# No-code server (`aorg-server`)

`aorg-server` (`src/maf/AutoOrg.Server`) is a turnkey `.NET 10` server binary and chiseled container image that hosts any `.aorg` source file or sealed `.orgir.json` `OrgBundle` without writing C# or Python host code.

It bundles the `.aorg` compiler and verifier, `OrgFabricEngine`, Microsoft Orleans 10.4.2, `OrgClusterRouter`, declarative `http`/`mcp`/`cli` tools, HTTP `extern fn` dispatch, Postgres/Cosmos/Azure Storage/`git_memory_graph` persistence, OpenTelemetry OTLP export, HMAC ingress/egress, an Approval Inbox, and the live SVG Visualizer UI.

---

## 1. Install `aorg-server` and run locally with live UI

**Option A: Prebuilt standalone binary (no `.NET SDK` required)**

Self-contained single-file `aorg-server` binaries for `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, and `win-x64` are published on [GitHub Releases](https://github.com/danielgerlag/auto-org/releases) with `SHA256SUMS.txt` (and as `binaries-<rid>` artifacts on every [CI run](https://github.com/danielgerlag/auto-org/actions/workflows/ci.yml)).

```bash
# macOS / Linux (set RID to osx-arm64, osx-x64, linux-x64, or linux-arm64)
VERSION="v0.1.0-preview.4"
RID="linux-x64"
mkdir -p ~/.local/bin
curl -fsSL "https://github.com/danielgerlag/auto-org/releases/download/${VERSION}/aorg-server-${RID}.tar.gz" \
  | tar -xz -C ~/.local/bin
chmod +x ~/.local/bin/aorg-server
# macOS only (if Gatekeeper blocks the unsigned binary):
# xattr -d com.apple.quarantine ~/.local/bin/aorg-server
```

```powershell
# Windows (PowerShell, win-x64)
$Version = "v0.1.0-preview.4"
New-Item -ItemType Directory -Force "$HOME\.local\bin" | Out-Null
Invoke-WebRequest "https://github.com/danielgerlag/auto-org/releases/download/$Version/aorg-server-win-x64.zip" -OutFile aorg-server.zip
Expand-Archive aorg-server.zip -DestinationPath "$HOME\.local\bin" -Force
```

**Option B: `.NET 10` global tool (NuGet.org or local clone)**

```bash
# From NuGet.org
dotnet tool install -g AutoOrg.Server --prerelease

# Or install directly from a local clone of this repo
dotnet pack src/maf/AutoOrg.Server/AutoOrg.Server.csproj -c Release -o /tmp/aorg-nupkg
dotnet tool install -g --add-source /tmp/aorg-nupkg AutoOrg.Server --prerelease
```

*(Prefer not to install globally? Replace `aorg-server` in any command below with `dotnet run --project src/maf/AutoOrg.Server --`.)*

To check for or install newer releases later, run `aorg-server upgrade --check` or `aorg-server upgrade` (verifies `SHA256SUMS.txt` before atomically swapping standalone binaries, or runs `dotnet tool update -g AutoOrg.Server` for `.NET` global tools).

Run any offline learning-curve spec right away with `--ui` and `--watch` (add `--mock-tools` for specs that declare `tool` or `extern fn` without external bindings):

```bash
# Level 01: pure decision table + actor (zero config)
aorg-server --spec examples/learning-curve/01-hello-actor.aorg --port 8080 --ui --watch

# Level 02: interactive FinanceLead human gate + irreversible payout outbox
aorg-server --spec examples/learning-curve/02-human-gate.aorg --mock-tools --port 8080 --ui --watch

# Level 05: parallel fan-out (stash_until) + extern fn ensures
aorg-server --spec examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools --port 8080 --ui --watch
```

- On startup, `aorg-server` parses, statically analyzes, and BFS-verifies the `.aorg` spec.
- Editing the `.aorg` file triggers debounced re-verification and live hot-swap (`HotSwapBundle` for law-only changes or `UpgradeBundleAsync(MigrateInPlace)` for compatible schema migrations) without dropping in-memory or persisted actor state.
- Open `http://127.0.0.1:8080/ui` for the live SVG topology, SSE packet stream, quarantine curation buttons, and interactive Approval Inbox.
- The public port and the admin port listen on `127.0.0.1` unless you set `--host` or `AORG_HOST`. A plain local run can decide an approval with no credential. A container, a cluster, or any other machine that must connect sets `AORG_HOST=0.0.0.0` (or `--host 0.0.0.0`). Both ports use that one address.

### Running repository examples vanilla (no host code, no `--mock-tools`)

Five examples in `examples/` declare no custom C#/Python host code and wire all models, judges, threads, memory backends, and MCP tools declaratively, so they run directly in vanilla `aorg-server` without `--mock-tools`:

```bash
# 1. Level 01 (offline, zero config — pure actor + decision table)
aorg-server --spec examples/learning-curve/01-hello-actor.aorg --port 8080 --ui --watch

# 2. RememberingChatBot (needs FOUNDRY_ENDPOINT — KV + vector memory, threads, System-1 judge)
aorg-server \
  --spec examples/RememberingChatBot/chatbot.aorg \
  --bindings examples/RememberingChatBot/bindings/aorg.dev.toml \
  --port 8080 --ui --watch

# 3. MemoryCompartments (needs FOUNDRY_ENDPOINT — 7 concrete memory backends; starts from existing data/)
aorg-server \
  --spec examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml \
  --port 8080 --ui --watch

# 4. GitKnowledgeDesk (needs FOUNDRY_ENDPOINT, MEMORY_GRAPH_REMOTE, GITHUB_TOKEN)
aorg-server \
  --spec examples/GitKnowledgeDesk/knowledge-desk.aorg \
  --bindings examples/GitKnowledgeDesk/bindings/aorg.dev.toml \
  --port 8080 --ui --watch

# 5. LiveTreasuryBank (needs FOUNDRY_ENDPOINT + standalone web app running on :3000 via `python3 examples/LiveTreasuryBank/app/server.py`)
aorg-server \
  --spec examples/LiveTreasuryBank/treasury.aorg \
  --bindings examples/LiveTreasuryBank/bindings/aorg.dev.toml \
  --port 8080 --ui --watch
```

Send an ingress message with `curl` (or use `http://127.0.0.1:8080/docs`):

```bash
# Level 01
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/ExpenseActor/ExpenseClaim \
  -H "Content-Type: application/json" -H "X-Sender: Employee" \
  -d '{"correlationId":"CLAIM-1","payload":{"claim_id":"CLAIM-1","amount_usd":25}}'

# RememberingChatBot
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/ChatGateActor/UserMessage \
  -H "Content-Type: application/json" -H "X-Sender: User" \
  -d '{"correlationId":"S1-T1","payload":{"turn_id":"S1-T1","session_id":"S1","text":"Hi! My name is Maya and I build Rust systems."}}'

# MemoryCompartments
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentGateActor/AlertEvent \
  -H "Content-Type: application/json" -H "X-Sender: Monitoring" \
  -d '{"correlationId":"INC-901","payload":{"alert_id":"INC-901","service":"auth-gateway","summary":"Spike in 401 credential failures on /v1/token"}}'

# GitKnowledgeDesk
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/ResearcherAgent/ResearchQuestion \
  -H "Content-Type: application/json" -H "X-Sender: User" \
  -d '{"correlationId":"REQ-1","payload":{"req_id":"REQ-1","question":"What are our outbox rules for irreversible tools?"}}'
```

All other examples (`SimpleSupportDesk`, `MiniSoftwareFactory`, `GitHubSoftwareFactory`, `MicroSaaSCompany`, `SalesOrg`, `SocialGraph`, `ExternContractGate`, `SelfTuningFraudDesk`, `TutorialVideoStudio`, `EnterpriseOrderFlow`, and `learning-curve/02..06`) declare `tool` or `extern fn` handlers implemented in C#/Python. Pass `--mock-tools` to run them in vanilla `aorg-server` with stubbed tools/externs, or bind those tools/externs declaratively in TOML (section 3).

---

## 2. Production appliance mode (`--bundle`)

In production, deploy a sealed proof-carrying `.orgir.json` bundle built by `aorg build` in CI, signed with a key whose public half the server trusts:

```bash
aorg build org.aorg -o org.orgir.json --sign-key ci/aorg-proof.key.pem --strict   # in CI

aorg-server \
  --mode appliance \
  --bundle /app/org.orgir.json \
  --bindings /app/aorg.prod.toml \
  --trusted-key /app/keys/aorg-proof.pub.pem \
  --cluster rendezvous \
  --cluster-secret "$AORG_CLUSTER_SECRET" \
  --host 0.0.0.0 \
  --port 8080
```

- `--bundle` defaults to `--proof-policy strict-formal`, rejecting unverified or dev-only bundles at boot (pass `--proof-policy dev` only for staging/dev bundles). The unsigned `tier` field is never trusted. Strict policy accepts a bundle when its [proof certificate](./verification.md#proof-carrying-bundles-certificates-and-trust) is signed by a `--trusted-key` (repeatable, or `AORG_PROOF_TRUSTED_KEYS`). It also accepts a bundle when the server re-runs the exhaustive BFS model checker on load and gets a `strict_formal` result. That re-verification is on by default. Disable it with `--no-proof-reverify` (or `AORG_PROOF_REVERIFY=false`) to require signatures.
- All CLI options also accept environment variables (`AORG_MODE`, `AORG_SPEC`, `AORG_BUNDLE`, `AORG_BINDINGS`, `AORG_PROOF_POLICY`, `AORG_CLUSTER`, `AORG_CLUSTER_SECRET`, `AORG_HOST`, `AORG_PORT`, `AORG_ADMIN_PORT`, `AORG_UI`, `AORG_WATCH`, `AORG_MOCK_TOOLS`, `AORG_APPROVALS`, `AORG_ORLEANS_LOCALHOST`, `AORG_SSE_HEARTBEAT_SEC`, `AORG_HEALTHCHECK_URL`, `POD_IP`, `POD_NAME`, `CLUSTER_HEADLESS_HOST`, `ECS_CONTAINER_METADATA_URI_V4`, `ORLEANS_PROVIDER`, `ORLEANS_STORAGE_CONN`, `ORLEANS_TABLE_URI`, `ORLEANS_SILO_PORT`, `ORLEANS_GATEWAY_PORT`).
- Startup logs the advertised cluster address and where it came from: `--pod-ip`, then `POD_IP`, then the ECS container metadata endpoint `ECS_CONTAINER_METADATA_URI_V4` (`Networks[0].IPv4Addresses[0]`), then the first routable IPv4 on the host. The last resort is `127.0.0.1`. Set `--pod-ip` or `POD_IP` when the automatic choice is not the address peers should dial.

### Minimal container image

Build the multi-stage chiseled Linux image from the repository root:

```bash
docker build -f src/maf/AutoOrg.Server/Dockerfile -t aorg-server:latest .
```

The image is chiseled: it has no shell and no `curl`. Container health checks use the server itself:

```bash
aorg-server --healthcheck          # GET http://127.0.0.1:$AORG_PORT/healthz, exit 0 on 2xx
dotnet aorg-server.dll --healthcheck --port 8080
```

The Dockerfile `HEALTHCHECK` runs that command, so Compose uses it unless a service overrides `healthcheck`. Override the URL with `AORG_HEALTHCHECK_URL` when `/healthz` is not on `127.0.0.1:$AORG_PORT`.

`GET /api/stream` writes an SSE comment (`: ping`) every `AORG_SSE_HEARTBEAT_SEC` seconds (default 15, `0` disables, or `--sse-heartbeat-sec`). That keeps idle streams alive through load balancers whose idle timeout is about 60 seconds.

---

## 3. Declarative TOML bindings (zero host code)

Bind tools, `extern fn`s, storage, ingress security, webhook egress, and human approval rules entirely in `aorg.<env>.toml`. Model and judge providers are the same file: `[foundry]`, `[bedrock]`, `[openrouter]`, or `[vertex]` plus `provider` on each tier. A Bedrock-only appliance needs the task role described in [Amazon Bedrock](/bedrock) and does not need `FOUNDRY_ENDPOINT`:

```toml
[actors]
backend = "postgres"
# Prefer separate fields when the password may contain ';' or '='.
# NpgsqlConnectionStringBuilder quotes them. A full connection_string still works.
host = "${PG_HOST}"
port = 5432
database = "${PG_DATABASE}"
username = "${PG_USER}"
password = "${PG_PASSWORD}"
# password_file = "/var/run/secrets/db/password"   # re-read for new connections
# password_refresh_sec = 60
ssl_mode = "Require"
trust_server_certificate = true
# connection_string = "${POSTGRES_CONN}"          # alternative: one Npgsql/libpq string or URI

[memories.OrderLog]
backend = "postgres_log"
host = "${PG_HOST}"
database = "${PG_DATABASE}"
username = "${PG_USER}"
password = "${PG_PASSWORD}"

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
# 1. Data-plane ingress HMAC. Every signed request needs X-AutoOrg-Timestamp and the
#    canonical signature described in "Ingress request signing" (section 5).
ingress_hmac_secret = "${INGRESS_HMAC_SECRET}"
ingress_max_skew_sec = 300             # replay window for X-AutoOrg-Timestamp

# 2. Signed webhook egress
egress_webhook_url = "https://webhooks.internal/autoorg-events"
egress_hmac_secret = "${EGRESS_HMAC_SECRET}"

# 3. Read/admin endpoint auth (Bearer API key and/or Microsoft Entra ID OIDC JWT)
#    Any verified JWT can read. Admin writes (deploy/upgrade/pause/resume/delete, memory
#    curation, visualizer writes) need admin_api_key or a JWT whose roles include admin_role.
admin_api_key = "${ADMIN_API_KEY}"
admin_role = "aorg-admin"              # default
oidc_authority = "https://login.microsoftonline.com/${AZURE_TENANT_ID}/v2.0"
oidc_audience = "api://${AUTOORG_APP_ID}"
# Or for self-hosted HS256 JWTs:
# jwt_hmac_secret = "${JWT_HMAC_SECRET}"
# jwt_issuer = "https://idp.internal"
# jwt_audience = "api://aorg-server"

# 4. Human approval decisions
#    approval_hmac_secret verifies signatureHex on decide and on the webhook callback.
#    oidc_authority / jwt_hmac_secret verifies a bearer token for the gate's role.
#    When none of those is set, decide is open only if every listener is bound to localhost.
approval_mode = "deferred"             # "interactive" | "auto" | "deferred" | "webhook"
approval_hmac_secret = "${APPROVAL_HMAC_SECRET}"
approval_role.FinanceLead = "*@finance.corp"
```

---

## 4. Clustering modes (`--cluster`)

| Mode | Flag | How it scales |
| :--- | :--- | :--- |
| **Single-node** | `--cluster none` (default) | Local `OrgFabricEngine` with `in_memory`, `json_dir`, or cloud DB stores |
| **Rendezvous cluster** | `--cluster rendezvous` | Kubernetes Headless Service DNS (`CLUSTER_HEADLESS_HOST`) + `OrgClusterRouter` (`POST /internal/deliver`) + Postgres `pg_advisory_lock` + 2-second autonomous stale-outbox reaper |
| **Microsoft Orleans** | `--cluster orleans` | Real Microsoft Orleans 10.4.2 silo mesh (`OrgActorGrain` + `"AutoOrgStore"` Azure Table, PostgreSQL, or Redis persistence/clustering/reminders + `DeclarativeOrleansEffectHost`). Pass `--orleans-localhost` for single-node dev/test |

### Orleans storage providers

Select one backend for membership, grain state, and durable reminders with
`--orleans-provider azure|postgres|redis|memory` or `ORLEANS_PROVIDER`.
Set `ORLEANS_STORAGE_CONN` to that provider's connection string.
Azure also supports `ORLEANS_TABLE_URI` with `DefaultAzureCredential`.

Silos listen on port 11111 for silo-to-silo traffic and 30000 for the gateway. Change them with
`--orleans-silo-port` and `--orleans-gateway-port` (or `ORLEANS_SILO_PORT` and `ORLEANS_GATEWAY_PORT`).
Every silo in a cluster must use the same ports.

```bash
ORLEANS_STORAGE_CONN='Host=localhost;Port=5432;Database=orleans;Username=aorg;Password=...' \
  aorg-server --bundle org.orgir.json --cluster orleans --orleans-provider postgres

ORLEANS_STORAGE_CONN='localhost:6379,password=...,ssl=false' \
  aorg-server --bundle org.orgir.json --cluster orleans --orleans-provider redis
```

For PostgreSQL, create a database and apply these upstream scripts **once, in order**,
from the [Orleans v10.4.2 release](https://github.com/dotnet/orleans/tree/v10.4.2/src/AdoNet):
`Shared/PostgreSQL-Main.sql`, `Orleans.Clustering.AdoNet/PostgreSQL-Clustering.sql`,
`Orleans.Persistence.AdoNet/PostgreSQL-Persistence.sql`, and
`Orleans.Reminders.AdoNet/PostgreSQL-Reminders.sql`.
The server does not create or migrate these schemas automatically.
Keep the schema/migrations aligned with the server's Orleans package version.

Redis requires no schema initialization. For durable use, enable persistence
(for example AOF), configure backups/HA and `maxmemory-policy noeviction`,
and use authenticated TLS connections in production. Redis durability depends on
the Redis deployment's persistence and replication settings.

Existing deployments are unchanged: without an explicit provider, Azure credentials
select Azure Tables; with neither connection setting, the server uses local,
in-memory storage and reminders. `memory` and `--orleans-localhost` are non-durable
development modes. Combining `--orleans-localhost` with an explicit durable provider,
or selecting a durable provider without its required connection settings, fails at startup.
All silos must use the same provider, database, and org identity. Changing providers
does not migrate existing state or reminders.

Run `bash scripts/verify_orleans.sh` to provision disposable PostgreSQL and Redis,
initialize the pinned PostgreSQL schemas, and exercise two-silo HTTP routing,
state recovery and deduplication after full cluster restart, and automatic durable
reminder delivery. Requires Docker (or a compatible CLI), curl, and the .NET 10 SDK.

> **Outbox delivery leases:** A committed turn's pending outbox batch is delivered by one replica at a time. The deliverer leases the batch (`autoorg_outbox_claims` with the postgres actor backend; an ETag-conditional claim item/entity beside the actor record with the `cosmos` and `azure_table` backends; process-local for `in_memory` and `json_dir`), renews the lease every 10 seconds while agent runs or approval waits are in flight, and re-reads the batch before flushing so an acknowledged batch is never replayed. The stale-outbox reaper only redelivers a batch whose lease has expired (30 seconds after its holder stopped renewing). Agent `emit_*` envelope ids derive from the inbound envelope id and the emission ordinal, so a redelivered agent activation's messages are deduplicated by the receiving actors.

> **Approvals in multi-node clusters:** Use `--approvals deferred` (or `webhook`) when running multiple replicas. In-process `interactive` mode holds an awaiting HTTP call in one pod's memory. `deferred` commits the actor (so fields such as `pending_amount` stay set) and records the gate in the approval inbox. `GET /v1/approvals/pending` lists those gates. `POST /v1/approvals/{requestId}/decide` submits `ApprovalGranted` inside the process, which rendezvous still routes to the owner. The caller presents an approval HMAC signature (`signatureHex` with `approval_hmac_secret`), a verified JWT for the gate's role, or `admin_api_key` when neither a signing secret nor a JWT issuer is configured. With none of those set, decide is accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`. Any listener on `0.0.0.0`, `::`, or another address returns 401 and leaves the gate parked. The check uses the configured bind address, on the public port and the admin port, in appliance mode and in `--mode api`. A deferred request id is a pure function of the parked gate, and of `admin_api_key` or `approval_hmac_secret` when one of those is set, so replicas that share the secret compute the same id and a retried decision submits the same `ApprovalGranted` envelope. `ApprovalGranted` is rejected on `/v1/ingress`. With `[actors] backend = "postgres"` the inbox is the shared `autoorg_pending_approvals` table, so any replica can list and decide. `json_dir` keeps a `pending-approvals.json` file beside the actor state. Other actor backends keep the inbox in the process; use postgres when more than one replica must see the same parked gates.

### Kubernetes 3-node Appliance Deployment (Rendezvous or Orleans)

```yaml
apiVersion: v1
kind: Service
metadata:
  name: myorg-headless
spec:
  clusterIP: None
  publishNotReadyAddresses: false
  selector:
    app: myorg
  ports:
    - port: 8080
      targetPort: 8080
---
apiVersion: v1
kind: Service
metadata:
  name: myorg-lb
spec:
  type: LoadBalancer
  selector:
    app: myorg
  ports:
    - port: 80
      targetPort: 8080
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: myorg
spec:
  replicas: 3
  selector:
    matchLabels:
      app: myorg
  template:
    metadata:
      labels:
        app: myorg
    spec:
      terminationGracePeriodSeconds: 30
      topologySpreadConstraints:
        - maxSkew: 1
          topologyKey: kubernetes.io/hostname
          whenUnsatisfiable: ScheduleAnyway
          labelSelector:
            matchLabels:
              app: myorg
      containers:
        - name: aorg-server
          image: myacr.azurecr.io/aorg-server:latest
          ports:
            - containerPort: 8080
            - containerPort: 11111   # Orleans silo-to-silo (when AORG_CLUSTER=orleans)
            - containerPort: 30000   # Orleans gateway (when AORG_CLUSTER=orleans)
          env:
            - name: AORG_HOST
              value: 0.0.0.0
            - name: AORG_BUNDLE
              value: /app/org.orgir.json
            - name: AORG_BINDINGS
              value: /app/aorg.prod.toml
            - name: AORG_CLUSTER
              value: rendezvous      # or "orleans" (add ORLEANS_STORAGE_CONN or ORLEANS_TABLE_URI)
            - name: AORG_CLUSTER_SECRET    # required by rendezvous on a non-loopback bind
              valueFrom: { secretKeyRef: { name: myorg-secrets, key: AORG_CLUSTER_SECRET } }
            - name: AORG_APPROVALS
              value: deferred
            - name: CLUSTER_HEADLESS_HOST
              value: myorg-headless.default.svc.cluster.local
            - name: POD_IP
              valueFrom: { fieldRef: { fieldPath: status.podIP } }
            - name: POD_NAME
              valueFrom: { fieldRef: { fieldPath: metadata.name } }
            - name: AORG_SSE_HEARTBEAT_SEC
              value: "15"
            - name: POSTGRES_CONN
              valueFrom: { secretKeyRef: { name: myorg-secrets, key: POSTGRES_CONN } }
          readinessProbe:
            httpGet: { path: /healthz, port: 8080 }
            initialDelaySeconds: 3
            periodSeconds: 3
          # Chiseled image: no shell or curl. Probe from inside the container with the server binary.
          livenessProbe:
            exec:
              command: ["dotnet", "aorg-server.dll", "--healthcheck", "--port", "8080"]
            initialDelaySeconds: 15
            periodSeconds: 20
            timeoutSeconds: 5
```

See [Deploying to Azure](/deploy-azure) for AKS setup, Entra ID RBAC, and `ClusterMembershipOptions`, [Deploying to AWS](/deploy-aws) for ECS Fargate, RDS PostgreSQL, and the single-EC2 quick start, [Deploying to Google Cloud](/deploy-gcp) for Cloud Run, Cloud SQL, and an Orleans silo mesh on Compute Engine, and [Deploying to Kubernetes](/deploy-kubernetes) for the Helm chart and `aorg deploy kubernetes` on any cluster.

---

## 5. HTTP API surface & OpenAPI 3.1

Every `aorg-server` instance serves a live, **spec-aware OpenAPI 3.1.0** document at **`GET /openapi.json`** and an interactive API reference at **`GET /docs`** (admin-port only when `--admin-port` is configured; gated by `admin_api_key` or OIDC JWT when read auth is enabled). In addition to the platform endpoints below, `/openapi.json` dynamically generates typed JSON Schemas (`Msg_<Name>`, `IngressEnvelope_<Name>`) and typed `POST /v1/ingress/{Target}/{MsgType}` routes for every `msg` declared in the active `.aorg` spec, updating automatically after `--watch` hot-reloads.

| Endpoint | Description |
| :--- | :--- |
| `GET /openapi.json` | Spec-aware OpenAPI 3.1.0 JSON (platform endpoints + typed schemas for every `.aorg` `msg`) |
| `GET /docs` | Interactive API reference UI backed by `/openapi.json` (includes offline fallback renderer) |
| `GET /healthz` | Health, active org name/version, `contractSha256`, `lawSha256`, cluster mode, pod identity |
| `GET /ring` | Live Rendezvous or Orleans silo membership ring |
| `POST /v1/ingress/{target}/{msgType}` (alias: `/ingress/{target}/{msgType}`) | Submit an external message envelope (`correlationId`, `sender`, `envelopeId`, `payload`). Accepts `X-Sender`, `X-Correlation-Id`, and `X-Idempotency-Key`/`Idempotency-Key` header fallbacks. Enforces 1 MiB body cap (`413`), `X-AutoOrg-Signature` HMAC (`401`), anti-spoofing (`403`), and contract/ACL/`ensures` (`422`) |
| `POST /internal/deliver` | Internal Rendezvous peer forwarding endpoint (mounted only when `--cluster rendezvous`; authenticated via `X-AutoOrg-Cluster-Secret`). `--cluster rendezvous` refuses to start without `--cluster-secret` / `AORG_CLUSTER_SECRET` unless the server is bound to `127.0.0.1`, `::1`, or `localhost` |
| `GET /v1/state` / `GET /v1/state/{actor}/{key}` | Inspect persisted actor state (loads fresh state on distributed stores or Orleans grains) |
| `GET /v1/memories/{storeName}` | Inspect canonical and quarantined staged entries |
| `POST /v1/memories/{storeName}/curate` | Promote or discard quarantined staged entries (`{ "action": "promote" \| "discard", "index": 0 }`). Requires the admin credential (see the security matrix) |
| `GET /v1/approvals/pending` | List parked `interactive`, `webhook`, or `deferred` approval requests |
| `POST /v1/approvals/{requestId}/decide` | Approve or reject a parked request. Requires `signatureHex` when `approval_hmac_secret` is set, a verified JWT for the gate's role when an OIDC issuer or `jwt_hmac_secret` is set, or `admin_api_key` when neither is set. With none of those configured, the call is accepted only when every listener is bound to localhost; otherwise it returns 401. `deferred` decide submits `ApprovalGranted` to the actor. |
| `POST /v1/approvals/callback` | Webhook approval callback. Requires a valid approval HMAC signature in the body. |
| `GET /v1/flights` | Flight log of recent turns, tool calls, and decisions |
| `GET /ui` | Embedded live SVG Visualizer UI (when `--ui` is enabled) |

### Ingress request signing

When `[server] ingress_hmac_secret` is set, every ingress request (`/v1/ingress/...`, `/ingress/...`, `/v1/orgs/{orgId}/ingress/...`) must carry `X-AutoOrg-Timestamp` and `X-AutoOrg-Signature`. A body-only signature or a request without a timestamp returns 401. The .NET runtime is the reference for this format, and the Python runtime uses the same bytes.

```
timestamp = Unix epoch seconds, decimal ASCII (X-AutoOrg-Timestamp); |now - timestamp| <= ingress_max_skew_sec (default 300)
LP(f1..fn) = join(";", for each f: "<UTF-8 byte length of f>:<f>")
canonical  = UTF8( LP(METHOD, path, sender, correlationId, idempotencyKey, timestamp) + "\n" ) || rawBody
X-AutoOrg-Signature = "sha256=" + lowercase_hex( HMAC-SHA256( UTF8(ingress_hmac_secret), canonical ) )
```

| Field | Value |
| :--- | :--- |
| `METHOD` | HTTP method in upper case (`POST`) |
| `path` | Request path as received, without scheme, host, or query string (`/v1/ingress/ExpenseActor/ClaimSubmitted`) |
| `sender` | Body `sender`, else the `X-Sender` header, else `External` |
| `correlationId` | Body `correlationId`, else the `X-Correlation-Id` header, else empty |
| `idempotencyKey` | Body `envelopeId`, else `X-Idempotency-Key`, else `Idempotency-Key`, else empty |
| `timestamp` | The exact `X-AutoOrg-Timestamp` header value |
| `rawBody` | The exact request body bytes |

Example: `POST /v1/ingress/Gate/Claim`, sender `Employee`, correlation `corr-1`, idempotency key `idem1`, timestamp `1700000000`, body `{"x":1}` signs the bytes `4:POST;22:/v1/ingress/Gate/Claim;8:Employee;6:corr-1;5:idem1;10:1700000000` + newline + `{"x":1}`. `ingress_require_timestamp` is accepted for compatibility and no longer changes anything, because the timestamp is always required.

### Request & response examples

**Submit an external ingress message (`POST /v1/ingress/{target}/{msgType}`):**

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/ExpenseActor/ClaimSubmitted \
  -H "Content-Type: application/json" \
  -H "X-Sender: Employee" \
  -H "X-Idempotency-Key: claim-42-attempt-1" \
  -d '{
    "correlationId": "CLAIM-42",
    "payload": { "claim_id": "CLAIM-42", "amount_usd": 300 }
  }'
```

```json
{
  "ok": true,
  "correlationId": "CLAIM-42",
  "envelopeId": "claim-42-attempt-1",
  "ingressPod": "127.0.0.1",
  "externalOutputs": [
    { "sender": "ExpenseActor", "msgType": "ClaimDecided", "payload": { "claim_id": "CLAIM-42", "approved": true } }
  ]
}
```

- **Status codes:** `200` accepted; `400` malformed JSON; `401` invalid/missing HMAC signature or stale `X-AutoOrg-Timestamp`; `403` spoofed internal actor/agent/role/`__timer__`/`__reminder__` sender or forbidden `ApprovalGranted`; `413` request body > 1 MiB; `422` schema/ACL/`ensures` violation; `503` org paused (`--mode api`).
- **Egress webhooks (`[server].egress_webhook_url`):** Dispatched post-commit as canonical snake_case JSON (`{ "org", "correlation_id", "sender", "msg_type", "payload", "timestamp" }`) with `X-AutoOrg-Signature: sha256=<hex>` when `egress_hmac_secret` is set and up to 3 exponential-backoff retries (shared by both Fabric and Orleans modes).

**Decide a parked human approval (`POST /v1/approvals/{requestId}/decide`):**

With an OIDC issuer or `jwt_hmac_secret` configured, send a bearer token for the gate's role:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/approvals/req_123/decide \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ENTRA_JWT" \
  -d '{ "approved": true, "reason": "Verified receipt" }'
# -> { "resolved": true }
```

With only `admin_api_key` configured (no `approval_hmac_secret` and no JWT issuer), send that key. `X-AutoOrg-Api-Key` and the `aorg_admin_session` cookie from `POST /ui/login` are equivalent:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/approvals/req_123/decide \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ADMIN_API_KEY" \
  -d '{ "approved": true, "reason": "Verified receipt" }'
# -> { "resolved": true }
```

With `approval_hmac_secret` configured, the body includes `principal` and `signatureHex` from `SignedApprovalVerifier`. A missing or invalid signature returns 403.

Sign decisions for one gate. Add `expiresAt` (Unix seconds) to the body and sign with `SignedApprovalVerifier.SignGate`, which covers the length-prefixed tuple `("autoorg.approval.v2", org, correlationId, actorName, actorKey, roleName, boundHash, requestId, principal, approved, expiresAt)`. `requestId` and `actorKey` come from the pending listing; a callback that names its gate also sends them in the body. Such a signature answers that gate only and is refused after `expiresAt`. A body without `expiresAt` is checked against the legacy tuple `(org, correlationId, actorName, roleName, boundHash, principal, approved)`. Every resolved decision's signature is recorded until its `expiresAt` (30 days for legacy decisions), and reusing it returns 409, so a captured legacy signature cannot approve a later gate with the same tuple. The decide, callback, and Live Visualizer `POST /api/approvals/{requestId}/resolve` endpoints share this check; the gate addressed in the URL supplies `requestId` and `actorKey`, so a signature for one gate cannot resolve another. With `[actors] backend = "postgres"` the record is the shared `autoorg_consumed_approvals` table, so replay protection survives restarts and spans replicas. Other actor backends keep it in process memory: a restart forgets used signatures, and each replica tracks its own. Prefer `expiresAt` signatures with short expiries there. Webhook mode lists each gate under its own `requestId`; a callback that only names a `correlationId` resolves when exactly one pending gate in it matches the decision and returns 409 when several do.

`--cluster orleans` serves the same `GET /v1/approvals/pending` and `POST /v1/approvals/{requestId}/decide` with the same credential rules. A grain's `request_approval` parks the gate in a cluster-wide inbox grain (stored in the Orleans `AutoOrgStore` provider), and an approved decision delivers `ApprovalGranted` to the gated actor grain. `--approvals auto` approves each gate as soon as it is parked; `webhook` is rejected at startup when the spec has approval gates.

**Curate quarantined memory proposals (`POST /v1/memories/{storeName}/curate`):**

```bash
curl -sS -X POST http://127.0.0.1:8081/v1/memories/FaqLessons/curate \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ADMIN_TOKEN" \
  -d '{ "action": "promote", "index": 0 }'
# -> { "ok": true, "storeName": "FaqLessons", "action": "promote", "promoted": 1 }
```

---

## 6. Securing network endpoints in production

`aorg-server` supports defense-in-depth across four layers: port isolation, cryptographic ingress signing, Bearer/OIDC authentication, and Kubernetes network policies.

### Endpoint security matrix

| Endpoint group | Port (when `--admin-port` set) | Auth enforced by `aorg-server` |
| :--- | :--- | :--- |
| `GET /healthz` | Public (`:8080`) & Admin (`:8081`) | None (K8s readiness/liveness probe; returns non-PII org/hash metadata only) |
| `POST /v1/ingress/{target}/{msgType}` | Public (`:8080`) | Timestamped `X-AutoOrg-Signature` HMAC-SHA256 (`ingress_hmac_secret`) over method, path, sender, correlation id, idempotency key, timestamp, and body, with `ingress_max_skew_sec` (default 300s) against replay (see "Ingress request signing") + 1 MiB body limit (`413`) + internal principal/`__timer__`/`__reminder__`/`ApprovalGranted` anti-spoofing (`403`) |
| `POST /v1/approvals/{id}/decide` | Public (`:8080`) and Admin | `signatureHex` HMAC when `approval_hmac_secret` is set. Otherwise a verified OIDC/JWT (`roles` claim, or `preferred_username`/`upn`/`email` matching `approval_role.<Role>`) when an issuer or `jwt_hmac_secret` is set. When neither is set, `admin_api_key` (`Authorization: Bearer`, `X-AutoOrg-Api-Key`, or the `aorg_admin_session` cookie). With none of those configured, accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`. A bind of `0.0.0.0`, `::`, or any other address returns 401 naming `admin_api_key`, `approval_hmac_secret`, an OIDC/JWT issuer, or a localhost bind. The same handler serves both ports |
| `POST /v1/approvals/callback` | Public (`:8080`) and Admin | Approval HMAC signature over the decision body. Used by `--approvals webhook` |
| `POST /internal/deliver` | Admin (`:8081`) only | Mounted only with `--cluster rendezvous`; constant-time `X-AutoOrg-Cluster-Secret` (`--cluster-secret` / `AORG_CLUSTER_SECRET`, decoupled from `ingress_hmac_secret`). The server refuses to start rendezvous mode without the secret unless it is bound to loopback. Peers that hold the secret are trusted to forward envelopes from any sender, including actor-to-actor messages and `ApprovalGranted` |
| `GET /openapi.json`, `GET /docs`, `GET /v1/orgs/{orgId}/openapi.json`, `GET /v1/orgs/{orgId}/docs`, `GET /v1/state*`, `GET /v1/memories/*`, `GET /v1/flights`, `GET /v1/approvals/pending`, `GET /ring`, `GET /ui`, `/ui/login`, `/api/bootstrap`, `/api/stream` | Admin (`:8081`) when `--admin-port` is set; otherwise the public port (401, not 404) | `admin_api_key` (`Authorization: Bearer <key>`, `X-AutoOrg-Api-Key`, or the cookie from `POST /ui/login`) **or** verified OIDC/JWT Bearer token |
| `POST /api/approvals/{requestId}/resolve` | Admin (`:8081`) when `--admin-port` is set; otherwise the public port | Visualizer decision for in-process `interactive` gates. Requires the admin write credential below, then the same credential rule as `decide`. Deferred inbox gates are completed with `POST /v1/approvals/{id}/decide` |
| `POST /v1/memories/{name}/curate`, `/api/dispatch`, `/api/memory/{name}/curate`, `/api/approvals/mode` | Admin (`:8081`) only | Admin write credential: `admin_api_key` (`Authorization: Bearer`, `X-AutoOrg-Api-Key`, or the `aorg_admin_session` cookie) **or** a verified JWT whose `roles`/`role` claim contains `admin_role` (default `aorg-admin`). The ingress HMAC is not accepted. With no admin key and no JWT issuer, writes are accepted only when every listener is bound to loopback. `/api/dispatch` applies the same anti-spoofing as ingress (`403` for internal roles/actors/agents, `__timer__`/`__reminder__`, and `ApprovalGranted`) |

All visualizer `POST /api/*` endpoints also require `Content-Type: application/json` (`415` otherwise) and refuse cross-origin browser requests (`403` when `Origin` does not match the request host or `X-Forwarded-Host`, or `Sec-Fetch-Site` is not `same-origin`/`none`). This blocks cross-site form and no-preflight `fetch` requests against the default local UI.

### Split public and internal/admin ports (`--admin-port`)

Pass `--admin-port 8081` (or `AORG_ADMIN_PORT=8081`) in production so Kestrel listens on two ports:
- **`:8080` (public data plane):** accepts only `/healthz`, `/v1/ingress/{target}/{msgType}`, `/ingress/{target}/{msgType}`, `/v1/approvals/{id}/decide`, `/v1/approvals/callback`, and the `/v1/orgs/{orgId}/` forms of ingress, decide, and callback. Every other path returns `404 Not Found` on `:8080` **only when `--admin-port` is set**. The check is deny-by-default and runs on the normalized path (case-insensitive, empty `//` segments and a trailing `/` ignored), so `/v1/flights/` or `//ring` are refused like `/v1/flights` and `/ring`. Without `--admin-port`, those routes stay on `:8080` and return 401 until the caller sends the admin key. A browser `Accept: text/html` request to `/` or `/ui` is redirected to `/ui/login`. `POST /ui/login` checks the admin API key and sets `aorg_admin_session`, an HttpOnly, SameSite=Lax cookie for 12 hours. The cookie is not marked Secure, because the Launch Stack ALB is HTTP. Clients that do not send `text/html` still receive 401 JSON. `GET /v1/state` is the actors of the replica that handled the request when the process is not in a cluster.
- **`:8081` (private admin/cluster plane):** serves peer-to-peer Rendezvous forwarding (`OrgClusterRouter` automatically targets `AdminPort` when set), state/memory inspection, curation, and the optional Visualizer UI. Point your external LoadBalancer/Ingress only at `:8080`, and point your headless peer Service (`myorg-headless`) at `:8081`.

### Kubernetes `NetworkPolicy` and TLS termination

Terminate TLS at your Ingress controller, Azure Application Gateway, or Azure API Management in front of `:8080`, and lock down internal peer ports (`8081`, Orleans `11111`/`30000`) to same-deployment pods:

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: myorg-cluster-isolation
spec:
  podSelector:
    matchLabels:
      app: myorg
  policyTypes: [Ingress]
  ingress:
    # Public data-plane port from your ingress controller / gateway namespace only
    - from:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: ingress-nginx
      ports:
        - protocol: TCP
          port: 8080
    # Internal Rendezvous (/internal/deliver) and Orleans silo ports from peer pods only
    - from:
        - podSelector:
            matchLabels:
              app: myorg
      ports:
        - protocol: TCP
          port: 8081
        - protocol: TCP
          port: 11111
        - protocol: TCP
          port: 30000
```

---

## 7. Multi-org control-plane mode (`--mode api`)

Run one shared horizontally scalable `aorg-server` deployment that dynamically hosts and upgrades multiple `.aorg` organizations over REST and UI:

```bash
# Local file-backed multi-org control plane with live dashboard
aorg-server --mode api \
  --registry-dir ./org-registry \
  --bindings aorg.server.toml \
  --port 8080 --admin-port 8081 --ui

# Production clustered multi-org control plane backed by PostgreSQL + Rendezvous
aorg-server --mode api \
  --registry-postgres "$POSTGRES_CONN" \
  --bindings aorg.prod.toml \
  --cluster rendezvous \
  --cluster-secret "$AORG_CLUSTER_SECRET" \
  --host 0.0.0.0 \
  --port 8080 --admin-port 8081 --ui
```

### Multi-org control-plane & data-plane endpoints

| Endpoint | Plane (with `--admin-port`) | Description |
| :--- | :--- | :--- |
| `GET /openapi.json` / `GET /docs` | Admin (`:8081`) | Control-plane OpenAPI 3.1.0 JSON and interactive API docs |
| `GET /v1/orgs/{orgId}/openapi.json` / `/docs` | Admin (`:8081`) | Per-org spec-aware OpenAPI 3.1.0 JSON (typed `.aorg` `msg` schemas) and interactive docs |
| `GET /v1/orgs` | Admin (`:8081`) | List all registered orgs (`orgId`, `status`, `generation`, `orgName`, `orgVersion`, hashes) |
| `GET /v1/orgs/{orgId}` | Admin (`:8081`) | Get a single org's current metadata and full deployment history |
| `POST /v1/orgs/{orgId}/deploy` | Admin (`:8081`) | Compile+verify `.aorg` (`{ "aorgSource": "...", "bindingsToml": "..." }`) or seal `.orgir.json` (`{ "bundleJson": "..." }`) and mount with `{orgId}::` isolation. `bindingsToml` cannot set host credentials (`admin_api_key`, `admin_role`, `oidc_*`, `jwt_*`); those return `422` |
| `POST /v1/orgs/{orgId}/diff` | Admin (`:8081`) | Classify a candidate `.aorg` / bundle against the active version (`NO_SEMANTIC_CHANGE`, `HOT_SWAP_SAFE`, `MIGRATION_SAFE`, `REDEPLOY_REQUIRED`) |
| `POST /v1/orgs/{orgId}/upgrade` | Admin (`:8081`) | Zero-downtime live upgrade (`policy: "migrate_in_place"` or `"drain_in_flight"`), bumping `generation` and notifying peers (`409` on incompatible contract) |
| `POST /v1/orgs/{orgId}/pause` / `resume` | Admin (`:8081`) | Pause (`503` on ingress) or resume an org across the cluster |
| `DELETE /v1/orgs/{orgId}` | Admin (`:8081`) | Unmount and remove an org from the registry |
| `POST /v1/orgs/{orgId}/ingress/{target}/{msgType}` | Public (`:8080`) | Per-org external ingress with version fencing, 1 MiB body limit (`413`), anti-spoofing (`403`), and `{orgId}::` Rendezvous forwarding |
| `POST /internal/orgs/{orgId}/deliver` | Admin (`:8081`) | Internal Rendezvous peer forwarding per org (`X-AutoOrg-Cluster-Secret`) |
| `GET /v1/orgs/{orgId}/state` / `/state/{actor}/{key}` | Admin (`:8081`) | Inspect namespaced actor state for a single org |
| `GET /v1/orgs/{orgId}/memories/{storeName}` & `POST .../curate` | Admin (`:8081`) | Inspect and curate quarantined memory entries for an org |
| `GET /v1/orgs/{orgId}/flights` | Admin (`:8081`) | Per-org flight log |
| `GET /v1/approvals/pending` / `GET /v1/orgs/{orgId}/approvals/pending` | Admin (`:8081`) | Cross-org aggregated or single-org Approval Inbox |
| `POST /v1/orgs/{orgId}/approvals/{id}/decide` | Public (`:8080`) and Admin | Same credential rule as appliance `decide`, including the localhost-only exception when no approval credential is configured. An unsigned decision is checked against the host `[server]` credentials only; a deployment's own `admin_api_key` or JWT settings never authorize it. A deployment's `approval_hmac_secret` still verifies signed decisions for that org |
| `POST /v1/orgs/{orgId}/approvals/callback` | Public (`:8080`) and Admin | Webhook callback for one org. Requires a valid approval HMAC signature |
| `GET /ui` / `GET /api/orgs/{orgId}/topology` | Admin (`:8081`) | Multi-org control-plane dashboard and live per-org topology/state JSON |

Control-plane mutations (`deploy`, `upgrade`, `pause`, `resume`, `DELETE`, and memory `curate`) require `admin_api_key` (`Authorization: Bearer` or `X-AutoOrg-Api-Key`) or a verified JWT whose role claims contain `admin_role` (default `aorg-admin`). A JWT without that role and the ingress HMAC are refused. With no admin key and no JWT issuer configured, mutations are accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`.

**Deploy & upgrade an org via REST (`--mode api`):**

```bash
# Deploy a .aorg spec as tenant "acme-support"
curl -sS -X POST http://127.0.0.1:8081/v1/orgs/acme-support/deploy \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ADMIN_API_KEY" \
  -d "$(jq -Rs '{ aorgSource: . }' examples/learning-curve/01-hello-actor.aorg)"

# Fetch its dynamically generated, message-typed OpenAPI 3.1.0 spec
curl -sS http://127.0.0.1:8081/v1/orgs/acme-support/openapi.json \
  -H "Authorization: Bearer $ADMIN_API_KEY" | jq '.paths | keys'
```

### Multi-org convergence & tenant isolation

- **Strict tenant isolation (`NamespacedActorStateStore`).** Every org's actor rows, `json_dir` folders, `pg_advisory_lock` keys, and Rendezvous consistent-hash keys are prefixed with `{orgId}::`, so identical actor names and entity IDs across tenants never collide.
- **Zero-downtime cluster convergence (`specs/tla/MultiOrgControlPlane.tla`).** `PostgresOrgRegistryStore` persists bundles in `autoorg_orgs` and broadcasts changes via PostgreSQL `LISTEN/NOTIFY` (`autoorg_registry_events`), paired with a 5-second background poll reconciliation loop and pre-turn `generation` fencing (`EnsureOrgFreshAsync`) so dropped notifications never leave a replica on a stale bundle.
- **Distributed budget & thread serialization.** `PostgresDistributedBudgetLedger` (`autoorg_budget_ledger` + `autoorg_budget_reservations` `SELECT ... FOR UPDATE`) enforces cross-pod cost ceilings with conservative lease expiry (`specs/tla/DistributedBudget.tla`), and `IAgentThreadStore.AcquireDistributedLockAsync` acquires a Postgres `pg_advisory_lock` (`autoorg:thread:<agent>:<key>`) before mutating shared `thread_by` history (`specs/tla/ThreadAndQuarantine.tla`).

---

## 8. Sandboxed WebAssembly `extern fn` (`backend = "wasm"`)

Bind `.aorg` `extern fn` declarations to deterministic WebAssembly modules executed in-process inside a zero-capability, fuel-limited `Wasmtime` sandbox — no network hop, no filesystem/socket access, and full `.aorg` `ensures` postcondition rollback:

```toml
[externs.calc_discount]
backend = "wasm"
module = "./wasm/discount.wasm"
export = "calc_discount"   # optional; defaults to the extern fn name
fuel = 50000               # instruction fuel ceiling (aborts infinite loops cleanly)
```

Each invocation runs in a fresh `Wasmtime.Store` with zero WASI/host imports and strict fuel metering. If the WASM export returns a value that violates the `.aorg` `ensures` clause, `OrgStepKernel` rolls back the actor turn and returns `422 ENSURES_VIOLATION` with zero side effects.

