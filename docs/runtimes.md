---
title: Foundry, Orleans & LangGraph Runtimes
description: Running verified OrgBundles natively on .NET 10 (Foundry + Orleans) and Python 3.12 (LangGraph).
---

# Target Runtimes & Live Visualizer

A single verified **`OrgBundle`** (`*.orgir.json`) and declarative **`bindings/aorg.<env>.toml`** run natively on both supported ecosystems with zero rewritten org logic.

---

## Target 1: `.NET 10` — Microsoft Agent Framework, Foundry & Orleans

### 1. Microsoft Agent Framework + Foundry & GitHub Copilot SDK (`AutoOrg.Runtime.Foundry`)
- **Multi-Protocol & Multi-Harness Support**: Automatically binds `/openai/v1/responses` (`GetResponsesClient().AsAIAgent(...)`), `/openai/v1/chat/completions` (`ChatClientAgent`), and the **GitHub Copilot SDK** (`provider = "copilot_sdk"` via `Microsoft.Agents.AI.GitHub.Copilot`) per model tier in `bindings/aorg.<env>.toml`—zero `.aorg` changes required.
- **Hard Harness Ceilings & Capability Jailing**: Wraps Foundry clients in `OrgHarnessEnforcingChatClient` (enforcing hard `max_turns` and `max_tokens`) and jails Copilot SDK sessions via `AvailableTools`, fail-closed `OnPermissionRequest`, and `OnPreToolUse` `max_turns` enforcement.
- **System-1 `FoundryJudgeDriver`**: Supports both single-pass zero-output-token **`Microsoft-Decision-1.1`** (`mode = "native_decisions"`) and single-digit calibrated **`logprobs`** (`mode = "calibrated_logprobs"`).
- **Plane 2 Roslyn Bridge**: Implement the compiler-projected `I*Tool` interface and register with `TypedContractBridge.AdaptTool<IPaymentApiTool>(impl)`.

### 2. Generic Microsoft Orleans Virtual Grain (`AutoOrg.Runtime.Orleans`)
Instead of generating a grain class per `.aorg` actor, **one domain-agnostic grain** (`OrgActorGrain : Grain, IOrgActorGrain, IRemindable`) hosts every actor keyed by `"{ActorName}::{EntityKey}"`:
- Persists `FieldsJson`, `ProcessedEnvelopeIds`, and `PendingOutbox` together in a single `WriteStateAsync()` grain-storage commit *before* flushing external Outbox effects separately.
- Survives crashes between state commit and outbox flush (replaying pending irreversible tool calls with their deterministic `IdempotencyKey`).
- Registers real **Orleans Reminders** for human `role` SLAs (`on_timeout -> default_reject | escalate`).

---

## Target 2: `Python 3.12` — LangGraph (`src/langgraph`)

`autoorg-langgraph` loads the `.NET`-exported `OrgBundle` JSON directly—**zero Python `.aorg` parser required**:

```python
import json
from langgraph.types import Command
from autoorg import load_bindings, materialize_langgraph_org, validate_tunables

bundle = json.loads(open("desk.orgir.json").read())
tunables = validate_tunables(load_bindings("bindings/aorg.dev.toml"), bundle)

graph, mem_proxy, store = materialize_langgraph_org(
    bundle, judge_fn=..., agent_fn=..., tool_fn=...
)

# Runs Judge -> Agent -> Actor and pauses at native LangGraph interrupt() on Manager gate!
paused = graph.invoke(initial_state, config={"configurable": {"thread_id": "T-250"}})

# Resume after human approval via native Command(resume=...)
done = graph.invoke(Command(resume={"approved": True, "principal": "manager@example.com"}),
                    config={"configurable": {"thread_id": "T-250"}})
```

- **`CapabilityStoreProxy`**: Wraps LangGraph's native `BaseStore`, routing `propose` writes into `("staging", store_name)` until curated.
- **Declarative Deep Agents (`provider = "deepagents"`)**: Install `autoorg-langgraph[deepagents]` and set `provider = "deepagents"` on any model tier in `bindings/aorg.<env>.toml` to run that agent on `create_deep_agent(...)` with strict `.aorg` tool filtering (`AgentMiddleware`), ephemeral `StateBackend`, and hard `max_turns`/`max_tokens` ceilings—zero `.aorg` changes required.
- **Cross-Correlation Guard**: `assert_embedded_graph_safe(bundle)` statically rejects naive single-thread LangGraph embedding if an org contains singleton actors (requiring Ray/Dapr actor backends).

---

## Real-Time Interactive Network Visualizer (`AutoOrg.Visualizer`)

Launch for any `.aorg` file via `aorg viz <spec.aorg> [--bindings <file>] [--mock-tools]`:
- **Auto-Derived SVG Network**: Renders lanes for `World`, `Judges & Decisions`, `Deterministic Actors`, `AI Agents`, and `Roles · Tools · Memory` with drag/pan/zoom.
- **Live SSE Telemetry (`GET /api/stream`)**: Animates flying message/tool/memory orbs in real time, tracks per-agent thinking timers, and inspects keyed actor states & quarantined memory proposals.
- **In-Browser Human Governance**: Pause live on `role` gates (`Manager`, `TechLead`), inspect the pinned artifact hash, and click **Approve** or **Reject** to resume execution.
