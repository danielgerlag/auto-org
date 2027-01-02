---
title: Runtimes & Providers Overview
description: Run a verified OrgBundle on aorg-server, .NET 10 (MAF and Orleans), or Python 3.12 (LangGraph and Deep Agents) across Foundry, Bedrock, Vertex AI, OpenRouter, and GitHub Copilot.
---

# Runtimes and providers

Compile and verify a `.aorg` spec once into an `OrgBundle` (`*.orgir.json`). Put environment config (models, storage, tools, sandboxes) in `bindings/aorg.<env>.toml`. The same bundle runs on `aorg-server`, `.NET 10`, or `Python 3.12` without rewriting org logic or generating orchestration code.

---

## Choose a runtime

| Runtime | Host code | Actors, clustering & state | Human gates & timers | When to use |
| :--- | :--- | :--- | :--- | :--- |
| **[`aorg-server`](/server)** | None (declarative `http`, `mcp`, `cli` tools; HTTP or WASM `extern`) | Built on the `.NET 10` MAF runtime; single node, Rendezvous (`OrgClusterRouter`), or Orleans (`--cluster orleans`); multi-org API (`--mode api`) | Built-in Approval Inbox, webhooks, durable reminders, or Orleans `IRemindable` | Tools are HTTP, MCP, or CLI services and you do not need custom host code |
| **[`.NET 10` SDK (MAF)](/maf-guide)** (`AutoOrg.Runtime.Maf`) | C# adapters + compile-time contracts (`AutoOrg.Contracts.Generator`) | Embedded `OrgFabricEngine`; single node, Rendezvous (`OrgClusterRouter` + Postgres), or optional [Microsoft Orleans](/sdk/dotnet-hosting#option-b-microsoft-orleans-autoorg-runtime-orleans) virtual grains (`AutoOrg.Runtime.Orleans`) | `IRoleTaskHandler` + `ReminderScheduler` (`postgres`, `azure_table`, `cosmos`), or Orleans `IRemindable` | ASP.NET Core or worker apps with native .NET SDKs, SQL, or custom `AIAgent` code |
| **[`Python 3.12` SDK (LangGraph)](/langgraph-guide)** (`autoorg-langgraph`) | Python callables + optional `contracts.py` | Embedded `AutoOrgLangGraphEngine`; single node or multi-pod via `OrgClusterRouter` + Postgres (`pg_advisory_lock`) | LangGraph `interrupt()` / `Command(resume=...)` via `[checkpointer]` (`sqlite`, `postgres`) + `ReminderScheduler` | Python services, FastAPI apps, and LangChain Deep Agents (`provider = "deepagents"`) |

`.NET` and `Python` runtimes use the same schemas for actor records, reminders, threads, memory, sandbox leases, and the durable ingress inbox across `json_dir`, `postgres`, `azure_table`, and `cosmos`, so mixed-language nodes can share one database.

---

## Moving bindings between hosts

| Capability | Embedded MAF | LangGraph | Orleans | aorg-server |
|---|---|---|---|---|
| Compile source / load bundle | .NET compiler or load JSON | Run `aorg build` separately, load JSON with `from_files` | Compile before deploying grains, load the bundle in the .NET host | Deploy compiled bundles with the CLI |
| Actor persistence | Built-in `json_dir` or register AutoOrg.Persistence.Postgres | Also SQLite. Install `autoorg-core[postgres]` for shared actors | Configure grain storage and reminders in the silo | MAF with installed plugins, or Orleans with `--cluster orleans` |
| Graph checkpoints | Use actor and thread stores | SQLite or Postgres checkpointer packages | Use grain state | No LangGraph checkpoint reader |
| Files | `local`, or register AzureStorage, S3 or Gcs persistence packages | `local`, `autoorg-core[s3]` or `autoorg-core[gcs]`. Blob files require a custom adapter | Configure files separately through MAF | Install the matching file plugin or use local disk on one node |
| Memory | AzureStorage persistence supports `azure_blob` | `autoorg-core[azure]` supports `azure_blob` memory | Same as MAF, separate from grains | Requires a memory plugin for the chosen backend |
| Agent harness | Native loop or AutoOrg.Runtime.CopilotSdk with Copilot CLI | Native loop or `autoorg-langgraph[deepagents]` | Same as hosting MAF process for agents | Native or installed Copilot SDK provider |
| Model provider | Register e.g. AutoOrg.Runtime.Foundry | Foundry driver or install vendor extras | Configure on the agent host | Load corresponding provider plugin and credentials |
| Extensions | Register .NET adapters in process | Register Python factories or callables | Install .NET dependencies on each applicable node | Server plugin packages and multi-org API require the appliance |

### Migration checklist

The offline examples in [maf.toml](https://github.com/danielgerlag/auto-org/blob/main/examples/host-migration/maf.toml) and [langgraph.toml](https://github.com/danielgerlag/auto-org/blob/main/examples/host-migration/langgraph.toml) bind the same tier. Supply the host's Postgres connection string in `POSTGRES_CONN` and configure [Foundry credentials](/runtimes#model-providers-and-agent-harnesses) before use.

1. Stop writers, back up SQLite, drain pending work and migrate or replay actor state into an empty Postgres store. Check keys, processed IDs and outstanding reminders before cutover. Changing `[actors].backend` alone starts with an empty database. Finish suspended graphs in Python before removing `[checkpointer]`. For grains follow the [Orleans deployment restrictions](/persistence#migrating-an-appliance-to-orleans).
2. Copy Blob attachments to the example's local store on a single node, preserving IDs and verifying reads. For shared files use `backend = "s3"` or `"gcs"` and set `bucket` with credentials on each host. Leave Blob-backed `[memories.*]` independent.
3. Replace `copilot_sdk` with `deepagents` and select the underlying provider with `backend_provider`. Review permissions and tool limits again. A shared deployment can produce different prose, usage and tool choices.
4. Replace a server plugin such as a custom model driver with an embedded `OrgModelDriverRegistry.Register` factory or Python `autoorg.register_model_driver` factory. Alternatively expose a tool through a shared HTTP service. Check registrations before startup. An unknown name needs a supported binding or custom registration. A recognized provider with a missing dependency needs the package and host registration listed above.

## Shared runtime behavior

Every runtime executes actors through the same Sans-I/O `OrgStepKernel` and passes the conformance suite from `aorg conformance`:

- **Bundle verification and hot-swap:** Checks `contractSha256`, `lawSha256`, and `ProofPolicy` (`unsafe_unverified`, `dev_bfs`, or signed DSSE/in-toto `strict_formal`) on boot and hot-swap. Law-only changes swap live without dropping state; compatible schema changes run `migrate from` ([Certificates & Trust](/verification/certificates-and-trust)).
- **Deterministic actor turns:** Enforces routing ACLs, envelope dedup, `stash_until`, `extern ... ensures` rollback, `stateless` and `reentrant` actors, ephemeral timers, and durable reminders.
- **Two-phase outbox and durable inbox:** Commits actor state and pending outbox batches before calling irreversible tools (stamped with deterministic `IdempotencyKey`s) or sending emits, with startup and stale-batch recovery. HTTP hosts admit requests through a durable inbox (`202` + `receiptId`, optional `Prefer: wait=N`) ([Persistence & Recovery](/persistence)).
- **Agent jails and budgets:** Enforces `.aorg` tool allow-lists, static `policy` bans, typed `emit_*` routes, pinned correlation keys, and `turns`, `tokens`, and USD limits outside the prompt.
- **Scoped memory and sandboxes:** Routes shared, private, and quarantined memory through `ScopedMemoryBroker` ([Memory & Bindings](/memory)) and persists thread-keyed `/workspace` sandboxes across restarts and node moves ([Portable Agent Sandboxes](/sandboxes)).
- **Observability and replay:** Records flight logs and OpenTelemetry traces/metrics for judge calls, actor turns, agent runs, and outbox calls ([OpenTelemetry & Replay](/observability)).

---

## Execution targets

### 1. No-code server (`aorg-server`)

`aorg-server` (`src/maf/AutoOrg.Server`) is a standalone binary, `.NET` global tool, and container image. Run a `.aorg` file (`--spec`, with `--watch` for live re-verification and hot-swap) or a sealed bundle (`--bundle`):

```bash
aorg-server --spec org.aorg --bindings bindings/aorg.dev.toml --port 8080 --ui --watch
```

It includes declarative `http`, `mcp`, and `cli` tools, HTTP and WebAssembly `extern` functions, all five model providers, persistence backends, HMAC ingress/egress, an optional `[mcp_server]` gateway, Rendezvous or Orleans clustering (`--cluster`), and multi-org management (`--mode api`).

See [No-Code Server](/server), [Server Tutorial](/server-tutorial), and deployment guides for [Azure](/deploy-azure), [AWS](/deploy-aws), [Google Cloud](/deploy-gcp), and [Kubernetes](/deploy-kubernetes).

### 2. `.NET 10` SDK (`AutoOrg.Runtime.Maf`)

- **Core and MAF host:** Reference `AutoOrg.Core`, `AutoOrg.Runtime`, and `AutoOrg.Runtime.Maf` (`OrgFabricEngine`). Add `AutoOrg.Contracts.Generator` to generate Plane 2 C# message DTOs and typed `I*Tool` interfaces (`TypedContractBridge.AdaptTool<T>`).
- **Model provider packages:** Add only the providers you bind: `AutoOrg.Runtime.Foundry`, `AutoOrg.Runtime.Bedrock`, `AutoOrg.Runtime.Vertex`, `AutoOrg.Runtime.OpenRouter`, `AutoOrg.Runtime.GitHubCopilot`, or `AutoOrg.Runtime.CopilotSdk`.
- **Optional Orleans actor hosting (`AutoOrg.Runtime.Orleans`):** Orleans is not a separate runtime. It plugs into `.NET 10` (both custom MAF hosts and `aorg-server --cluster orleans`) to host deterministic actors, role-task gates, inbox lanes, and reminders as Orleans grains while MAF still runs agents, judges, tools, and memory. One domain-agnostic grain (`OrgActorGrain : Grain, IOrgActorGrain, IRemindable`) hosts every actor keyed by `"{ActorName}::{EntityKey}"`, commits state and pending outbox together via `WriteStateAsync()`, and maps `sla` timeouts and `reminder` schedules to Orleans Reminders.

See [.NET SDK (MAF)](/maf-guide), [Hosting, Orleans & Mission Control](/sdk/dotnet-hosting), [Sandboxes & Custom Plugins](/sdk/dotnet-extensibility), and [.NET API Reference](/api/).

### 3. `Python 3.12` SDK (LangGraph and Deep Agents)

`autoorg-langgraph` builds on `autoorg-core` and loads `.NET`-compiled `*.orgir.json` bundles directly. Python never parses `.aorg` syntax, and production Python hosts do not need `.NET` installed.

It wires `PythonOrgStepKernel`, an outer LangGraph `StateGraph` (`dispatch` and `human_gate` using native `interrupt()` / `Command(resume=...)` over `[checkpointer]`), `AgentTurnRunner`, `RoutingJudgeDriver`, `ScopedMemoryBroker`, and `OrgHttpIngressServer`. For multi-pod scaling, combine `OrgClusterRouter`, `PostgresActorStateStore`, and `recover_stale_distributed_outboxes(...)`.

See [Python SDK (LangGraph)](/langgraph-guide), [Deep Agents, Clustering & Mission Control](/sdk/python-hosting), [Sandboxes & Custom Plugins](/sdk/python-extensibility), and [Python API Reference](/api/).

### 4. Custom runtime targets

To run `.orgir.json` bundles on another host (Google ADK, Temporal, Cloudflare Durable Objects, Rust, Go), reuse `AutoOrg.Core` + `AutoOrg.Runtime` in `.NET` or `autoorg-core` in Python and follow the [Runtime Target Implementation Specification](/runtime-target-spec) and its 9-point certification checklist.

---

## Model providers and agent harnesses

Model deployments, protocols, System-1 judge drivers, and agent harnesses are configured per tier in `bindings/aorg.<env>.toml`. You can mix providers in one org (for example, `Decision-1.1` on Foundry for judges with Claude on Bedrock or Gemini on Vertex AI for agents) and switch providers without changing `contractSha256` or `lawSha256`. Unmatched tier names fall back in order: exact name, `"*"`, `"default"`, then `"default-llm"` (or `"default-judge"`).

### Model providers

| Provider (`provider =`) | Protocols | System-1 judge modes | Semantic embeddings | `.NET` package | `Python` install | Guide |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **`foundry`** *(default)* | `chat_completions`, `responses` | `native_decisions` (`Decision-1.1`), `calibrated_logprobs` | Yes (`foundry_embeddings`) | `AutoOrg.Runtime.Foundry` | `autoorg-langgraph` | [Microsoft Foundry](/foundry) |
| **`bedrock`** | `converse` | `constrained_token` | Pair with another backend | `AutoOrg.Runtime.Bedrock` | `autoorg-langgraph[bedrock]` | [Amazon Bedrock](/bedrock) |
| **`vertex`** | `generate_content` | `constrained_token` | Yes (`gemini-embedding-2`) | `AutoOrg.Runtime.Vertex` | `autoorg-langgraph[vertex]` | [Google Vertex AI](/vertex) |
| **`openrouter`** | `chat_completions` | `calibrated_logprobs` *(single-digit fallback)*, `constrained_token` | Yes | `AutoOrg.Runtime.OpenRouter` | `autoorg-langgraph` | [OpenRouter](/openrouter) |
| **`github_copilot`** | `chat_completions`, `responses` | Pair with another provider | Pair with another provider | `AutoOrg.Runtime.GitHubCopilot` | `autoorg-langgraph` | [GitHub Copilot](/copilot) |

### Agent harnesses

| Harness | Runtime | Selection | Enforcement |
| :--- | :--- | :--- | :--- |
| **Native MAF loop** | `.NET` / `aorg-server` | Default for `foundry`, `bedrock`, `vertex`, `openrouter`, `github_copilot` | `OrgHarnessEnforcingChatClient` enforces `turns`, `tokens`, tool allow-lists, and typed `emit_*` routes |
| **GitHub Copilot SDK** | `.NET` / `aorg-server` | `provider = "copilot_sdk"` (Copilot auth or BYOK via `backend_provider = "foundry"`) | Jails sessions with `AvailableTools`, fail-closed `OnPermissionRequest`, and `OnPreToolUse` `turns` checks ([setup](/sdk/dotnet-hosting#use-the-github-copilot-sdk-provider-copilot-sdk)) |
| **Native LangGraph loop** | `Python` | Default for `foundry`, `bedrock`, `vertex`, `openrouter`, `github_copilot` | `AgentTurnRunner` enforces tool allow-lists, pinned correlation keys, and `turns`/`tokens` ceilings |
| **LangChain Deep Agents** | `Python` | `provider = "deepagents"` + `backend_provider` (`foundry`, `bedrock`, `vertex`, `openrouter`, `github_copilot`, `anthropic`, `google_genai`) | `AgentMiddleware` filters visible and invoked tools, enforces `turns`/`tokens`, and isolates files in an ephemeral `StateBackend` ([setup](/sdk/python-hosting#_2-use-langchain-deep-agents-provider-deepagents)) |
| **Custom imperative agent** | `.NET` SDK | `engine.RegisterExternalAgent("AgentName", shell => ...)` | Uses a custom `AIAgent` while keeping `.aorg`-bound `shell.BoundTools`, memory scopes, and ceilings ([example](/maf-guide#customize-a-single-agent-registerexternalagent)) |

---

## Mission Control

The [Mission Control](/server#mission-control) web UI (`/mission`) runs on every host:

- `aorg viz <spec.aorg> [--bindings <file>] [--mock-tools]` starts a local server directly from a `.aorg` file.
- `aorg-server --ui` serves Mission Control alongside HTTP ingress and the multi-org control plane.
- Custom SDK apps attach `AutoOrgVisualizerHost` / `MissionHost.Map` in `.NET` ([guide](/sdk/dotnet-hosting#_3-attach-mission-control-ui)) or `AutoOrgVisualizerServer` / `python -m autoorg.visualizer` in Python ([guide](/sdk/python-hosting#_4-attach-mission-control-ui)).
- `aorg ui --connect <url1> --connect <url2>` combines `.NET`, `Python`, and `aorg-server` nodes in one read-only Fleet view.

Mission Control covers:
- **Map (`/api/stream` SSE):** Live topology across World, Judges & Decisions, Actors, Agents, and Roles/Tools/Memory with packet animation, agent timers, and correlation lookup (`Cmd+K` / `Ctrl+K`).
- **Inbox:** Approve or reject hash-pinned `role` gates, inspect delivery exceptions, and promote or discard quarantined memory proposals.
- **Flights, State, Sandboxes, What-if:** Inspect keyed actor state and live workspaces, replay flight logs on the map, compare assurance hashes, and run counterfactual replays against candidate `.aorg` law.

---

## Next steps

- [No-Code Server (`aorg-server`)](/server)
- [.NET SDK (MAF & Orleans)](/maf-guide) and [Python SDK (LangGraph)](/langgraph-guide)
- [Deploying Custom SDK Apps](/deploy-sdk)
- [Persistence & Recovery](/persistence), [Memory & Bindings](/memory), and [Portable Agent Sandboxes](/sandboxes)
