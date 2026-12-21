---
title: No-Code Server (aorg-server)
description: Run any .aorg spec or sealed .orgir.json bundle in Appliance Mode without writing host code, with declarative HTTP/MCP/CLI tools, HTTP extern functions, live Visualizer UI, and Rendezvous or Microsoft Orleans horizontal scaling.
---

# No-code server (`aorg-server`)

`aorg-server` (`src/maf/AutoOrg.Server`) is a turnkey `.NET 10` server binary and chiseled container image that hosts any `.aorg` source file or sealed `.orgir.json` `OrgBundle` without writing C# or Python host code.

It bundles the `.aorg` compiler and verifier, `OrgFabricEngine`, Microsoft Orleans 10.4.2, `OrgClusterRouter`, declarative `http`/`mcp`/`cli` tools, HTTP `extern` dispatch, Postgres/Cosmos/Azure Storage/`git_memory_graph` persistence, OpenTelemetry OTLP export, HMAC ingress/egress, an Approval Inbox, and the live SVG Visualizer UI.

---

## 1. Install `aorg-server` and run locally with live UI

Use a server from the same revision as your examples. For the current MCP gateway and Mission Control features in a clone, run `dotnet run --project src/maf/AutoOrg.Server --` in place of `aorg-server`. With a release binary, check out the matching release tag ([installation guide](/installing#aorg-cli)).

**Option A: Prebuilt standalone binary (no `.NET SDK` required)**

Self-contained single-file `aorg-server` binaries for `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, and `win-x64` are published on [GitHub Releases](https://github.com/danielgerlag/auto-org/releases) with `SHA256SUMS.txt` (and as `binaries-<rid>` artifacts on [CI runs on `main`](https://github.com/danielgerlag/auto-org/actions/workflows/ci.yml)). Selected pull request checks build and smoke-test `linux-x64` only.

```bash
# macOS / Linux (set RID to osx-arm64, osx-x64, linux-x64, or linux-arm64)
VERSION="v0.1.0-preview.10"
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
$Version = "v0.1.0-preview.10"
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

Run any offline learning-curve spec right away with `--ui` and `--watch` (add `--mock-tools` for specs that declare `tool` or `extern` without external bindings):

```bash
# Level 01: pure decision table + actor (zero config)
aorg-server --spec examples/learning-curve/01-hello-actor.aorg --port 8080 --ui --watch

# Level 02: interactive FinanceLead human gate + irreversible payout outbox
aorg-server --spec examples/learning-curve/02-human-gate.aorg --mock-tools --port 8080 --ui --watch

# Level 05: parallel fan-out (stash_until) + extern ensures
aorg-server --spec examples/learning-curve/05-concurrency-and-extern.aorg --mock-tools --port 8080 --ui --watch
```

- On startup, `aorg-server` parses, statically analyzes, and BFS-verifies the `.aorg` spec.
- Editing the `.aorg` file triggers debounced re-verification and live hot-swap (`HotSwapBundle` for law-only changes or `UpgradeBundleAsync(MigrateInPlace)` for compatible schema migrations) without dropping in-memory or persisted actor state.
- Open `http://127.0.0.1:8080/ui` for the live SVG topology, SSE packet stream, quarantine curation buttons, and interactive Approval Inbox.
- The public port and the admin port listen on `127.0.0.1` unless you set `--host` or `AORG_HOST`. A plain local run can decide an approval and read administrative/visualizer state with no credential, but only from a loopback listener and peer. A container, a cluster, or any other machine that must connect sets `AORG_HOST=0.0.0.0` (or `--host 0.0.0.0`) and must configure an admin key or JWT for those routes. Both ports use that one address.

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

For the [MicroSaaS live portal](/micro-saas-company), run `python examples/MicroSaaSCompany/demo.py` instead. It starts the appliance with example-specific model drivers and declarative HTTP bindings, plus the local services that receive those calls.

Other examples (`SimpleSupportDesk`, `MiniSoftwareFactory`, `GitHubSoftwareFactory`, the MicroSaaS console runners, `SalesOrg`, `SocialGraph`, `ExternContractGate`, `SelfTuningFraudDesk`, `TutorialVideoStudio`, `EnterpriseOrderFlow`, and `learning-curve/02..06`) declare `tool` or `extern` handlers implemented in C#/Python. Pass `--mock-tools` to run them in vanilla `aorg-server` with stubbed tools/externs, or bind those tools/externs declaratively in TOML (section 3).

---

### Mission Control

Start a local control plane and open [Mission Control](http://127.0.0.1:8080/mission):

```bash
aorg-server --mode api --ui --host 127.0.0.1 --port 8080
```

Choose **Deploy**, enter a new organization ID, choose source format and paste a `.aorg` file. Use **Organizations** to inspect history, pause, resume, compare a candidate, upgrade or retire a deployment. Retirement purges its inbox. A paused organization may buffer or reject new requests according to its inbox configuration.

`/mission` uses the admin listener when configured. `/ui` still opens the existing visualizer or dashboard, except on Orleans where it opens Mission Control. The offline assets are also bundled with the .NET and Python visualizer hosts. `GET /mission/discovery` reports protocol version, capabilities and local process measurements. A standalone visualizer does not manage deployments. Orleans supports individual actor/key lookups, not bulk state or flight history.

Use **Map** to inspect connections and **Inbox** for approvals, delivery exceptions and memory review. Stores without atomic proposal comparison are read-only here. Use **Ctrl+K** or **Cmd+K** to look up an organization or follow a correlation ID. **Flights** plays recorded events, including on the map, and compares local JSONL traces without dispatching messages. Playback is not re-execution or a historical state snapshot. **Intelligence** reports measured events only. **Assurance** displays claims and compares hashes; it does not authenticate certificates. **What if** replays the recorded `replay_log` (or an uploaded trace) under a forked law through the real kernel on isolated state and compares baseline and candidate outcomes, affected requests, cost estimates and approval workload; see [Counterfactual replay](/observability#counterfactual-replay-in-mission-control-what-if).

The **Map** groups nodes by type. When the topology declares actor or agent memberships, **Domain** groups the same nodes by domain, with other nodes under **Unassigned**. Select a group to drill down, or search for a node to inspect its upstream and downstream connections. Thicker lines represent more declared routes, not message rates. Dashed lines mark observed routes. Each history bar covers three events in the recent flight sample. Role cards link to the filtered approval inbox.

**Recorded flights** searches the host log by correlation ID or participant. You can also open a local JSONL trace without uploading it. The flight network grows as you play or scrub. Rewinding removes later visits and updates event counts. Amber marks the current step and green marks earlier recorded routes. When a decision, judge or irreversible outbox event omits its caller, a dashed violet link shows the sole matching actor in the current topology once both nodes appear. Inferred links do not count as observed traffic. Events that cannot be matched to the current topology remain in the timeline.

Drag to pan and hold Ctrl or Cmd while scrolling to zoom. The camera stays put unless you enable **Follow active node**. Dragging turns following off. Playback never dispatches messages or restores historical state.

**Export video** downloads the full flight network at the selected playback speed, regardless of the current step or zoom. Keep the tab visible while it records. The browser renders a silent 720p WebM or MP4 locally, without screen capture or an upload. The video includes node labels, subtitles, counts and event kinds, not raw event details. Review it before sharing. Cancel the export or leave the replay to stop recording.

On dispatch-capable hosts, select a node on the live **Map** and choose **Dispatch message**. The sender, target and message menus follow the active organization's external routes. The composer builds fields from the message declaration, including enum choices and optional values. Leave the first `Id` blank to generate it, or enter an existing ID to continue a conversation. **Edit JSON** switches to the raw payload. **Review message** shows the route and payload before anything is sent.

**Inbox** puts actionable role tasks with the earliest deadlines first. Search by actor, key, task ID, task name, role, or correlation ID. Filter by role or **Ready for review**. The browser displays 25 summaries per page and renders schema-driven response forms for the selected task. It still downloads the full pending list. Standalone visualizers that advertise `roleTaskQueue` serve task updates at `GET /api/role-tasks/pending` without sending the flight log or the full organization state.

**Live** means Mission Control is connected to the host's `/api/stream` using server-sent events. Actor changes, messages, flights, approvals and deployment changes update the relevant components without resetting filters or drafts. Recorded playback stays separate. The stream is local to the serving process, not a cluster-wide event log. Allow long-lived responses and disable proxy buffering for this route.

Mission Control reconciles with REST snapshots after reconnects, dropped events and tab restores, and once a minute for changes made on other replicas. Host metrics are sampled every ten seconds. **Polling** indicates the ten-second fallback used during disconnection, on hosts without streams (including Orleans), and for Fleet comparisons. If a deployment changes while editing, refresh after saving your draft. Charts and alerts use recent observations in this tab, not a persistent monitoring service. Treat trace exports as sensitive.

Keep standalone development hosts on loopback. Use HTTPS and admin authentication for remote deployments. The admin-key login cookie permits reading but does not authorize control-plane mutations. When required, Mission Control asks for explicit administrator authorization for the individual change. Approval gates still enforce their own role or signature requirements.

#### Compare hosts

```bash
aorg ui --connect http://127.0.0.1:8080 --connect http://127.0.0.1:5179
```

Open `http://127.0.0.1:5180/mission#fleet`. Alternatively pass `--config fleet.json` with `{"sources":[{"name":"Local","url":"http://127.0.0.1:8080"}]}`. Use trusted HTTPS origins or loopback HTTP. The loopback gateway reads discovery, health, ring and organization inventory only. It does not forward credentials or follow redirects. Protected sources may be unavailable; open their native `/mission` URL to authenticate and operate them. The embedded Fleet view can also compare same-origin reverse proxy prefixes.

#### Kubernetes scaling

To opt in, enable `--ui`, configure administrator authentication, set `AORG_KUBERNETES_DEPLOYMENT` to the deployment name and mount the standard Kubernetes service account. Grant the account `get` and `update` on `apps` resource `deployments/scale`, restricted to that deployment's `resourceNames` in its own namespace. Mission Control does not grant permissions. **Cluster** can then change the desired replica count (1–100) using the reviewed resource version. Refresh after conflicts. Desired replicas are not ready pods. Avoid manual scaling when an autoscaler owns the target.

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

- `--bundle` defaults to `--proof-policy strict-formal`, rejecting unverified or dev-only bundles at boot (pass `--proof-policy dev` only for staging/dev bundles). The unsigned `tier` field is never trusted. Strict policy accepts a bundle when its [proof certificate](/verification/certificates-and-trust#proof-carrying-bundles-certificates-and-trust) is signed by a `--trusted-key` (repeatable, or `AORG_PROOF_TRUSTED_KEYS`) and meets `--min-verifier-version` (or `AORG_PROOF_MIN_VERIFIER_VERSION`) when configured. It also accepts a bundle when the server re-runs the exhaustive BFS model checker on load and gets a `strict_formal` result. That re-verification is on by default. Disable it with `--no-proof-reverify` (or `AORG_PROOF_REVERIFY=false`) to require signatures.
- All CLI options also accept environment variables (`AORG_MODE`, `AORG_SPEC`, `AORG_BUNDLE`, `AORG_BINDINGS`, `AORG_PROOF_POLICY`, `AORG_CLUSTER`, `AORG_CLUSTER_SECRET`, `AORG_HOST`, `AORG_PORT`, `AORG_ADMIN_PORT`, `AORG_UI`, `AORG_WATCH`, `AORG_MOCK_TOOLS`, `AORG_ROLE_TASKS`, `AORG_LOG_LEVEL`, `AORG_ORLEANS_LOCALHOST`, `AORG_SSE_HEARTBEAT_SEC`, `AORG_HEALTHCHECK_URL`, `POD_IP`, `POD_NAME`, `CLUSTER_HEADLESS_HOST`, `ECS_CONTAINER_METADATA_URI_V4`, `ORLEANS_PROVIDER`, `ORLEANS_STORAGE_CONN`, `ORLEANS_TABLE_URI`, `ORLEANS_SILO_PORT`, `ORLEANS_GATEWAY_PORT`). `Microsoft.AspNetCore` defaults to `Warning` so per-request Information logs are suppressed; override with `--log-level` / `AORG_LOG_LEVEL` or standard `Logging__LogLevel__*` variables.
- Startup logs the advertised cluster address and where it came from: `--pod-ip`, then `POD_IP`, then the ECS container metadata endpoint `ECS_CONTAINER_METADATA_URI_V4` (`Networks[0].IPv4Addresses[0]`), then the first routable IPv4 on the host. The last resort is `127.0.0.1`. Set `--pod-ip` or `POD_IP` when the automatic choice is not the address peers should dial.

### Minimal container image

Build the multi-stage chiseled Linux image from the repository root:

```bash
docker build -f src/maf/AutoOrg.Server/Dockerfile -t aorg-server:latest .
```

The image is chiseled: it has no shell, no `curl`, no `docker` CLI, and no `kubectl`. Container health checks use the server itself:

```bash
aorg-server --healthcheck          # GET http://127.0.0.1:$AORG_PORT/healthz, exit 0 on 2xx
dotnet aorg-server.dll --healthcheck --port 8080
```

The Dockerfile `HEALTHCHECK` runs that command, so Compose uses it unless a service overrides `healthcheck`. Override the URL with `AORG_HEALTHCHECK_URL` when `/healthz` is not on `127.0.0.1:$AORG_PORT`.

Sandbox backends in the chiseled image (powered by the official `Docker.DotNet` and `KubernetesClient` SDKs bundled via `AutoOrg.Sandbox.Docker` and `AutoOrg.Sandbox.Kubernetes`):

- **`docker`:** Connects directly to the Docker Engine API over `/var/run/docker.sock` (mount `-v /var/run/docker.sock:/var/run/docker.sock`) or a remote Docker host (`DOCKER_HOST` / `[sandboxes].docker_host` with `https://` / `tcp://` + `docker_tls_verify`, `docker_cert_path`, or explicit CA/client PEM paths); no `docker` CLI is needed.
- **`k8s_agent_sandbox`:** Calls the Kubernetes API directly using the pod's mounted ServiceAccount (or `kubeconfig` / `kube_api_server` / `api_endpoint`) with WebSocket Pod exec; no `kubectl` is needed.
- **`local_dir`:** File tools work without a shell, while `sandbox_exec` is local-development only (returns an explicit error because `/bin/sh` is intentionally omitted from the chiseled image).
- **Sandboxed `stdio` MCP & CLI tools:** Because the chiseled image has no `node`/`npx`/`python3`/`uvx`, configure `sandbox_profile` (or `sandbox_workspace`) on `[tools.<Name>]` to run `stdio` MCP servers inside `docker` or `k8s_agent_sandbox` containers for both actors and agents—or use `transport = "http"` for remote/sidecar MCP servers. See [Portable Agent Sandboxes](/sandboxes).

`GET /api/stream` writes an SSE comment (`: ping`) every `AORG_SSE_HEARTBEAT_SEC` seconds (default 15, `0` disables, or `--sse-heartbeat-sec`). That keeps idle streams alive through load balancers whose idle timeout is about 60 seconds.

---

## 3. Declarative TOML bindings (zero host code)

Bind tools, `extern`s, storage, ingress security, webhook egress, and human approval rules entirely in `aorg.<env>.toml`. Model and judge providers are the same file: `[foundry]`, `[bedrock]`, `[openrouter]`, or `[vertex]` plus `provider` on each tier. A Bedrock-only appliance needs the task role described in [Amazon Bedrock](/bedrock) and does not need `FOUNDRY_ENDPOINT`:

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

# Declarative HTTP extern (returns JSON {"result": <scalar>}; .aorg ensures rollback still enforced!)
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

# 4. Role task responses
#    role_task_hmac_secret verifies signatureHex on respond and on the webhook callback.
#    oidc_authority / jwt_hmac_secret verifies a bearer token for the task's role.
#    When none of those is set, respond is open only if every listener is bound to localhost.
role_task_mode = "deferred"            # "interactive" | "auto" | "deferred" | "webhook"
role_task_hmac_secret = "${ROLE_TASK_HMAC_SECRET}"
role_principal.FinanceLead = "*@finance.corp"

# 5. Cluster timeouts (optional; each must be > 0)
cluster_forward_timeout_sec = 15       # rendezvous peer forward HTTP timeout (default 15; API mode reads the host --bindings)
# orleans_response_timeout_sec = 30    # Orleans grain call ResponseTimeout; unset keeps the Orleans default

# Ingress admission control (optional; integers >= 0, 0 = unbounded, the default). See "Ingress admission control" in section 5.
[ingress]
max_inflight = 0                       # public ingress requests executing at once, per org per process (inbox = "off" only)
max_waiters_per_key = 0                # ingress requests queued behind one busy actor key or threaded agent thread (inbox = "off" only)
# Durable inbox (on by default). See "Durable ingress inbox" in section 5.
# inbox = "auto"                       # "auto" (default; the store follows [actors]) | "on" | "off" (synchronous path)
# sync_wait_sec = 25                   # behind a load balancer: answer 202 + receipt before its idle timeout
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

> **Role tasks in multi-node clusters:** Use `--role-tasks deferred` (or `webhook`) when running multiple replicas. In-process `interactive` mode holds an awaiting HTTP call in one pod's memory. `deferred` commits the actor (so fields such as `pending_amount` stay set) and records the task in the role-task inbox. `GET /v1/role-tasks/pending` lists those tasks, including `resolving` and `claimedResponse` when a response is in progress. Retry a claimed response with the same canonical response payload; a different payload returns 409. The server replays stale claimed responses after one minute, using the same deterministic response envelope id, so interrupted delivery and cleanup can recover from the inbox. `POST /v1/role-tasks/{taskId}/respond` submits the typed `task` response inside the process, which rendezvous still routes to the owner. The caller presents a role-task HMAC signature (`signatureHex` with `role_task_hmac_secret`), a verified JWT for the task's role, or `admin_api_key` when neither a signing secret nor a JWT issuer is configured. With none of those set, `respond` is accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`. Any listener on `0.0.0.0`, `::`, or another address returns 401 and leaves the task parked. The check uses the configured bind address, on the public port and the admin port, in appliance mode and in `--mode api`. A deferred task id is a pure function of the parked task, and of `admin_api_key` or `role_task_hmac_secret` when one of those is set, so replicas that share the secret compute the same id and a retried response submits the same deterministic response envelope. Declared `task` response types are rejected on `/v1/ingress`. With `[actors] backend = "postgres"` the inbox is the shared `autoorg_pending_role_tasks` table, so any replica can list and respond. `json_dir` keeps a `pending-role-tasks.json` file beside the actor state. Other actor backends keep the inbox in the process; use postgres when more than one replica must see the same parked tasks.

Deferred tasks keep their stored `expiresAt` on redelivery and restart. A null deadline means the task has no time limit. When a live reload adds or changes a role's SLA, the server persists deadlines for that role's untimed tasks before reporting success. Deadlines are measured from the original `requestedAt`. Existing deadlines do not move.

This also applies when a bindings change replaces the running mount but retains the task store. Assignments and escalations from older writers use the updated SLA. PostgreSQL coordinates these writes across replicas with a per-scope advisory lock and stores the latest change per role in `autoorg_role_sla_changes`. JSON store coordination is process-local.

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
            - name: AORG_ROLE_TASKS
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
| `GET /healthz` | Health, active org name/version, `contractSha256`, `lawSha256`, cluster mode, pod identity, and `ingress: { inflight, maxInflight, maxWaitersPerKey, inbox: { enabled, depth, oldestAgeSec, dead, handedOff, dispatcherRunning, dispatching, cascading } }` (the inbox fields only when it is on) |
| `GET /ring` | Live Rendezvous or Orleans silo membership ring |
| `POST /v1/ingress/{target}/{msgType}` (alias: `/ingress/{target}/{msgType}`) | Submit an external message envelope (`correlationId`, `sender`, `envelopeId`, `payload`). Accepts `X-Sender`, `X-Correlation-Id`, and `X-Idempotency-Key`/`Idempotency-Key` header fallbacks. Enforces 1 MiB body cap (`413`), `X-AutoOrg-Signature` HMAC (`401`), anti-spoofing (`403`), target must be a declared actor or agent and not `External` (`404`), `[ingress]` admission control (`429`), and contract/ACL/`ensures` (`422`) |
| `POST /internal/deliver` | Internal Rendezvous peer forwarding endpoint (mounted only when `--cluster rendezvous`; authenticated via `X-AutoOrg-Cluster-Secret`). `--cluster rendezvous` refuses to start without `--cluster-secret` / `AORG_CLUSTER_SECRET` unless the server is bound to `127.0.0.1`, `::1`, or `localhost` |
| `GET /v1/state` / `GET /v1/state/{actor}/{key}` | Inspect persisted actor state (loads fresh state on distributed stores or Orleans grains). Orleans per-actor responses include `pendingOutbox` and `deadOutbox` metadata. Items are dead-lettered after eight failed delivery attempts. If an irreversible tool call exhausts its attempts, the undelivered effects from that turn are also dead-lettered. Legacy irreversible entries without turn IDs keep retrying so later effects cannot overtake them. |
| `GET /v1/memories/{storeName}` | Inspect canonical and quarantined staged entries |
| `POST /v1/memories/{storeName}/curate` | Promote or discard quarantined staged entries (`{ "action": "promote" \| "discard", "index": 0 }`). Requires the admin credential (see the security matrix) |
| `GET /v1/role-tasks/pending` | List parked `interactive`, `webhook`, or `deferred` role tasks (including typed `schema`, `contextArgs`, and SLA metadata) |
| `POST /v1/role-tasks/{taskId}/respond` | Submit a typed `response` object for a parked role task. Requires `signatureHex` (`autoorg.role_task.v1`) when `role_task_hmac_secret` is set, a verified JWT for the role when an OIDC issuer or `jwt_hmac_secret` is set, or `admin_api_key` when neither is set. With none of those configured, the call is accepted only when every listener is bound to localhost; otherwise it returns 401. |
| `POST /v1/role-tasks/callback` | Webhook role task callback. Requires a valid `autoorg.role_task.v1` HMAC signature in the body. |
| `GET /v1/flights` | Flight log of recent turns, tool calls, and decisions |
| `GET /v1/inbox/{receiptId}` | Inbox receipt (unless `[ingress] inbox = "off"`). See "Durable ingress inbox" |
| `GET /v1/inbox`, `GET /v1/inbox/stats`, `POST /v1/inbox/{envelopeId}/requeue`, `POST /v1/inbox/{envelopeId}/cancel`, `DELETE /v1/inbox/{envelopeId}` | Inbox administration (admin credential, admin port) |
| `POST /mcp` | MCP (Streamable HTTP) service for the verified routes listed in `[mcp_server]` (only when configured). See section 9 |
| `GET /ui` | Embedded live SVG Visualizer UI (when `--ui` is enabled) |

### Ingress request signing

When `[server] ingress_hmac_secret` is set, every ingress request (`/v1/ingress/...`, `/ingress/...`, `/v1/orgs/{orgId}/ingress/...`) must carry `X-AutoOrg-Timestamp` and `X-AutoOrg-Signature`. A body-only signature or a request without a timestamp returns 401. The .NET runtime is the reference for this format, and the Python runtime uses the same bytes.

```text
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

**Envelope id of a keyless signed request.** When the request carries no `envelopeId`, `X-Idempotency-Key`, or `Idempotency-Key`, the server derives the envelope id from the signed fields, so a replay inside the skew window is applied once:

```text
envelopeId = "ing_" + first 32 chars of lowercase_hex( SHA-256( UTF8( LP("autoorg.ingress_env.v1", scope, METHOD, path, sender, correlationId, timestamp, lowercase_hex(SHA-256(rawBody))) ) ) )
```

`scope` is the org name in appliance mode and the `orgId` in API mode; `correlationId` is the signed value (empty when the caller sent none, even though the server then mints one). Two deliberate identical requests in the same second therefore count as one; send an idempotency key to tell them apart. Without `ingress_hmac_secret` the server mints a random id. The standalone hosts (`OrgHttpIngressHost`, Python `OrgHttpIngressServer`) apply the same rule with the org name as `scope`.

### File attachments (`[files]`, `/v1/files`, `multipart/form-data`)

Messages, role tasks, tools, and extern functions may declare `File`, `File?`/`Option<File>`, and `List<File>` fields. Raw file bytes are stored out-of-band in a configured `IFileStore` / `FileStore` (`[files]`), while envelopes and actor state carry immutable `OrgFile` descriptors (`{ id, sha256, media_type, filename, size_bytes }`):

```toml
[files]
backend = "local"                 # "in_memory" (default) | "local" | "azure_blob"
path = "./.aorg-files"
max_bytes = 26214400              # 25 MiB per uploaded file (413 when exceeded)
max_model_bytes = 10485760        # 10 MiB per file inlined to multimodal model turns
ttl_hours = 24
allowed_media_types = ["application/pdf", "image/*", "text/*"]
```

- **Out-of-band upload & download:**
  - `POST /v1/files` (or `/v1/orgs/{orgId}/files` in API mode) accepts either a raw binary stream (`Content-Type` + optional `X-Filename` / `?filename=...`) or `multipart/form-data` and returns `201 Created` with the `OrgFile` descriptor.
  - `GET /v1/files/{fileId}` (or `/v1/orgs/{orgId}/files/{fileId}`) streams bytes back with `Content-Type`, `ETag: "<sha256>"`, and `X-Content-Type-Options: nosniff`.
- **Single-request multipart ingress:** `POST /v1/ingress/{target}/{msgType}` (and `/v1/orgs/{orgId}/ingress/{target}/{msgType}`) also accepts `multipart/form-data` with an `envelope` JSON part (still capped at 1 MiB) plus file parts named after `File` / `List<File>` fields; files are streamed into `[files]` and their descriptors merged into `payload` before delivery.
- **Agent multimodal grounding & creation:** Agents receiving `File`/`List<File>` fields automatically receive native provider blocks (images/PDFs via M.E.AI `DataContent`, Bedrock Converse `image`/`document`, Vertex `inline_data`, OpenAI/Foundry `image_url`/`file`) and inline UTF-8 text for text media types. Agents that emit messages containing `File` fields automatically gain a built-in `create_file(filename, media_type, content)` tool for UTF-8 text outputs, and emitted `File` handles are pinned to the correlation's known files.

### Ingress admission control (`[ingress]`, `429`)

An ingress request on the synchronous path (`[ingress] inbox = "off"`) runs its target's turn, and usually the synchronous cascade behind it, before it replies. Two optional `[ingress]` keys bound that work. Both default to `0` (unbounded).

| Key | Scope | When exceeded |
| :--- | :--- | :--- |
| `max_inflight` | Public ingress requests executing at once, per org per process | `429` with `code: "ingress_saturated"`. The engine is not touched |
| `max_waiters_per_key` | Ingress requests already queued behind one busy stateful actor key, or one threaded agent thread | `429` with `code: "key_saturated"` |

- Admission runs after the size, signature, anti-spoofing, and target checks, so those failures keep their `413`/`401`/`403`/`404`.
- The `429` body is `{ "ok": false, "code", "error", "correlationId" }` (plus `orgId` in API mode). `Retry-After` is in seconds: `ceil(ewma)` for `ingress_saturated` and `ceil(waiters × ewma)` for `key_saturated`, where `ewma` is the moving average of recent ingress request durations for that org, clamped to [1, 300]. It is `1` before any request has finished.
- Only the first envelope of a public ingress request counts. Emits, outbox deliveries, timers, reminders, approvals, and `/internal/*` peer hops are never shed. Stateless actors and agents without `[thread_field]` have no per-key lock, so only `max_inflight` applies to them.
- **Rendezvous:** the key cap is enforced on the pod that owns the key. The ingress pod forwards the root with `ingressRoot: true`, and the owner's `429` comes back to the caller as the same `429`.
- **Orleans:** grain mailboxes are not observable, so `--cluster orleans` applies only `max_inflight`.
- **API mode:** set `[ingress]` in the server's `--bindings` file. Each mounted org gets its own counters with those limits; deployed bindings that contain `[ingress]` are rejected. `/healthz` reports `inflight` summed across mounted orgs.
- The standalone hosts apply the same limits from the engine's bindings. `OrgHttpIngressHost` holds the in-flight slot until the submit finishes, even after its `202`.
- With the durable inbox on (the default), these two keys no longer apply to ingress; the inbox's lane and scope depth limits do.

### Durable ingress inbox (`[ingress] inbox`)

The inbox is **on by default** (`inbox = "auto"`): every public ingress request is first written to a durable, per-org inbox and then run by a leased dispatcher. The inbox store follows `[actors]`, so it is exactly as durable as actor state: `in_memory`, `json_dir` (under `<path>/_inbox/`), `postgres`, `azure_table`, or `cosmos` (`docs/persistence.md`, "Inbox store"). Supported hosts: the fabric appliance (`--cluster none` and `rendezvous`), `--mode api` (see "Inbox in API mode" below), `--cluster orleans` (grain-backed, see "Inbox on Orleans" below), the standalone `OrgHttpIngressHost` / Python `OrgHttpIngressServer`, and the visualizer's dispatch (see "Visualizer" below).
- `inbox = "off"` is the escape hatch: requests run on the synchronous path, with the `max_inflight` / `max_waiters_per_key` limits above.
- `inbox = "on"` is like `"auto"` but fails at startup when `[actors]` names a plugin backend that registered no inbox store. With `"auto"` such a backend logs a warning and keeps the synchronous path.

**How an entry flows.**
1. **Admit.** The usual checks run first (size, HMAC, anti-spoofing, target `404`), then route preflight (`422` when the sender may not send that message to that target). The entry is written to a *lane*, the engine's own serialization key: `actor` + key for a stateful actor, `thread` + thread key for a threaded agent, and a lane of its own for stateless actors and other agents. The lane function and its golden vectors are in `tests/fixtures/ingress/lane-vectors.json`.
2. **Dispatch.** Any pod leases the *head* of a lane, never a later entry, so each key runs one entry at a time in admission order while different keys run in parallel. Work runs on a lease-linked token, never the HTTP request, so a client disconnect does not cancel it.
3. **Hand off.** The lane is released at the durable receiver point: a stateful actor's commit (or a duplicate/guard/stash outcome), or, for agents and stateless actors, the end of the local cascade. The committed batch is then delivered on a cascade pool; the stale-batch reaper (always running with the inbox) finishes it after a crash. `lane_release = "completed"` holds the lane until the whole cascade drains.
4. **Retry.** Retryable failures re-queue the head with full-jitter exponential backoff (`retry_backoff_sec`), keeping the lane blocked. After `max_attempts` the entry is dead-lettered: `on_poison = "skip"` lets the lane continue, `"block_lane"` parks it until an admin requeues or deletes the entry. Route, contract, `ensures`, and budget violations fail at once without retry. Redelivery always reuses the envelope id, so a stateful actor returns `duplicate_ignored`; agents are at-least-once under lease takeover.
5. **Shutdown.** The dispatcher stops claiming, lets running entries finish for a few seconds, then releases their leases so another pod can take them immediately.

**Responses** (`POST /v1/ingress/{target}/{msgType}`, request format unchanged):

| Situation | Status | Body / headers |
| :--- | :--- | :--- |
| Finished within the wait | `200` | Today's body (`ok, correlationId, envelopeId, ingressPod, externalOutputs`) plus `receiptId`, `status`, `outcome` |
| Admitted, not finished (async, or the wait expired) | `202` | `{ ok, accepted, receiptId, status, correlationId, envelopeId, lanePosition }` + `Location: /v1/inbox/{receiptId}` + `Retry-After` |
| Same envelope id, same body | `200`/`202` by status | Same receipt, `X-AutoOrg-Idempotent-Replay: true` |
| Payload its declared types can't hold (e.g. an `Int` beyond int32), refused before it is queued | `400` | `code: "invalid_payload"` |
| Same envelope id, different body | `409` | `code: "idempotency_conflict"` |
| Lane full (`max_lane_depth`, exact) | `429` | `code: "lane_full"`, `Retry-After` |
| Inbox full (`max_depth`, soft), store unavailable, shutting down | `503` | `code: "scope_full" \| "inbox_unavailable" \| "store_unavailable" \| "shutting_down"`, `Retry-After` |
| Wait or response read failed after durable admission | `202` | Same `202` receipt body + `Location` + `Retry-After` so callers poll `GET /v1/inbox/{receiptId}` for the real outcome |
| Finished `failed` within the wait | `422` (ACL, contract, `ensures`, budget), `404` (target removed by an upgrade) | `{ ok: false, code: <outcome>, error, receiptId, status, outcome }` |
| Dead-lettered within the wait | `500` (`404` with `code: "org_deleted"` when an API-mode org was deleted) | Same shape, `code: "internal_error"`, `error: "Internal server error."` |

Transient store errors (such as PostgreSQL `53300` connection exhaustion, pool timeouts, or process-local pool saturation) across `/v1/ingress/*`, `/v1/role-tasks/pending`, `/v1/role-tasks/{id}/respond`, and `/v1/state*` map to structured `503` with `code: "store_unavailable"` and `Retry-After` rather than an empty-body `500`. `POST /v1/role-tasks/{id}/respond` also returns `applied: true | false` so callers know whether the response took effect (even if post-apply cleanup of the pending row hits a transient store error).

Errors from route, contract, `ensures`, budget, and removed targets are returned as is. Internal failures (exceptions behind retries and dead letters) read `"Internal server error."` in responses and receipts, as on the synchronous path; the admin listing keeps the detail.

The wait: `mode = "sync"` with `sync_wait_sec = 0` (the defaults) waits until the entry completes, so existing clients keep getting `200`. A positive `sync_wait_sec` caps the wait; set it below your load balancer's idle timeout to get `202` instead of a gateway timeout (see "Behind a load balancer" below). `mode = "async"` answers `202` right after the durable write. Per request, `Prefer: respond-async` answers at once and `Prefer: wait=N` waits up to `N` seconds (capped at `max_prefer_wait_sec`); the response carries `Preference-Applied`. `Prefer` is not signed: it changes only response timing.

`require_idempotency_key = true` returns `400 idempotency_key_required` when a request has no `envelopeId`/`Idempotency-Key`.

**Receipts.** `GET /v1/inbox/{receiptId}` returns `{ receiptId, status, outcome, correlationId, envelopeId, target, msgType, attempts, admittedAt, handedOffAt, completedAt, lastError, lanePosition, externalOutputs, outputsComplete }`. `Prefer: wait=N` long-polls while the entry is open; open receipts carry `Retry-After`.
- The receipt id (`rcpt_` + 32 hex chars) is the capability. It is 128 bits of `HMAC-SHA256(scope secret, LP("autoorg.inbox_receipt.v1", scope, envelopeId))`, so it is unguessable yet stable: a duplicate submission gets the same receipt. Only its SHA-256 is stored. The scope secret is random and kept by the inbox store.
- With `ingress_hmac_secret` set the GET must also be signed like an ingress request, over `(GET, path, sender, correlationId, idempotencyKey, timestamp)` with an empty body, or carry the read credential (`admin_api_key` or a JWT). Unknown or expired receipts return `404`.
- `externalOutputs` come from a durable output log fed by the awaited `DeliverExternalOutput` hook, so they are complete across rendezvous pods. Each output is tagged with the inbox entry whose cascade emitted it (the root envelope id flows through the local cascade and across rendezvous hops as `inboxRootEnvelopeId`), and a receipt or synchronous `200` returns only its own entry's outputs: another client reusing the same `correlationId` never sees them. `outputsComplete` is `false` when the entry finished without this delivery finishing its cascade: a sweep completed it after a crash (entries in `handed_off` longer than `max(5 min, 10 × lease_sec)` whose cascade worker stopped renewing its lease), a batch was delivered by another deliverer, a redelivered root's first delivery still had batches pending, or the correlation has outputs that no entry can claim (delivered by the stale-batch reaper without an inbox root).

**Admin endpoints** (admin credential; admin port only): `GET /v1/inbox?status=&cursor=&limit=`, `GET /v1/inbox/stats` (depth, oldest age, dead and handed-off counts, deepest lanes, live lane count, dispatcher state), `POST /v1/inbox/{envelopeId}/requeue` (dead only; a lane-blocking head retries in place, others re-join the lane tail), `POST /v1/inbox/{envelopeId}/cancel` (queued only), `DELETE /v1/inbox/{envelopeId}` (terminal only; unblocks a `block_lane` lane).

**Configuration** (all optional; validated at startup):

```toml
[ingress]
inbox = "auto"                   # "auto" (default) | "on" | "off"
mode = "sync"                    # "sync" | "async"
sync_wait_sec = 0                # 0 = wait until completed; behind a load balancer, set it below the idle timeout
max_prefer_wait_sec = 60
lane_release = "handoff"         # "handoff" | "completed"
max_lane_depth = 1000            # exact, per lane -> 429
max_depth = 100000               # per org, soft (Postgres/Table/Cosmos: cached count) -> 503
dispatch_concurrency = 16        # lane heads in flight per pod
cascade_concurrency = 64         # post-handoff cascades per pod; claiming pauses while full
lease_sec = 30                   # renewed every lease_sec / 3
max_attempts = 8
retry_backoff_sec = [1, 300]     # [min, max], exponential with full jitter
on_poison = "skip"               # "skip" | "block_lane"
dedup_retention_hours = 24       # terminal entries keep deduping for this long
dead_retention_hours = 168
require_idempotency_key = false
accept_while_paused = false      # API mode: true buffers a paused org's requests (202) until it resumes

[ingress.targets.SomeTarget]     # optional per-target override
max_concurrency = 4              # claims skip this target while 4 of its entries run on this pod
```

`lane_concurrency > 1` is supported for `reentrant actor` targets (deterministically striping envelopes across `N` sub-lanes by `SHA-256(envelopeId) % N` so duplicates still map to the same sub-lane) and is rejected for non-reentrant actors and agents. CLI and environment overrides `--ingress-inbox off|on|auto` (`AORG_INGRESS_INBOX`) and `--ingress-mode sync|async` (`AORG_INGRESS_MODE`) override `[ingress].inbox` and `[ingress].mode` without editing `aorg.toml`. Set `exact_depth = true` in `[ingress]` when multi-tenant `--mode api` deployments need exact `max_depth` quota enforcement (`in_memory`, `json_dir`, `sqlite`, and `postgres` via a per-scope transaction advisory lock; rejected on partitioned document stores `azure_table` and `cosmos`).

The standalone `OrgHttpIngressHost` takes the same binding (`inboxBinding:`; null means the defaults, so the inbox is on) and an optional store; without one it uses a bounded in-memory inbox. Python `OrgHttpIngressServer` takes `inbox_bindings=` / `inbox_store=` (or follows the engine's bindings) and also exposes `POST /internal/deliver` (enabled only when `cluster_secret=` is configured and authenticated via `X-AutoOrg-Cluster-Secret`) wired to `engine.deliver_forwarded` for rendezvous cluster forwarding. Both answer `202` with `Location: /inbox/{receiptId}` unless the client sends `Prefer: wait=N` (capped at `max_prefer_wait_sec`); `mode` and `sync_wait_sec` apply to `aorg-server` only. `Preference-Applied` echoes `wait=N` or `respond-async`. Both serve `GET /inbox/{receiptId}`. Pass `new IngressBindingEntry(Inbox: "off")` (Python: `[ingress] inbox = "off"`) for the synchronous path.

**Standalone vs `aorg-server` body format.** The standalone hosts (`OrgHttpIngressHost`, Python `OrgHttpIngressServer`) intentionally keep taking the raw JSON payload as the HTTP body with identity in headers (`X-AutoOrg-Sender`, `X-AutoOrg-Correlation-Id`, `Idempotency-Key`) for zero-wrapper webhook ergonomics, while `aorg-server` takes an explicit envelope body (`{ sender, target, msgType, payload, correlationId, envelopeId }`) suited for multi-target API gateways. Both paths validate the exact same canonical HMAC and admit identical `OrgEnvelope` records.

**Exact output lineage (`rootEnvelopeId`).** `OrgEnvelope` carries an optional `rootEnvelopeId` field propagated across actor outboxes, approval grants, stashed replays, agent emits, cluster `/internal/deliver` hops, and Orleans grain calls. Receipts and synchronous `200` responses attribute `externalOutputs` per root request—including outputs produced on peer pods or recovered by the stale-batch reaper.

**Orleans lane release.** With `lane_release = "handoff"` (the default), `OrleansIngressExecutor` uses split `CommitEnvelopeAsync` / `FlushAndReplayAsync` grain calls so `IngressLaneGrain` records `handed_off` and releases the lane at the receiver's commit while flushing the outbox asynchronously and then completing the receipt with `outputsComplete`. With `lane_release = "completed"`, the lane waits for the full flush.

**Behind a load balancer.** With the default `sync_wait_sec = 0` a slow cascade keeps the HTTP request open until it finishes, and a proxy may cut it with a `504` while the work carries on. Set `sync_wait_sec` below the shortest idle or request timeout between the client and the pod; the request then gets `202` and a receipt to poll. The `aorg deploy` templates set `sync_wait_sec = 25`; see the deploy guides for each platform's limit (`docs/deploy-aws.md`, `deploy-azure.md`, `deploy-gcp.md`, `deploy-kubernetes.md`).

**Visualizer.** With the inbox on, the UI's dispatch (`POST /api/dispatch` on `/ui` and in `aorg viz`, and the Python `AutoOrgVisualizerServer`) is admitted like any ingress request: it gets a lane, envelope-id dedup, and the depth limits. It still answers `202` at once with `{ correlationId, envelopeId, receiptId, status, lanePosition }` and reports progress over SSE (`run_started`, then `run_completed` with `ok`, `status`, `outcome`, `receiptId`). Route and limit refusals answer `422`/`429`/`503` and send `run_completed` with `ok: false`. An `ingress_queue` event (`{ depth, oldestAge, dead, lanes }`) is sent whenever the queue depth or oldest age changes; the UI shows it in the header.

**Behavior changes (the inbox is on by default).** Upgrading from a release with the synchronous path:
1. **Overload returns `429`/`503`** instead of waiting without bound: `429 lane_full` past `max_lane_depth` (1000) entries for one key, `503 scope_full` past `max_depth` (100000) per org, both with `Retry-After`. `503 inbox_unavailable` when the store cannot be written; the body says only "The inbox store is unavailable." and the exception goes to the log, trace (`org.ingress.admit`), and flight recorder (`INGRESS_STORE_ERROR`).
2. **A disconnected client no longer cancels processing.** The entry runs to completion; poll its receipt.
3. **Unknown and `External` targets return `404`** before anything is stored (unchanged since phase 0).
4. **Per-key order is FIFO** by admission, instead of whatever order the actor lock granted.
5. **About three small store writes per request** (admit, hand off, complete). On an idle lane the admitting pod dispatches inline. Negligible in memory, milliseconds on Postgres, Table, and Cosmos.
6. **Standalone hosts' `202` means "durably queued"**: `OrgHttpIngressHost` and Python `OrgHttpIngressServer` answer `202` + receipt as soon as the entry is admitted (no more 150 ms race), and wait for the terminal result only on `Prefer: wait=N`.
7. **Response bodies gain `receiptId`, `status`, and `outcome`**; the `200` body otherwise stays the same. Internal errors keep reading "Internal server error.".
8. **Behind a load balancer**, set `sync_wait_sec` (see above); the deploy templates do.

`inbox = "off"` restores the previous behavior. During a rolling upgrade old pods execute directly while new pods queue; correctness holds through actor locks and envelope dedup, and per-key FIFO holds once every pod runs the new version. New inbox tables, containers, and lanes are created at startup.

**Rendezvous.** Any pod dispatches any lane; actor turns are forwarded to the key's owner as before. Forwarded deliveries that only need the owner's commit (`receiverCommitOnly`) now return at that commit, report the outcome in `X-AutoOrg-Outcome`, and the owner delivers its own committed batch right away on its cascade pool instead of leaving it to the reaper. An entry is completed only once its cascade really drained, on whichever pod runs it:
- **`lane_release = "completed"`:** the root and every cascade hop are forwarded with `awaitCascade: true`, so each owner answers only after its own cascade (including hops it forwards on) drained. The lane is held, and the next entry waits, until then.
- **`lane_release = "handoff"` with a shared (`postgres`) inbox store:** a root owned by another pod is forwarded at receiver commit with `inboxRoot: true` (every hop of an inbox cascade also carries `inboxRootEnvelopeId` for output attribution), so the lane is released at the owner's commit. The ingress pod leaves the entry `handed_off`; the owner drains the cascade and then completes the shared entry with `outputsComplete = true`. A sync request keeps waiting for that completion. If the owner crashes, the handed-off sweep completes the entry with `outputsComplete = false`.
- **`lane_release = "handoff"` with a per-pod store (`in_memory`, `json_dir`):** the owner cannot reach the ingress pod's entries, so a forwarded root is awaited like `"completed"` (the lane is held until the owner's cascade drained).
- A local root's cascade is delivered with `awaitCascade: true` too, so hops forwarded to other pods finish before the entry completes.

Awaited forwards are bounded by `cluster_forward_timeout_sec`; set it above your longest cascade when the inbox runs on a rendezvous cluster. Outputs emitted on other pods reach a receipt only through a shared store, so use `postgres`, `azure_table`, or `cosmos` for clustered inboxes.

**Inbox in API mode (`--mode api`).** `[ingress]` is host-level: it comes from the server's `--bindings` file only, and deployed bindings that contain it are rejected (`422`). Every mounted org gets its own inbox and dispatcher, keyed by `orgId` on one store per `[actors]` backend (`NamespacedInboxStore` pins every operation to the org's scope), and disposed with the mount.
- Submissions use `POST /v1/orgs/{orgId}/ingress/{target}/{msgType}` with the appliance's response contract; bodies also carry `orgId` and `generation`. Receipts are `GET /v1/orgs/{orgId}/inbox/{receiptId}` (`Location` points there) with the same capability, signature, and read-credential rules; a receipt is found only through its own org's route. The admin endpoints live under `/v1/orgs/{orgId}/inbox` on the admin port.
- **Generation fencing.** Before every claim batch the dispatcher re-reads the registry record (`ClaimFenceAsync`). A newer generation, a status change, or a deletion skips the claim and re-mounts the org in the background, so no entry is claimed against a stale bundle even when a NOTIFY was dropped. Each entry is also preflighted again against the current bundle when it runs: a target an upgrade removed ends `failed(target_removed)` (`404`).
- **Pause.** A paused org's dispatcher stops claiming; entries already running finish. With `accept_while_paused = false` (default) ingress answers `503` as before. With `true` the request is admitted and answered `202` at once (sync callers too, because nothing drains while paused). `resume` drains the backlog in lane order.
- **Delete.** Open entries end `dead(org_deleted)` and the org's whole scope (entries, lanes, outputs, receipt secret) is purged, on every pod that had it mounted, after that pod's mount (dispatcher and engine) has stopped; a failed purge is retried by the reconciliation loop. The scope belongs to the deployment incarnation, so a new org deployed under the same id starts empty even before the old purge succeeds, and a late purge never touches it. Waiters on the deleting pod get `404` with `code: "org_deleted"`. A pod purges only after re-reading the registry under the org's mount lock and finding no record; the 5 s reconciliation never purges from its (possibly stale) org list alone, so an org deployed during a pass keeps its inbox.
- **Rendezvous.** `/internal/orgs/{orgId}/deliver` has the appliance's forwarded-root semantics (`awaitCascade`, `receiverCommitOnly`, `inboxRoot`): `lane_release = "completed"` waits for the owner's whole cascade, `"handoff"` with a shared `postgres` store lets the owner complete the entry, and per-pod stores wait.
- `/healthz` reports `ingress.inbox` summed across mounted orgs (`depth`, `dead`, the largest `oldestAgeSec`, running and paused dispatchers).

**Inbox on Orleans (`--cluster orleans`).** The store is a set of grains in the `AutoOrgStore` provider instead of `[actors]`, behind the same admission, response, receipt, and admin contract:
- `IIngressReceiptGrain` (`{scope}|{envelopeId}`) admits idempotently by body hash (`409` on a different body) and keeps the entry, payload included, and its status; it persists the entry before the lane admits it, and a retried submission of a still-queued entry completes the lane step. A reminder purges it after `dedup_retention_hours` (`dead_retention_hours` for dead entries). A small index grain maps receipt hashes to envelope ids.
- `IIngressLaneGrain` (`{scope}|{laneKey}`) holds the lane's FIFO, without payloads (so its state does not grow with payload size), and enforces `max_lane_depth` exactly. Its single activation stands in for the lane lease: it drains its own head through `OrleansOrgRouter.DeliverAsync`, retries with the same backoff and `max_attempts`/`on_poison` rules, and a durable reminder resumes the drain after a silo loss. Heads run under a per-silo capacity: at most `dispatch_concurrency` at once, and at most `[ingress.targets.X] max_concurrency` for target X; a lane waiting for a slot keeps its head. The lane waits `orleans_response_timeout_sec` (default 30 s) at a time for a head's result; a head still running after that stays leased and in place, and is never retried or overtaken while it runs. A finished head leaves the lane only after its receipt grain has durably recorded the final status (retried, and resumed by the reminder), and a cancelled entry stays as a marker until its receipt acknowledges the cancellation (the lane records it itself otherwise), so a receipt never stays non-terminal. It is `[Reentrant]` (admissions never wait behind a drain) with a local lock around state writes (a failed write restores the previous state), and placed on the admitting silo.
- A per-scope stats grain gives admission a soft `max_depth` (cached about once a second). It persists which lanes hold entries, so stats, the admin list, and `max_depth` survive its deactivation (lanes report their depths again). There is no grain per org on the request path.
- Agent targets still run in the silo's engine; lanes still apply to them, and an agent whose budget refuses the entry fails it (`422`, `budget_exceeded`). `External` emits from actor grains are appended to the output log in `DispatchOutboxItemAsync`, so receipts and sync `200` bodies list them. Each correlation's output grain has a retention reminder that prunes records older than `dedup_retention_hours` and clears the grain's state once its log is empty.
- **Lane release and `outputsComplete`.** A lane is released when the target grain call returns. For stateful actor grains (`OrgActorGrain`), `ReceiveEnvelopeAsync` returns at `WriteStateAsync` (receiver commit) and flushes `PendingOutbox` asynchronously on an interleaving grain timer, so actor emit cycles (`A→A`, `A→B→A`, and actor↔agent callbacks) never block until `ResponseTimeout`. Because descendants and external emits may still be running when the synchronous ingress reply returns, inbox receipts whose cascade can reach a stateful actor complete with `outputsComplete = false` (stateless actor and agent roots that cannot emit to stateful actors still complete with `outputsComplete = true`), and `lane_release` makes no difference on Orleans.
- The admin list returns open entries (from the lanes) and dead ones; other terminal receipts stay readable by receipt id until retention but are not listed. Stats are soft (`handedOff` is always 0).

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

- **Status codes:** `200` accepted; `400` malformed JSON; `401` invalid/missing HMAC signature or stale `X-AutoOrg-Timestamp`; `403` spoofed internal actor/agent/role/`__timer__`/`__reminder__` sender or forbidden `task` response message; `413` request body > 1 MiB; `422` schema/ACL/`ensures` violation; `503` org paused (`--mode api`).
- **Egress webhooks (`[server].egress_webhook_url`):** Dispatched post-commit as canonical snake_case JSON (`{ "org", "correlation_id", "sender", "msg_type", "payload", "timestamp" }`) with `X-AutoOrg-Signature: sha256=<hex>` when `egress_hmac_secret` is set and up to 3 exponential-backoff retries (shared by both Fabric and Orleans modes).

**Respond to a parked role task (`POST /v1/role-tasks/{taskId}/respond`):**

With an OIDC issuer or `jwt_hmac_secret` configured, send a bearer token for the task's role:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/role-tasks/rt_123/respond \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ENTRA_JWT" \
  -d '{ "response": { "approved": true }, "reason": "Verified receipt" }'
# -> { "resolved": true }
```

With only `admin_api_key` configured (no `role_task_hmac_secret` and no JWT issuer), send that key. `X-AutoOrg-Api-Key` and the `aorg_admin_session` cookie from `POST /ui/login` are equivalent:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/role-tasks/rt_123/respond \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ADMIN_API_KEY" \
  -d '{ "response": { "approved": true }, "reason": "Verified receipt" }'
# -> { "resolved": true }
```

With `role_task_hmac_secret` configured, the body includes `principal`, `response`, and `signatureHex` from `SignedRoleTaskVerifier`. A missing or invalid signature returns 403 (and an invalid response payload returns 400).

Sign responses for one task. Add `expiresAt` (Unix seconds) to the body and sign with `SignedRoleTaskVerifier.SignTask`, which covers the length-prefixed tuple `("autoorg.role_task.v1", org, correlationId, actorName, actorKey, roleName, taskName, boundHash, taskId, principal, responseSha256, expiresAt)` where `responseSha256` is the canonical SHA-256 of the validated response payload (`autoorg.role_task_response.v1`). `taskId` and `actorKey` come from the pending listing; a callback that names its task also sends them in the body. Such a signature answers that task only and is refused after `expiresAt`. Every resolved response's signature is recorded until its `expiresAt`, and reusing it returns 409, so a captured signature cannot resolve another task. The respond, callback, and Live Visualizer `POST /api/role-tasks/{taskId}/resolve` endpoints share this check; the task addressed in the URL supplies `taskId` and `actorKey`, so a signature for one task cannot resolve another. With `[actors] backend = "postgres"` the record is the shared `autoorg_consumed_role_task_signatures` table, so replay protection survives restarts and spans replicas. Other actor backends keep it in process memory: a restart forgets used signatures, and each replica tracks its own. Prefer short `expiresAt` windows there. Webhook mode lists each task under its own `taskId`; a callback that only names a `correlationId` resolves when exactly one pending task in it matches and returns 409 when several do.

`--cluster orleans` serves the same `GET /v1/role-tasks/pending` and `POST /v1/role-tasks/{taskId}/respond` with the same credential rules. A grain's `assign` parks the task in a cluster-wide inbox grain (`OrgRoleTaskGrain`, stored in the Orleans `AutoOrgStore` provider), and a validated response delivers the typed `task` response to the gated actor grain. `--role-tasks auto` responds to each task as soon as it is parked; `webhook` is rejected at startup when the spec has `task` declarations.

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
| `POST /v1/ingress/{target}/{msgType}` | Public (`:8080`) | Timestamped `X-AutoOrg-Signature` HMAC-SHA256 (`ingress_hmac_secret`) over method, path, sender, correlation id, idempotency key, timestamp, and body, with `ingress_max_skew_sec` (default 300s) against replay (see "Ingress request signing") + 1 MiB body limit (`413`) + internal principal/`__timer__`/`__reminder__`/`task` anti-spoofing (`403`) |
| `POST /mcp` | Public (`:8080`) | Only when `[mcp_server]` is configured. `Authorization: Bearer` `[mcp_server] token` and/or a verified JWT with `jwt_role` (the admin key and ingress HMAC are not accepted; open only on a loopback bind with no ingress/read auth configured) + `Origin` allow-list + 1 MiB body limit. Calls run the same anti-spoofing, ACL and inbox path as ingress with a fixed, configured sender per tool (section 9) |
| `POST /v1/role-tasks/{id}/respond` | Public (`:8080`) and Admin | `signatureHex` HMAC when `role_task_hmac_secret` is set. Otherwise a verified OIDC/JWT (`roles` claim, or `preferred_username`/`upn`/`email` matching `role_principal.<Role>`) when an issuer or `jwt_hmac_secret` is set. When neither is set, `admin_api_key` (`Authorization: Bearer`, `X-AutoOrg-Api-Key`, or the `aorg_admin_session` cookie). With none of those configured, accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`. A bind of `0.0.0.0`, `::`, or any other address returns 401 naming `admin_api_key`, `role_task_hmac_secret`, an OIDC/JWT issuer, or a localhost bind. The same handler serves both ports |
| `POST /v1/role-tasks/callback` | Public (`:8080`) and Admin | Role-task HMAC signature over the response body. Used by `--role-tasks webhook` |
| `POST /internal/deliver` | Admin (`:8081`) only | Mounted only with `--cluster rendezvous`; constant-time `X-AutoOrg-Cluster-Secret` (`--cluster-secret` / `AORG_CLUSTER_SECRET`, decoupled from `ingress_hmac_secret`). The server refuses to start rendezvous mode without the secret unless it is bound to loopback. Peers that hold the secret are trusted to forward envelopes from any sender, including actor-to-actor messages and `task` responses |
| `GET /v1/inbox/{receiptId}`, `GET /v1/orgs/{orgId}/inbox/{receiptId}` | Public (`:8080`) and Admin; only `GET` and only `rcpt_…` ids are public | The receipt id is the capability. With `ingress_hmac_secret`, also a signed GET (empty body) or the read credential. In API mode the receipt is found only through its own org's route |
| `GET /v1/inbox`, `GET /v1/inbox/stats`, `POST /v1/inbox/{id}/requeue`, `POST /v1/inbox/{id}/cancel`, `DELETE /v1/inbox/{id}`, and the same under `/v1/orgs/{orgId}/inbox` | Admin (`:8081`) only | Admin credential (`admin_api_key` or a JWT with `admin_role`); with neither configured, loopback binds only |
| `GET /openapi.json`, `GET /docs`, `GET /v1/orgs/{orgId}/openapi.json`, `GET /v1/orgs/{orgId}/docs`, `GET /v1/state*`, `GET /v1/memories/*`, `GET /v1/flights`, `GET /v1/role-tasks/pending`, `GET /ring`, `GET /ui`, `/ui/login`, `/api/bootstrap`, `/api/stream` | Admin (`:8081`) when `--admin-port` is set; otherwise the public port (401, not 404) | `admin_api_key` (`Authorization: Bearer <key>`, `X-AutoOrg-Api-Key`, or the cookie from `POST /ui/login`) **or** verified OIDC/JWT Bearer token. With no read-auth credential configured, anonymous access is accepted only when the listener and peer are loopback. |
| `POST /api/role-tasks/{taskId}/resolve` | Admin (`:8081`) when `--admin-port` is set; otherwise the public port | Visualizer response for in-process `interactive` tasks. Requires the admin write credential below, then the same credential rule as `respond`. Deferred inbox tasks are completed with `POST /v1/role-tasks/{id}/respond` |
| `POST /v1/memories/{name}/curate`, `/api/dispatch`, `/api/memory/{name}/curate`, `/api/role-tasks/mode` | Admin (`:8081`) only | Admin write credential: `admin_api_key` (`Authorization: Bearer`, `X-AutoOrg-Api-Key`, or the `aorg_admin_session` cookie) **or** a verified JWT whose `roles`/`role` claim contains `admin_role` (default `aorg-admin`). The ingress HMAC is not accepted. With no admin key and no JWT issuer, writes are accepted only when every listener is bound to loopback. `/api/dispatch` applies the same anti-spoofing as ingress (`403` for internal roles/actors/agents, `__timer__`/`__reminder__`, and `task` responses) |

All visualizer `POST /api/*` endpoints also require `Content-Type: application/json` (`415` otherwise) and refuse cross-origin browser requests (`403` when `Origin` does not match the request host or `X-Forwarded-Host`, or `Sec-Fetch-Site` is not `same-origin`/`none`). This blocks cross-site form and no-preflight `fetch` requests against the default local UI.

### Split public and internal/admin ports (`--admin-port`)

Pass `--admin-port 8081` (or `AORG_ADMIN_PORT=8081`) in production so Kestrel listens on two ports:
- **`:8080` (public data plane):** accepts only `/healthz`, `/mcp` (when `[mcp_server]` is configured; section 9), `/v1/ingress/{target}/{msgType}`, `/ingress/{target}/{msgType}`, `GET /v1/inbox/rcpt_…` and `GET /v1/orgs/{orgId}/inbox/rcpt_…` (receipt reads), `/v1/role-tasks/{id}/respond`, `/v1/role-tasks/callback`, and the `/v1/orgs/{orgId}/` forms of ingress, respond, and callback. Every other path returns `404 Not Found` on `:8080` **only when `--admin-port` is set**. The check is deny-by-default and runs on the normalized path (case-insensitive, empty `//` segments and a trailing `/` ignored), so `/v1/flights/` or `//ring` are refused like `/v1/flights` and `/ring`. Without `--admin-port`, those routes stay on `:8080` and return 401 until the caller sends the admin key. A browser `Accept: text/html` request to `/` or `/ui` is redirected to `/ui/login`. `POST /ui/login` checks the admin API key and sets `aorg_admin_session`, an HttpOnly, SameSite=Lax cookie for 12 hours. The cookie is not marked Secure, because the Launch Stack ALB is HTTP. Clients that do not send `text/html` still receive 401 JSON. `GET /v1/state` is the actors of the replica that handled the request when the process is not in a cluster.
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
| `POST /v1/orgs/{orgId}/pause` / `resume` | Admin (`:8081`) | Pause (`503` on ingress, or `202` buffering with the inbox and `accept_while_paused`) or resume an org across the cluster |
| `DELETE /v1/orgs/{orgId}` | Admin (`:8081`) | Unmount and remove an org from the registry. Open inbox entries end `dead(org_deleted)` and the scope is purged. For [conservation deployments](/verification/unbounded-proofs#cross-actor-conservation), HTTP 202 with `inboxPurgePending: true` means the record was removed but inbox cleanup still needs to finish. |
| `POST /v1/orgs/{orgId}/ingress/{target}/{msgType}` | Public (`:8080`) | Per-org external ingress with version fencing, 1 MiB body limit (`413`), anti-spoofing (`403`), and `{orgId}::` Rendezvous forwarding |
| `GET /v1/orgs/{orgId}/inbox/{receiptId}` | Public (`:8080`) and Admin | Per-org inbox receipt (unless `[ingress] inbox = "off"`) |
| `GET /v1/orgs/{orgId}/inbox`, `/inbox/stats`, `POST .../inbox/{envelopeId}/requeue\|cancel`, `DELETE .../inbox/{envelopeId}` | Admin (`:8081`) | Per-org inbox administration |
| `POST /internal/orgs/{orgId}/deliver` | Admin (`:8081`) | Internal Rendezvous peer forwarding per org (`X-AutoOrg-Cluster-Secret`) |
| `GET /v1/orgs/{orgId}/state` / `/state/{actor}/{key}` | Admin (`:8081`) | Inspect namespaced actor state for a single org |
| `GET /v1/orgs/{orgId}/memories/{storeName}` & `POST .../curate` | Admin (`:8081`) | Inspect and curate quarantined memory entries for an org |
| `GET /v1/orgs/{orgId}/flights` | Admin (`:8081`) | Per-org flight log |
| `GET /v1/role-tasks/pending` / `GET /v1/orgs/{orgId}/role-tasks/pending` | Admin (`:8081`) | Cross-org aggregated or single-org Role Task Inbox |
| `POST /v1/orgs/{orgId}/role-tasks/{id}/respond` | Public (`:8080`) and Admin | Same credential rule as appliance `respond`, including the localhost-only exception when no role task credential is configured. An unsigned response is checked against the host `[server]` credentials only; a deployment's own `admin_api_key` or JWT settings never authorize it. A deployment's `role_task_hmac_secret` still verifies signed responses for that org |
| `POST /v1/orgs/{orgId}/role-tasks/callback` | Public (`:8080`) and Admin | Webhook callback for one org. Requires a valid `autoorg.role_task.v1` HMAC signature |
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
- **Zero-downtime cluster convergence (`specs/tla/MultiOrgControlPlane.tla`).** `PostgresOrgRegistryStore` persists bundles in `autoorg_orgs` and broadcasts changes via PostgreSQL `LISTEN/NOTIFY` (`autoorg_registry_events`), paired with a 5-second background poll reconciliation loop and pre-turn `generation` fencing (`EnsureOrgFreshAsync`) so dropped notifications never leave a replica on a stale bundle. The model also covers the inbox: no queued entry is claimed while its org is paused or deleted or against a stale generation, a paused backlog is never lost and drains in order on resume, and a deleted org's inbox is purged. Each deployment has an incarnation (`OrgDeploymentRecord.Incarnation`, assigned at first deploy, kept across upgrades, pause, and resume, new after delete and redeploy; records from before it existed keep the bare org id), and each mounted org's inbox is scoped to it: a redeploy always starts with an empty inbox, whenever the old incarnation's purge runs, and a purge on one replica can never touch an incarnation another replica deployed since. A deleted incarnation's mount is disposed first (its dispatcher stops and in-flight work is awaited), then its inbox is purged; a failed purge is retried by the 5-second reconciliation loop until it succeeds (the retry list is per replica and does not survive a restart).
- **Distributed budget & thread serialization.** `PostgresDistributedBudgetLedger` (`autoorg_budget_ledger` + `autoorg_budget_reservations` `SELECT ... FOR UPDATE`) enforces cross-pod cost ceilings with conservative lease expiry (`specs/tla/DistributedBudget.tla`), and `IAgentThreadStore.AcquireDistributedLockAsync` acquires a Postgres `pg_advisory_lock` (`autoorg:thread:<agent>:<key>`) before mutating shared `[thread_field]` history (`specs/tla/ThreadAndQuarantine.tla`).

---

## 8. Sandboxed WebAssembly `extern` (`backend = "wasm"`)

Bind `.aorg` `extern` declarations to deterministic WebAssembly modules executed in-process inside a zero-capability, fuel-limited `Wasmtime` sandbox — no network hop, no filesystem/socket access, and full `.aorg` `ensures` postcondition rollback:

```toml
[externs.calc_discount]
backend = "wasm"
module = "./wasm/discount.wasm"
export = "calc_discount"   # optional; defaults to the extern name
fuel = 50000               # instruction fuel ceiling (aborts infinite loops cleanly)
```

Each invocation runs in a fresh `Wasmtime.Store` with zero WASI/host imports and strict fuel metering. If the WASM export returns a value that violates the `.aorg` `ensures` clause, `OrgStepKernel` rolls back the actor turn and returns `422 ENSURES_VIOLATION` with zero side effects.


---

## 9. Verified workflows as MCP tools (`[mcp_server]`)

`aorg-server` can expose chosen workflows of the org to existing agents (GitHub Copilot, Claude, VS Code, another AutoOrg org) as typed MCP tools. It is the inbound counterpart of `aorg mcp import` and `backend = "mcp"` tools, which let an org *call* MCP servers; nothing about those changes.

Each tool is one external route that a `verify` block already declares as an `input` (`input Employee: ExpenseClaim -> ExpenseGateActor`). A tool call is a normal ingress request: it runs the spoof guard, the target check, route ACL preflight, durable inbox admission (dedup, lanes, retries), the actor's contracts, `ensures`, budgets and approvals exactly as `POST /v1/ingress/{target}/{msgType}` does. The client never chooses the sender, the target, the envelope id or the correlation id, and it gets no access to raw `.aorg` tools, other messages or role-task responses. Irreversible tools still run only in the originating actor's post-commit outbox.

### Configure

```toml
[mcp_server]
token = "${AORG_MCP_TOKEN}"      # Bearer credential for MCP clients (>= 16 chars, not reused from [server])
# jwt_role = "aorg-mcp"          # or/also: accept a verified JWT with this role and a nonempty sub claim
# allowed_origins = ["http://localhost:6274"]   # browser Origins allowed to call /mcp (default: none)
wait_sec = 20                    # how long a call waits before answering with a receipt (0-300, default 20)
# enabled = false                # keep the config but turn the endpoint off

[mcp_server.tools.submit_expense_claim]   # MCP tool name: 1-64 of A-Z a-z 0-9 _ -
target = "ExpenseGateActor"
message = "ExpenseClaim"
sender = "Employee"                       # fixed identity of every call through this tool
title = "Submit expense claim"            # optional
description = "Submit an employee expense claim."   # optional
# destructive = false                     # MCP destructiveHint (default true)
```

Startup fails, and nothing is served, when:

- a tool's `sender: message -> target` is not an `input` of a `verify` block with at least one checked property, is refused by the ACL, names an internal role/actor/agent as sender, targets `External`, or uses a `File` message (use multipart HTTP ingress for files);
- `[ingress] inbox = "off"` (MCP needs receipts and dedup);
- `--proof-policy unsafe`, a `--bundle` without strict-formal admission, or `--role-tasks auto` is configured. Use a verified `--spec` for local development and keep human responses separate from the client;
- neither `token` nor `jwt_role` is set and the server requires ingress signatures or read credentials, or any listener is not loopback;
- `token` reuses a server or cluster credential, or `jwt_role` is set without a JWT issuer.

A `--watch` reload that removes a route also removes its tool. `[mcp_server]` is supported by the appliance (`--cluster none`, `rendezvous` and `orleans`); `--mode api` rejects it for now.

### Protocol

`POST /mcp` speaks MCP over stateless Streamable HTTP (protocol versions `2025-06-18`, `2025-03-26`, `2024-11-05`): `initialize`, `ping`, `tools/list` and `tools/call`, one JSON-RPC request per POST, answered with `application/json`. Notifications get `202`. There are no sessions and no server-to-client stream, so `GET`/`DELETE /mcp` return `405`. `/mcp` is on the public data plane (`:8080`) when `--admin-port` is set.

| Situation | Answer |
| :--- | :--- |
| Missing or wrong credential (the admin key is not accepted) | HTTP `401`, `WWW-Authenticate: Bearer` |
| `Origin` header not in `allowed_origins` | HTTP `403` |
| Unsupported `MCP-Protocol-Version`, batch, malformed JSON-RPC | HTTP `400` |
| Body over 1 MiB / not `application/json` | HTTP `413` / `415` |
| Unknown tool, non-object `arguments` | JSON-RPC `-32602` |
| Unknown method | JSON-RPC `-32601` |
| Arguments that do not match the message schema | Tool result, `isError: true`, `code: "invalid_arguments"` |

`tools/list` returns every configured tool with the message's JSON Schema as `inputSchema` (the same schema as `Msg_<Name>` in `/openapi.json`, plus an optional `idempotency_key`), and the built-in `autoorg_workflow_status` tool.

Every tool result carries `structuredContent` (and the same JSON as text):

| `status` | Meaning |
| :--- | :--- |
| `completed` | The entry finished and `outputs` lists every `emit … -> External` message of this call's own cascade (`outputs_complete: true`). Other requests that reuse its correlation id never appear |
| `awaiting_approval` | The turn committed and the workflow is parked on a role task; `pending_approvals` lists `role`, `task`, `requested_at`, `expires_at`. Only that role can answer, through the usual role-task endpoints |
| `pending` | Admitted but not finished within `wait_sec` |
| `incomplete` | The entry finished but not all of its outputs could be confirmed (see `outputsComplete` under "Durable ingress inbox", section 5); `outputs` may be partial and `outputs_complete` is `false` |
| `unknown` | The entry finished, but its outputs or pending approvals could not be read right now (`code: "status_unavailable"`); call `autoorg_workflow_status` again |
| `failed` | Ended `failed`/`dead`/`cancelled` (ACL, contract, `ensures`, budget, internal error); `isError: true` with `code` and `error` |
| `rejected` | Refused before admission (`lane_full`, `scope_full`, `idempotency_conflict`, `invalid_payload`, …); `isError: true`, `retry_after_sec` when the inbox gave one |

Admitted calls also return `receipt_id` and `correlation_id`; `pending` and `awaiting_approval` add a `next` hint. Call `autoorg_workflow_status` with `{ "receipt_id": "...", "wait_sec": 10 }` to follow the workflow until it completes; it reports outputs emitted after the approval too, because a deferred role task keeps the root envelope id of the request that parked it (also across SLA escalation, stalled-response recovery and Orleans), so the resumed cascade is still attributed to this call. Pending approvals are likewise only the ones this call's cascade parked. The status tool only knows receipts that were admitted through `/mcp` by the same caller (the same token, the same JWT subject, or the loopback client when there are no credentials) and a tool that still exposes the route. This provenance is recorded durably with the inbox entry at admission, so envelope ids are irrelevant: an HTTP ingress request that picks an `mcp_…` envelope id stays HTTP work, and any other receipt reads as `unknown_receipt`. If an idempotency key maps to an envelope that plain HTTP ingress already admitted, the call is refused with `idempotency_conflict` rather than adopting that work.

Retries: send the same `idempotency_key` argument (or, if omitted, an `Idempotency-Key` header) with the same arguments to get the same receipt during inbox retention. Object member order does not matter. Keys must be nonblank strings of at most 200 characters and are scoped to the tool and authenticated caller. Without a key every call is a new envelope.

### End-to-end example

`examples/learning-curve/aorg.mcp.toml` exposes Level 02's verified expense route:

```bash
aorg-server --spec examples/learning-curve/02-human-gate.aorg \
  --bindings examples/learning-curve/aorg.mcp.toml --mock-tools

curl -sS http://127.0.0.1:8080/mcp -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"submit_expense_claim","arguments":{"claim_id":"C-9","amount_usd":300}}}'
# -> result.structuredContent: { "status": "awaiting_approval", "receipt_id": "rcpt_…",
#      "pending_approvals": [{ "role": "FinanceLead", "task": "ApproveExpense", … }], "outputs": [], "next": "Call autoorg_workflow_status …" }

# FinanceLead approves through the approval inbox (UI, signed respond, or JWT), never through MCP:
curl -sS http://127.0.0.1:8080/v1/role-tasks/pending
curl -sS -X POST http://127.0.0.1:8080/v1/role-tasks/<taskId>/respond -H 'Content-Type: application/json' \
  -d '{"response":{"approved":true},"principal":"cfo@corp"}'

curl -sS http://127.0.0.1:8080/mcp -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"autoorg_workflow_status","arguments":{"receipt_id":"rcpt_…"}}}'
# -> { "status": "completed", "outputs": [{ "sender": "ExpenseGateActor", "msgType": "ExpensePaid", "payload": { "claim_id": "C-9", "amount_usd": 300 } }] }
```

A claim of $50 or less answers `completed` with the `ExpensePaid` output in the same call.

### Client setup

VS Code / GitHub Copilot (`.vscode/mcp.json`):

```json
{
  "inputs": [{ "id": "aorg-token", "type": "promptString", "description": "aorg-server MCP token", "password": true }],
  "servers": {
    "expenses": {
      "type": "http",
      "url": "https://expenses.example.com/mcp",
      "headers": { "Authorization": "Bearer ${input:aorg-token}" }
    }
  }
}
```

Claude Code: `claude mcp add --transport http expenses https://expenses.example.com/mcp --header "Authorization: Bearer $AORG_MCP_TOKEN"`.

Another AutoOrg org: declare the binding, then let `aorg mcp import` generate the `.aorg` tool declaration from `tools/list` (see [CLI](/cli)):

```toml
[tools.Expenses]
backend = "mcp"
transport = "http"
url = "https://expenses.example.com/mcp"
header.Authorization = "Bearer ${AORG_MCP_TOKEN}"
```

```bash
aorg mcp import --bindings aorg.prod.toml --tool Expenses -o expenses.aorg
```

Because the exposed tools carry `destructiveHint`, they are imported as an irreversible tool, so the calling org only invokes them from its post-commit outbox. Its effect idempotency key travels as `Idempotency-Key`, so a retried call is applied once.

Put TLS in front of `/mcp` as for ingress (section 6). Leave `allowed_origins` empty unless a browser-based client needs it.
