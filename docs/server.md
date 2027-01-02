---
title: No-Code Server (aorg-server)
description: Run any .aorg spec or sealed .orgir.json bundle in Appliance Mode without writing host code, with declarative HTTP/MCP/CLI tools, HTTP extern functions, live Visualizer UI, and Rendezvous or Microsoft Orleans horizontal scaling.
---

# No-code server (`aorg-server`)

`aorg-server` (`src/maf/AutoOrg.Server`) is a turnkey `.NET 10` server binary and chiseled container image that hosts any `.aorg` source file or sealed `.orgir.json` `OrgBundle` without writing C# or Python host code.

It bundles the `.aorg` compiler and verifier, `OrgFabricEngine`, Microsoft Orleans 10.4.2, `OrgClusterRouter`, declarative `http`/`mcp`/`cli` tools, HTTP and WebAssembly `extern` dispatch, PostgreSQL and local persistence, OpenTelemetry OTLP export, HMAC ingress/egress, a Role-Task Inbox, an inbound `[mcp_server]` gateway, and the live Mission Control / Visualizer UI.

## Server guide index

| Page | Topics covered |
| :--- | :--- |
| **Overview & Appliance Mode** *(this page)* | Install `aorg-server`, local `--spec --watch` runs, Mission Control UI, production `--bundle` appliance mode, and the chiseled container image. |
| [Declarative Bindings & WebAssembly Externs](/server/bindings) | `aorg.<env>.toml` bindings for `[actors]`, `[memories]`, `[tools]`, `[externs]`, `[server]`, `[ingress]`, and sandboxed Wasmtime `backend = "wasm"` externs. |
| [HTTP API, Ingress & Durable Inbox](/server/http-api) | Spec-aware OpenAPI 3.1, HTTP endpoints, canonical HMAC ingress signing, `[files]` multipart attachments, admission control, durable inbox & receipts, and role-task response examples. |
| [Clustering & Security](/server/clustering-and-security) | `--cluster none \| rendezvous \| orleans`, Orleans storage providers, Kubernetes deployment, `--admin-port` isolation, endpoint security matrix, and `NetworkPolicy`. |
| [Multi-Org Control Plane (`--mode api`)](/server/multi-org) | Hosting multiple `.aorg` orgs on one server, org registries (`--registry-dir` / Postgres), `/v1/orgs/*` endpoints, zero-downtime upgrades, and tenant isolation. |
| [Verified Workflows as MCP Tools (`[mcp_server]`)](/server/mcp) | Exposing verified ingress routes at `POST /mcp` over stateless Streamable HTTP, `autoorg_workflow_status`, and VS Code / Claude Code / AutoOrg client setup. |

To let an AI app such as Claude Desktop build and run organizations on your computer, see [Use aorg from your AI app](/ai-apps) (preview).

---

## Install `aorg-server` and run locally with live UI

::: code-group
```bash [macOS or Linux (Homebrew)]
brew install autonomous-organization/tap/aorg-server
```

```powershell [Windows (Chocolatey)]
choco install aorg-server --pre
```
:::

Using winget, Scoop, `.NET` global tools, Docker, GitHub Releases archives, or building from source? See [Other install methods](/installing-other). To skip installing globally from a local clone, replace `aorg-server` below with `dotnet run --project src/maf/AutoOrg.Server --`.

To update later, run `brew upgrade aorg-server`, `choco upgrade aorg-server --pre`, or `aorg-server upgrade` (for standalone binaries and `.NET` global tools).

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

For the [MicroSaaS live portal](/micro-saas-company), run `python examples/MicroSaaSCompany/demo.py` instead. It starts the appliance with example-specific model drivers and declarative HTTP bindings, plus the local services that receive those calls.

Other examples (`SimpleSupportDesk`, `MiniSoftwareFactory`, `GitHubSoftwareFactory`, the MicroSaaS console runners, `SalesOrg`, `SocialGraph`, `ExternContractGate`, `SelfTuningFraudDesk`, `TutorialVideoStudio`, `EnterpriseOrderFlow`, and `learning-curve/02..06`) declare `tool` or `extern` handlers implemented in C#/Python. Pass `--mock-tools` to run them in vanilla `aorg-server` with stubbed tools/externs, or bind those tools/externs declaratively in TOML ([Declarative bindings](/server/bindings)).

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

**Inbox** puts actionable role tasks with the earliest deadlines first. Search by actor, key, task ID, task name, role, or correlation ID. Filter by role or **Ready for review**. The browser displays 25 summaries per page and renders schema-driven response forms for the selected task. It fetches successive pages of the pending list for search and sorting. Standalone visualizers that advertise `roleTaskQueue` serve task updates at `GET /api/role-tasks/pending` without sending the flight log or the full organization state.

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

---

## Server plugins {#distributing-trusted-messaging-plugins}

`aorg-server` ships nine portable ZIP packages inside the server. Run
`aorg-server plugin list --bundled` to inspect their IDs, versions and exports.
The standalone executable, .NET tool and container carry the same packages.
The appliance reads manifests at startup and extracts selected packages to
private temporary directories. Allow space in the system temporary directory.
The server never downloads plugins at startup.

| Bundled package | Exports |
| --- | --- |
| `local` | In-memory, JSON KV, hash-chained log, artifact directory, local embedding index and Git graph memory. JSON directory actor, inbox, reminder and thread stores. Local files and local-directory sandbox. |
| `postgres` | Actor, inbox, reminder and thread stores, `postgres_kv` and `postgres_log` memory, and `storage:postgres` for the control plane and hosted profile. |
| `docker` | Docker sandbox with `docker` and `oci` names. |
| `foundry`, `bedrock`, `vertex`, `openrouter`, `github-copilot`, `copilot-sdk` | One model driver per package. The two Copilot binding names are `github_copilot` and `copilot_sdk`. |

Installed and bundled plugins share the same manifest checks, assembly loader,
registration checks and provider registry. Selecting an export loads the whole
package. The local package supplies default memory. The server reserves bundled
IDs and export names. Use `plugin verify --all` to load all bundled and installed
packages, including those absent from the current bindings.

Every export must have one owner across the whole catalog. Installation rejects
a duplicate even if a different package ID or different capitalization is used.
You can install dependencies in any order. Run `plugin verify --all` after
installation to check for missing dependencies and cycles before startup.

See [plugin troubleshooting](#troubleshoot-a-server-plugin) if installation, verification or startup fails.

### Check a deployment before startup

Use the same server build, plugin directory and environment variables as the target deployment.
For a reproducible plugin directory, [restore a reviewed lockfile](/sdk/plugin-lockfiles) first.

```bash
aorg-server plugin inspect local
aorg-server plugin dependencies
aorg-server plugin verify --bindings aorg.prod.toml
aorg-server plugin doctor
```

- `inspect <id>` prints the manifest as JSON. `dependencies` prints the catalog in load order, with each dependency and its owner. Both read metadata without running plugin code.
- `verify --bindings` resolves providers from one bindings file. It lists required exports, built-in fallbacks, optional capabilities, default memory and transitive dependencies. For example, `memory:foundry_embeddings` also selects `model:foundry`. An explicit `ingress.inbox = "on"` requires the configured actor backend's inbox. Missing requirements fail together. The command runs registration for the selected packages. It does not validate a spec, open stores or test credentials.
- `doctor` checks the entire catalog, runs registration and reports registration times. Like `verify`, it executes trusted code and exits without starting lifecycle resources. Run it on the deployment host to catch packaging or compatibility failures.

### Monitor server plugins

In Mission Control, open **Cluster** to see the local server's packages, versions, sources, declared exports and dependencies. Discovery includes this report for callers with admin write access on UI-enabled API, appliance and control hosts. Hosted and desktop profiles omit it. An inactive package is present in the catalog but was not selected. Startup time sums the package's lifecycle start calls. Registration time includes loading the assembly and checking its registered exports.

A plugin can implement `IPluginHealth` on a registered lifecycle resource. Return a cached `PluginHealth` value without doing I/O. Mission Control shows the worst reported status, treats a throwing probe as unhealthy and displays **Unreported** when no status is known. This signal does not gate readiness.

Subscribe to the `AutoOrg.Server.Plugins` .NET meter for `autoorg.plugin.duration` (milliseconds for registration and startup) and `autoorg.plugin.failures` (count). Use the `plugin` and `phase` tags to locate problems. The report excludes settings, paths and exception text.

### Building a minimal server

Provider projects are build inputs for the bundled ZIPs. The server loads their
implementations through shared contracts. PostgreSQL owns its database driver,
connection pools, migrations, registry, task and signature stores, and hosted
accounts and history. Orleans obtains its ADO.NET driver from the package.

To omit every embedded plugin, run
`dotnet publish src/maf/AutoOrg.Server -p:BundleServerPlugins=false -o out/minimal`.
A basic actor-only appliance can run with in-memory state. Install the required
packages in the host plugin directory for additional capabilities. The default hosted allowlist
uses OpenRouter and GitHub Copilot. The hosted profile uses PostgreSQL by default. An administrator can
select another [hosted storage provider](/sdk/storage-plugins) with
`AORG_HOSTED_STORAGE`. Keep the selected packages available when customizing the bundle.

### Optional packages

| Install by ID | Capabilities |
| --- | --- |
| `amqp`, `aws`, `azure-storage`, `kafka` | Messaging transports. Every broker binding needs its package. |
| `pgvector` | PostgreSQL semantic memory (`postgres_pgvector`). |
| `azure` | Azure Table persistence and memory, Blob files and memory, Azure Container Apps sandbox. Azure queues use the separate `azure-storage` transport. |
| `cosmos` | Cosmos actor, inbox, reminder, thread and KV memory stores. |
| `s3`, `gcs` | Object storage for files. |
| `daytona`, `e2b`, `kubernetes` | Sandbox providers. Use `k8s_agent_sandbox` in bindings for Kubernetes. |

### Choosing plugins for each host

All modes load embedded and installed packages through the same loader.
Plugins execute with the server's permissions. Only install trusted code.
Stop the server before changing its plugin directory. Keep identical packages
and operator settings on every replica. Bundled packages update with the server.

Set `AORG_PLUGIN_DIR` or pass `--plugin-dir` at startup. Only the operator or
desktop owner should have write access to this directory. Each host has its own
registry. A deployment can select providers in bindings but cannot install
packages, change registries, or select another plugin directory.

| Host | Who selects capabilities |
| --- | --- |
| Appliance | The operator supplies one organization's bindings. The loader opens packages selected by those bindings. |
| API | The operator installs packages. Authorized deployers select providers per organization from the startup registry. |
| Desktop | The owner installs packages. Drafts retain local memory and simulated tools. Live bindings take effect through the existing approval flow. Set `AORG_PLUGIN_DIR` before `service install` to persist the directory. |
| Hosted | The administrator installs packages and chooses tenant-visible exports. Host storage and infrastructure stay under administrator control. |

```sh
aorg-server --mode api --plugin-dir /srv/aorg/plugins
aorg-server --profile desktop --plugin-dir "$HOME/.aorg/plugins"
# With the usual hosted PostgreSQL, encryption and OIDC settings in place
export AORG_HOSTED_PLUGIN_EXPORTS=model:openrouter,model:github_copilot,memory:board_kv
export AORG_HOSTED_MEMORY_ROOT=/srv/aorg/tenant-memory
aorg-server --profile hosted --plugin-dir /srv/aorg/plugins
```

`AORG_HOSTED_PLUGIN_EXPORTS` replaces the default tenant selection of
`model:openrouter,model:github_copilot`. Use `none` to disable tenant choices.
Unknown exports and unsupported kinds fail startup. An approved model must
implement `IModelConnectionProvider` and use the restricted HTTP client.
Organizations still need their own credentials. Installing a package alone
grants tenants no additional permissions.

For hosted memory, a live binding may specify only `backend` under each
`[memories.Name]`. The host derives a store identifier from the organization
incarnation and memory name. If configured, the absolute `AORG_HOSTED_MEMORY_ROOT`
supplies a separate path below that root for each store. Use providers that
honor these identifiers and support your replica topology. Tenants cannot pass
paths, connection strings or scope overrides. Unspecified stores keep their
host-managed storage defaults. Hosted broker connections, sandbox settings
and infrastructure bindings remain unavailable to tenants.

### Pull from GHCR or your own registry

Install [ORAS 1.3](https://oras.land/docs/installation) on the machine doing
the installation. For private repositories, use `oras login <host>` with a
read-only registry credential. ORAS uses its configured credential store.
Get the SHA-256 of the **ZIP layer** from trusted release records. The manifest
digest printed by `oras push` identifies a different object.

```sh
export AORG_PLUGIN_DIR="$HOME/.aorg/plugins"
version=$(aorg-server --version | awk '{print $2}')
# Use the verified SHA256SUMS.txt from the matching GitHub release.
checksum=$(awk -v file="aorg-plugin-kafka-$version.zip" '$2 == file {print $1}' SHA256SUMS.txt)
aorg-server plugin pull kafka "$version" --sha256 "$checksum"
aorg-server plugin verify --all
```

The default prefix is `ghcr.io/danielgerlag/auto-org/plugins`. Override it with
`AORG_PLUGIN_REGISTRY` or append `--registry registry.example.com/team/plugins`
before `--plugin-dir`. The CLI resolves `<prefix>/<id>:<version>`, checks the
layer digest, downloads that blob by digest, and checks the ZIP, ID and version
before installing. It never retries against a different registry.

### Plugin resource ownership

Keep registration free of side effects. The verification command registers
providers without starting their resources. For resources shared by one server
host, such as a worker or connection pool, implement
`AutoOrg.Plugin.Sdk.IPluginLifecycle` and call `registrar.RegisterLifecycle(resource)`
during registration. The server calls `StartAsync` in registration order and
`StopAsync` in reverse order after consumers shut down. Startup failure also
stops the resource whose start failed. Handle partial initialization and honor
the shared five-second cancellation budget on shutdown. Store error classifiers
must work even before startup completes and after cleanup, when the server
decides whether to retry a failed startup.

Keep organization-specific resources in factories. Each host registers fresh
providers, but the process reuses loaded assemblies across startup attempts.
Avoid mutable static state. Restart the process to replace a package.
Assembly loading separates dependencies only. Keep untrusted code outside the
server process and use a separately isolated service when needed.

### Build a memory plugin

The [memory example](https://github.com/danielgerlag/auto-org/tree/main/examples/MemoryPlugin)
implements `IAutoOrgPlugin` from `AutoOrg.Plugin.Abstractions`. It registers a
KV store with a site-specific directory layout. In your bindings use:

```toml
[memories.Board]
backend = "board_kv"
path = "data/boards"
```

From the repository root, build and publish a private artifact:

```sh
python3 scripts/package_server_plugin.py examples/MemoryPlugin/MemoryPlugin.csproj \
  --id board --version 1.0.0 --entry-type Example.BoardPlugin --export memory:board_kv \
  --schemas examples/MemoryPlugin/schemas.json
export AORG_PLUGIN_REGISTRY=registry.example.com/team/plugins
(cd dist-release && oras push "$AORG_PLUGIN_REGISTRY/board:1.0.0" \
  --artifact-type application/vnd.autoorg.plugin.v1 \
  aorg-plugin-board-1.0.0.zip:application/vnd.autoorg.plugin.v1+zip)
# Use the trusted ZIP hash printed by the packager.
aorg-server plugin pull board 1.0.0 --sha256 "$BOARD_ZIP_SHA256"
aorg-server plugin verify --all
```

Use `aorg-server plugin schema memory:board_kv` to print the optional JSON
Schema for tooling without executing plugin code. Schema keys must match
declared exports. Keep the whole manifest within 16 KiB. Providers validate
their own options when opening.

Register factories during startup. Open stores when the host calls the factory.
The memory broker still manages access, upgrades, retirement and disposal.
The backend implements `IMemoryStoreBackend`, including staging and curation.
See the [server plugin SDK](/sdk/server-plugins) for `dotnet new autoorg-plugin`,
typed registrars and conformance checks.

Use a matching server SDK version. The registration assembly shares the
runtime's domain types, so test compatibility before upgrading.

For a [worked model plugin example](/sdk/server-plugins#package-a-model-provider), build the GitHub Copilot factory and verify it on a minimal server.

For model-only plugins, `--entry-type` can name a public `IOrgModelDriverFactory`.
A factory may also implement `IModelAuthenticationProvider` for configuration
validation, `ISandboxCredentialProvider` for sandbox credentials, or
`IModelConnectionProvider` for connection probes and host-supplied HTTP clients.
`IModelSignInProvider`, `IModelCatalogProvider` and `IModelPricingProvider` expose
interactive sign-in, catalog URLs and price parsing. These interfaces live in
`AutoOrg.Runtime.Maf`. Implementing them does not change the hosted allowlist.

For an interactive bearer-key connection, implement
`IModelKeyConnectionProvider` and return a `ModelKeyForm` with a display label
and default agent model. Supply a judge model only if the driver supports judges.
The owner page and `connect_model` list these forms by provider name. The
built-in GitHub Copilot driver retains its `copilot` connection name.
The names `copilot`, `api_key` and `openrouter` are reserved for existing flows.

The host probes the provider's fixed `DefaultEndpoint` with the owner's key
and requires a successful response before saving it. Drivers receive
`api_key` and `endpoint` settings. Use the host-supplied HTTP client and
support metered chat without built-in tools. Hosted forms are filtered by
`AORG_HOSTED_PLUGIN_EXPORTS`. Owner approval still applies to live changes.

Control-plane packages implement `IAutoOrgPlugin` and call
`ServerProviders.RegisterStorage` with an `IControlPlaneStorage` implementation.
The store and hosted contracts live in `AutoOrg.Plugin.Abstractions`.
Implement `IStorageCapabilities` to advertise [registry, task, ledger and hosted
storage operations](/sdk/storage-plugins).
Storage and sandbox packages can implement `IRuntimePlugin` from `AutoOrg.Runtime`.
Repeat `--export kind:name` for every registration. Supported kinds are
`memory`, `model`, `sandbox`, `actor`, `inbox`, `reminder`, `thread`, `file`, `storage`
and `messaging`. A persistence package can supply several factories under one
backend name. Declare each separately. Schema 2 manifests select packages
by the configured bindings. The host compares actual registrations with the
declared set. All packages require schema 2 and explicit exports.

If one export needs a capability from another package, repeat
`--require EXPORT=DEPENDENCY` for each dependency. For example,
`--require memory:postgres_pgvector=model:foundry` adds this optional field to
`plugin.json`.

```json
{
  "requires": {"memory:postgres_pgvector": ["model:foundry"]}
}
```

Use the exact spelling of the target export. In appliance mode, selecting an
export also selects its transitive dependencies. Other exports in the same
package are registered but do not activate additional dependencies. Full
catalog loads, including API mode and `verify --all`, follow every dependency.
The server resolves the graph before registration and registers dependencies
first. Dependencies cannot target the same package. Older schema 2 servers
reject the new field, so upgrade the server before installing such packages.

`plugin list` checks installed package metadata without executing factories.
`plugin verify --all` loads every installed package and checks registrations,
including unselected ones. It does not open broker connections or exercise
every native library. Use integration tests for those checks.

### Download the ZIP for offline installation

Run `aorg-server --version` and open the matching [GitHub release](https://github.com/danielgerlag/auto-org/releases).
Download `SHA256SUMS.txt` and the ZIP for your provider. For example, to get Kafka
with the GitHub CLI, run this in an empty directory:

```sh
version=$(aorg-server --version | awk '{print $2}')
archive="aorg-plugin-kafka-$version.zip"
gh release download "v$version" --repo danielgerlag/auto-org \
  --pattern "$archive" --pattern SHA256SUMS.txt
```

For another broker, replace `kafka` in the filename with `amqp`, `aws`, or
`azure-storage`. Use the ZIP from the same release as the server. The server
checks the plugin contract, not whether the two release numbers match.

### Install and check the result

Plugins run with the server's permissions. Only install code you trust.
Stop the server before changing its plugin directory. Use a directory that
only administrators can write to and that the server can read.

Before you run these commands, verify `SHA256SUMS.txt` against your trusted
release or deployment records. The `awk` command looks up the expected hash
by filename. The installer checks the ZIP against that hash.

```sh
export AORG_PLUGIN_DIR="$HOME/.aorg/plugins"
checksum=$(awk -v file="$archive" '$2 == file {print $1}' SHA256SUMS.txt)
aorg-server plugin install "$archive" --sha256 "$checksum"
aorg-server plugin list
```

For Kafka, look for `kafka`, the version, and `AutoOrg.Messaging.Kafka.dll`
on one line. That confirms installation, not a connection to the broker.
Next, [start the server with your bindings](#running-broker-bindings).

::: details Replace or remove a plugin
Only one version of each plugin can be installed in a directory. To upgrade
without losing the old version, install the replacement in a new directory
alongside any other plugins you need. Point the server at that directory
when you restart it. Switch back to the old directory to roll back.

To remove Kafka from the current directory, stop the server and run
`aorg-server plugin remove kafka`. Remove Kafka bindings before restarting without the package. Keep the original ZIP and checksum.
`plugin list` reads package metadata but doesn't recheck the installed files.
:::

::: details Include Kafka in a container image
Rename the downloaded ZIP to `kafka.zip` and put it beside this Dockerfile.
Replace `<trusted-sha256>` with the verified digest. Set the `SERVER_IMAGE`
build argument to `ghcr.io/danielgerlag/aorg-server@sha256:<digest>` so both
stages use the same server image.

```dockerfile
ARG SERVER_IMAGE
FROM ${SERVER_IMAGE} AS install
COPY kafka.zip /tmp/provider.zip
RUN ["dotnet","aorg-server.dll","plugin","install","/tmp/provider.zip","--sha256","<trusted-sha256>","--plugin-dir","/tmp/plugins"]
FROM ${SERVER_IMAGE}
COPY --from=install --chown=0:0 /tmp/plugins /opt/auto-org/plugins
ENV AORG_PLUGIN_DIR=/opt/auto-org/plugins
```
:::

### Troubleshoot a server plugin

Run these checks with the same server binary and plugin directory as the
service. Set `AORG_PLUGIN_DIR` to the parent of the installed package
directories. A shell export only affects processes started from that shell.

```sh
aorg-server --version
aorg-server plugin list --bundled
aorg-server plugin list --plugin-dir "$AORG_PLUGIN_DIR"
```

The lists show package IDs, versions and metadata. Check both lists before
installing a replacement. Once you trust every package in the directory, run
`aorg-server plugin verify --all --plugin-dir "$AORG_PLUGIN_DIR"`. This executes
registration code for the entire catalog, including packages your current
bindings leave unused.

| Symptom | What to check |
| --- | --- |
| `Plugin archive SHA-256 mismatch` | Stop the install. Match the exact ZIP filename and version to a trusted release checksum. Download the archive again if needed. Never substitute the digest of a suspect download. |
| `already installed`, `Duplicate plugin id` or an export `conflicts between` packages | Each ID and export needs one owner. Changing the package ID alone cannot fix an export collision. Use the bundled provider or prepare a clean directory with one compatible package per export. |
| `Invalid or incompatible plugin manifest` or an unknown `requires` field | Check the server version and rebuild against matching runtime packages. The loader expects schema 2 and contract 1. Upgrade older servers before installing packages with dependency declarations. |
| `requires missing export` | Install the package that owns the named capability. Check the exact spelling and case of the dependency, then verify again. |
| `Plugin dependency cycle blocks` | Inspect the listed manifests' `requires` entries. Follow the links between packages and remove the circular requirement in the source packaging configuration. Rebuild the affected packages. |
| `Unexpected plugin exports` | Compare the registrations in the entry type with every `--export` flag, including case. For a model factory, the export is `model:` followed by its `Name`. |
| Verification passes but a hosted model form is missing | Check that the factory implements `IModelKeyConnectionProvider` and that the administrator allows its export. Setting `AORG_HOSTED_PLUGIN_EXPORTS` replaces the defaults. Restart the service after changing its environment. |
| Verification passes but the provider fails at startup | Verification skips resource startup and live connections. Check the binding's provider name, credentials and service connectivity. Inspect the first startup error before changing retry settings. |

For an upgrade, keep the old directory intact. Verify the replacement
directory with the target server, restart with the new directory and exercise
a real binding. If it fails, switch back to the previous server and plugin
directory together. See [installation and rollback](#install-and-check-the-result).

## Running broker bindings

For external plugins, set
`AORG_PLUGIN_DIR` in the service environment. An `export` in your terminal
only applies to processes you start from that shell.

For example, with Kafka running and the topics from the
[orders walkthrough](https://github.com/danielgerlag/auto-org/tree/main/examples/EventDrivenOrders#send-your-own-order)
created, run this from the repository root:

```sh
aorg-server --spec examples/EventDrivenOrders/orders.aorg \
  --bindings examples/EventDrivenOrders/bindings/kafka.toml
```

You can also append `--plugin-dir <directory>` to the server or plugin
commands. It overrides `AORG_PLUGIN_DIR`. Point it at the parent directory
(`$HOME/.aorg/plugins`), not the `kafka` subdirectory.

A missing configured directory or malformed manifest stops startup. Appliances load selected packages. API, desktop and hosted servers load the full
operator catalog at startup so later deployments can use it.
Restart after changing packages or routes.

A failed consumer stops the appliance by default. For optional inputs,
use `--input-failure orders=restart` to retry the input loop after 1, 2, 4
seconds and so on up to 60 seconds, or `--input-failure orders=degraded`
to leave it stopped. Repeat for each input. Other inputs keep running.
`/healthz` reports `unavailableInputs` during backoff or while an input is
stopped. Monitor that count separately from process liveness. Restart
reuses the existing connection and requires a provider that can run again.

Use persistent storage on Fabric (`json_dir` is single-writer) or a durable Orleans
provider. Install the same packages and routes on every replica. API and live
desktop organizations can supply their own broker bindings. Each mount retries
failed inputs independently, stops consumption on pause, and resumes it on
activation. Use separate broker destinations or consumer groups for organizations
that should receive independent copies. `--input-failure` applies to appliances. Inputs require an enabled durable ingress inbox.
Only stateful actors can emit a bound output to `External`; agents and stateless actors
do not have a durable outbox. They can send to a stateful actor instead.

**Settlement:** A filtered input is acknowledged without dispatch. Otherwise, the host
validates the external sender, route and payload and acknowledges only after inbox admission
or a matching duplicate. Invalid deliveries and conflicting reuse of an ID are rejected;
capacity, storage and shutdown failures are retryable. Deduplication uses the organization,
connection, input name and stable broker ID, subject to inbox retention.

**Scale-out:** Use a competing-consumer group or shared subscription, not a separate
subscription per replica. Replicas must share the same organization, connection and input
names, mappings, durable multi-writer inbox and coordinated actor storage. Local JSON
directories and SQLite files are not a shared cluster store. Both SDKs compare the canonical
mapped inbox envelope, so JSON field order does not matter but a changed payload or
correlation ID under the same identity conflicts. Use stable metadata in mapping rules.
Inbox FIFO is by admission order within a serialized receiver lane, not global broker
order. For per-key ordering, partition or group by receiver key and serialize admission
for each key, including retries. Concurrent lanes and output destinations can finish in
different orders.

**Delivery is at least once.** Every matching output must confirm before the actor's
outbox advances. A partial failure or crash can repeat even confirmed destinations.
Deduplicate on the stable per-output broker ID. Normal outbox retry and dead-letter
policies apply. Drain pending work before renaming or removing routes; retries use
the current bindings, not a saved copy of the old configuration.

**Embedded runtimes:** LangGraph discovers installed `autoorg.messaging` entry points
from the same bindings when constructing the engine. Call `engine.close()` on shutdown.
The Python messaging host allows three seconds for consumers and publications to drain.
If a synchronous send is still blocked, it stops waiting for confirmation and leaves
the batch pending. The driver may still complete in the background, so a retry can
duplicate the send. Inbox logging remains attached through any delivery already
recording its result. Providers should set network timeouts and tolerate `close()`
during an outstanding send.
For .NET, pass `MessagingProviders.Discover` the trusted provider assemblies, then
`await MessagingHost.OpenAsync(bundle.Spec, config.Messaging!, factories)` and pass the
result as the first argument to `OrgFabricEngine` before recovery. Start a durable `IngressInbox`
with `recoverOutboxes: true` and run `host.RunAsync(inbox, cancellationToken)` for inputs.
If you omit the inbox for output-only use, run periodic outbox recovery yourself.
Cancel and await consumers before disposing the inbox, engine and finally the messaging host.

## Production appliance mode (`--bundle`)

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
