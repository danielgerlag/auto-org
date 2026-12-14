---
title: Foundry, Orleans & LangGraph Runtimes
description: Running verified OrgBundles natively on .NET 10 (Foundry + Orleans) and Python 3.12 (LangGraph).
---

# Target runtimes and live visualizer

A single verified `OrgBundle` (`*.orgir.json`) and a declarative `bindings/aorg.<env>.toml` file run natively on both .NET and Python with no rewritten org logic.

Building a new execution target such as Google ADK, Temporal, or TypeScript Durable Objects? Reuse the zero-framework core packages (`AutoOrg.Core` + `AutoOrg.Runtime` in .NET, or `autoorg-core` in Python) and follow the normative [Runtime target implementation specification](/runtime-target-spec) and its 9-point certification checklist.

---

## Target 1: .NET 10 with Microsoft Agent Framework, Foundry, and Orleans

### 1. Microsoft Agent Framework, Foundry, and GitHub Copilot SDK (`AutoOrg.Runtime.Foundry`)

Both .NET and LangGraph accept a Foundry resource key. Set `FOUNDRY_API_KEY` and `FOUNDRY_ENDPOINT` together in the process environment. A binding that uses the environment key must point to that same endpoint. For trusted local binding files, `[foundry].api_key` takes precedence and is paired with `[foundry].endpoint`. To load this pair from a local, gitignored `.env` file, reference it in the binding:

```toml
[foundry]
endpoint = "${FOUNDRY_ENDPOINT}"
api_key = "${FOUNDRY_API_KEY}"
```

If no key is set, the runtimes use `DefaultAzureCredential` as before. Key authentication requires HTTPS (except for loopback IPs in local tests) and local authentication enabled on the Foundry resource. Don't commit resource keys to binding files; prefer managed identity for production.

The .NET control plane rejects `[foundry].api_key` and references to `FOUNDRY_API_KEY` in uploaded org bindings. Configure both environment variables on the server instead, and set each Foundry org's endpoint to match the server endpoint.

- **Multi-protocol and multi-harness support.** Binds `/openai/v1/responses` (`GetResponsesClient().AsAIAgent(...)`), `/openai/v1/chat/completions` (`ChatClientAgent`), Amazon Bedrock Converse (`provider = "bedrock"`), OpenRouter (`provider = "openrouter"`), Google Vertex AI Gemini (`provider = "vertex"`), and the GitHub Copilot SDK (`provider = "copilot_sdk"` via `Microsoft.Agents.AI.GitHub.Copilot`) per model tier in `bindings/aorg.<env>.toml`. Switching tiers or harnesses requires no `.aorg` edits. See [Amazon Bedrock](/bedrock), [OpenRouter](/openrouter), and [Google Vertex AI](/vertex).
- **Hard harness ceilings and capability jailing.** Wraps Foundry, Bedrock, OpenRouter, and Vertex AI clients in `OrgHarnessEnforcingChatClient` (enforcing `max_turns` and `max_tokens`) and jails Copilot SDK sessions via `AvailableTools`, fail-closed `OnPermissionRequest`, and `OnPreToolUse` `max_turns` checks.
- **System-1 judges.** `FoundryJudgeDriver` supports single-pass `Microsoft-Decision-1.1` (`mode = "native_decisions"`) and single-digit calibrated `logprobs` (`mode = "calibrated_logprobs"`). `BedrockJudgeDriver` (`provider = "bedrock"`, `mode = "constrained_token"`) reads one digit from Converse. `OpenRouterJudgeDriver` (`provider = "openrouter"`) uses calibrated `top_logprobs` with automatic single-digit fallback for routed models that omit logprobs. `VertexJudgeDriver` (`provider = "vertex"`, `mode = "constrained_token"`) reads one digit from Gemini with thinking turned off.
- **Plane 2 Roslyn bridge.** Implement the compiler-projected `I*Tool` interface and register it with `TypedContractBridge.AdaptTool<IPaymentApiTool>(impl)`.
- **Durable actor state and outbox recovery.** Bind `[actors] backend = "json_dir"` (or pass a custom `IActorStateStore`) and call `RecoverPendingOutboxesAsync()` on boot. See [Persistence and crash recovery](/persistence) for the full comparison across MAF, Orleans, and LangGraph.

### 2. Generic Microsoft Orleans virtual grain (`AutoOrg.Runtime.Orleans`)

Instead of generating a grain class per `.aorg` actor, one domain-agnostic grain (`OrgActorGrain : Grain, IOrgActorGrain, IRemindable`) hosts every actor keyed by `"{ActorName}::{EntityKey}"`:

- Persists `FieldsJson`, `ProcessedEnvelopeIds`, and `PendingOutbox` together in a single `WriteStateAsync()` grain-storage commit before flushing external outbox effects.
- Survives crashes between state commit and outbox flush by replaying pending irreversible tool calls with their deterministic `IdempotencyKey`.
- Registers Orleans Reminders for human `role` SLAs (`on_timeout -> default_reject | escalate`).

---

## Target 2: Python 3.12 with LangGraph (`src/langgraph`)

`autoorg-langgraph` loads the .NET-exported `OrgBundle` JSON directly, with no Python `.aorg` parser required:

```python
import json
from langgraph.types import Command
from autoorg import load_bindings, materialize_langgraph_org, validate_tunables

bundle = json.loads(open("desk.orgir.json").read())
tunables = validate_tunables(load_bindings("bindings/aorg.dev.toml"), bundle)

graph, mem_proxy, store = materialize_langgraph_org(
    bundle, judge_fn=..., agent_fn=..., tool_fn=...
)

# Runs Judge -> Agent -> Actor and pauses at native LangGraph interrupt() on the Manager gate
paused = graph.invoke(initial_state, config={"configurable": {"thread_id": "T-250"}})

# Resume after human approval via native Command(resume=...)
done = graph.invoke(Command(resume={"approved": True, "principal": "manager@example.com"}),
                    config={"configurable": {"thread_id": "T-250"}})
```

- **`CapabilityStoreProxy`.** Wraps LangGraph's native `BaseStore`, routing `propose` writes into `("staging", store_name)` until curated.
- **Pinned correlation keys.** `materialize_langgraph_org` fills an omitted outbound `Id` field from the same-named inbound field and raises `PermissionError` if `agent_fn` emits a different value. Pass `pin_agent_correlation_keys=False` to opt out.
- **GitHub Copilot models.** Use `provider = "github_copilot"` for Claude or GPT models through your Copilot account. See [setup instructions](/copilot).
- **Declarative Deep Agents (`provider = "deepagents"`).** Install `autoorg-langgraph[deepagents]` and set `provider = "deepagents"` on any model tier in `bindings/aorg.<env>.toml`. The runtime executes that agent on `create_deep_agent(...)` with `.aorg` tool filtering (`AgentMiddleware`), an ephemeral `StateBackend`, and hard `max_turns`/`max_tokens` ceilings, without changing the `.aorg` file. Set `backend_provider = "bedrock"`, `backend_provider = "openrouter"`, or `backend_provider = "vertex"` to run that harness on Bedrock Converse, OpenRouter, or Vertex AI Gemini instead of Foundry.
- **Cross-correlation guard.** `assert_embedded_graph_safe(bundle)` statically rejects single-thread LangGraph embedding if an org contains singleton actors, which require Ray or Dapr actor backends instead.

---

## Real-time interactive network visualizer (`AutoOrg.Visualizer`)

Launch the visualizer for any `.aorg` file with `aorg viz <spec.aorg> [--bindings <file>] [--mock-tools]`:

- **Auto-derived SVG network.** Renders lanes for `World`, `Judges & Decisions`, `Deterministic Actors`, `AI Agents`, and `Roles · Tools · Memory` with drag, pan, and zoom.
- **Live SSE telemetry (`GET /api/stream`).** Animates message, tool, and memory events as they happen, tracks per-agent thinking timers, and lets you inspect keyed actor states and quarantined memory proposals.
- **In-browser human governance.** Pauses on `role` gates (`Manager`, `TechLead`), shows the pinned artifact hash, and lets you approve or reject to resume execution.
