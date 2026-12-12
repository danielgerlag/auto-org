---
title: Testing & Simulation
description: How to verify, unit-test, replay, dry-run, and simulate an auto-org organization without touching real-world APIs, databases, or customers.
---

# Testing and simulation without hitting the real world

Because `auto-org` separates deterministic law (`OrgBundle` and the Sans-I/O `OrgStepKernel`) from external side effects (Plane 3 tool adapters and `bindings/aorg.<env>.toml`), you can test an organization across four layers before touching a live API or customer.

---

## Testing ladder

| Layer | Network / LLMs? | External side effects? | Tool / entry point | What it catches |
| :--- | :---: | :---: | :--- | :--- |
| 1. Formal proofs | None | None | `aorg verify` + Z3 SMT | Policy leaks, taint violations, `tunable` gaps, race conditions, TOCTOU stale-approval bugs |
| 2. Sans-I/O kernel unit tests | None | None | `OrgStepKernel` (xUnit) / `PythonOrgStepKernel` (pytest) | Actor edge cases, `stash_until`, `ensures` rollback, dedup, exact outbox `IdempotencyKey`s |
| 3. Trace replay and conformance | None | None | `aorg replay`, `aorg conformance`, `aorg diff` | Production incident regressions, .NET and Python parity drift, breaking contract changes |
| 4. Dry-runs and simulated worlds | Foundry LLMs (optional for 0-LLM specs) | None (mocked / in-memory) | `aorg run --mock-tools`, `aorg viz --mock-tools`, simulated world agents | Prompt quality, multi-turn negotiation behavior, human-gate UX, end-to-end tool schemas |

---

## 1. Zero-LLM formal verification (`aorg verify`)

Run this before writing any C# or Python host code:

```bash
# Static taint/policy checks + continuous tunable proofs + exhaustive demonic-agent BFS
dotnet run --project src/core/AutoOrg.Cli -- verify examples/SalesOrg/sales-org.aorg

# Optional: export .tla + .cfg for TLC / Apalache model checking
dotnet run --project src/core/AutoOrg.Cli -- verify examples/SalesOrg/sales-org.aorg --emit-tla /tmp/tla-out

# Optional: run unbounded Z3 SMT proofs in Python
cd src/langgraph && .venv/bin/pytest -v
```

Because `OrgModelChecker` treats every AI `agent` as adversarially prompt-injected (demonic non-determinism within its declared `emits`), passing `aorg verify` proves your safety `invariant`s hold regardless of what any LLM outputs.

---

## 2. Offline unit testing the Sans-I/O `OrgStepKernel`

`OrgStepKernel` (.NET) and `PythonOrgStepKernel` (Python) perform no I/O. You can drive any actor turn synchronously in xUnit or pytest, injecting fake judge scores, fake `extern fn` outputs, and out-of-order envelopes.

### C# (xUnit): testing `ensures` rollback and outbox idempotency

```csharp
var spec = AorgParser.Parse(File.ReadAllText("sales-org.aorg"));
var kernel = new OrgStepKernel(spec);
var actor = spec.Actors.First(a => a.Name == "PayoutActor");
var initial = kernel.CreateInitialState(actor);

var env = new OrgEnvelope("env-1", "TX1", "Customer", "PayoutActor", "PayoutReq",
    new Dictionary<string, object?> { ["tx_id"] = "TX1", ["captured"] = 100, ["days_used"] = 5 });

// 1. Faulty extern fn returns 150 (> captured=100) -> kernel rolls back before touching Outbox
var bad = kernel.BeginTurn(actor, "TX1", initial, env);
var need = Assert.IsType<NeedPreCommitEffect>(bad.Advance());
var violated = Assert.IsType<ContractViolation>(bad.Resume(need.ContinuationId, 150));
Assert.Equal("ENSURES_VIOLATION", violated.Code);
Assert.Equal(false, initial.Fields["paid"]);

// 2. Valid extern fn returns 80 -> commits state + emits deterministic IdempotencyKey
var good = kernel.BeginTurn(actor, "TX1", initial, env);
var need2 = Assert.IsType<NeedPreCommitEffect>(good.Advance());
var committed = Assert.IsType<Committed>(good.Resume(need2.ContinuationId, 80));
var outbox = Assert.IsType<InvokeIrreversibleToolOutbox>(Assert.Single(committed.Outbox));
Assert.Equal("TwoPhaseOrg:PayoutActor:TX1:env-1:1", outbox.IdempotencyKey);
```

### Python (pytest): testing LangGraph `interrupt()` offline with a fake judge and agent

```python
from langgraph.types import Command
from autoorg import materialize_langgraph_org

payouts = []
graph, mem_proxy, _ = materialize_langgraph_org(
    bundle,
    judge_fn=lambda _name, _ev: {"status": "Ok", "prompt_injection": 0.01},
    agent_fn=lambda ag, raw, mem: [{
        "envelope_id": "ag_1", "sender": ag, "target": "RefundGateActor",
        "msg_type": "DraftResolution",
        "payload": {"ticket_id": raw["payload"]["ticket_id"], "reply": "Escalating $250", "refund_usd": 250},
    }],
    tool_fn=lambda tool, op, args, idem: payouts.append((tool, op, args, idem)) or "OK",
)

cfg = {"configurable": {"thread_id": "T-250"}}
paused = graph.invoke(initial_state, config=cfg)
assert "__interrupt__" in paused and len(payouts) == 0  # Paused on Manager gate

resumed = graph.invoke(Command(resume={"approved": True, "principal": "mgr@example.com"}), config=cfg)
assert len(payouts) == 1  # Executed only after Manager approval
```

---

## 3. Deterministic trace replay and contract diffing

### Replay recorded envelopes (`aorg replay`)

Capture production or test envelopes as JSON and replay them offline through `OrgStepKernel` to verify deduplication, state transitions, and invariant preservation:

```bash
dotnet run --project src/core/AutoOrg.Cli -- replay dist/desk.orgir.json traces/incident-42.json
```

### Verify safe upgrades (`aorg diff`)

Check whether an edit to your `.aorg` spec requires redeploying Plane 3 tool adapters (`REDEPLOY_REQUIRED` when `contract_sha256` changes) or qualifies for a hot-swap (`HOT_SWAP_SAFE` when only `law_sha256` changes):

```bash
dotnet run --project src/core/AutoOrg.Cli -- diff main-desk.aorg new-desk.aorg
```

### Cross-language golden parity (`aorg conformance`)

Export golden .NET kernel execution vectors and replay them in Python to prove both runtimes produce identical state fields and outbox idempotency keys:

```bash
dotnet run --project src/core/AutoOrg.Cli -- conformance examples/SimpleSupportDesk/desk.aorg \
  -o src/langgraph/tests/fixtures/desk.conformance.json
cd src/langgraph && .venv/bin/pytest -v
```

---

## 4. Dry-runs (`--mock-tools`) and simulated worlds

### Auto-stubbed dry-runs via `aorg run` and `aorg viz`

Pass `--mock-tools` to substitute every `tool` with `RecordingMockToolAdapter` and every `extern fn` with `ContractSatisfyingMockExternDispatcher`. No emails, refunds, or GitHub PRs leave the machine:

```bash
# Headless terminal dry-run (works offline for 0-LLM specs like learning-curve 01, 02, 05)
dotnet run --project src/core/AutoOrg.Cli -- run examples/learning-curve/02-human-gate.aorg \
  --mock-tools --auto-approve

# Interactive browser visualizer with mocked tools (safe for any org)
dotnet run --project src/core/AutoOrg.Cli -- viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml --mock-tools --port 5186
```

### Simulated world agents and in-memory ERP books

When you want to test live LLM reasoning, negotiation, and tool calling without touching real customers or production systems:

1. **Model the outside world as a simulated agent.** In `examples/SalesOrg/sales-org.aorg`, `SimulatedCustomerAgent` roleplays eager buyers, tough enterprise CFOs, and edge-case orders against `MarketingAgent`, `SalesAgent`, and `FinanceAgent`.
2. **Swap external APIs for in-memory or ephemeral sandboxes.** Examples include `CompanyBooks` (in-memory inventory and general ledger in `examples/SalesOrg`) and `DotNetWorkspaceManager` (isolated `/tmp` build and test sandboxes in `examples/MiniSoftwareFactory`).
3. **Inspect persisted artifacts locally.** Every `json_kv`, `jsonl_hash_log` (`VerifyHashChain()`), `artifact_dir`, and `json_dir` thread store writes plain files under `data/`. You can check memory isolation and hash-chain integrity locally before binding to Cosmos DB or Foundry IQ in production.
