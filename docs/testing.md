---
title: Testing & Simulation
description: How to verify, unit-test, replay, dry-run, and simulate an auto-org organization without touching real-world APIs, databases, or customers.
---

# Testing & Simulation Without Hitting the Real World

Because `auto-org` separates **deterministic law** (`OrgBundle` + Sans-I/O `OrgStepKernel`) from **external side effects** (Plane 3 tool adapters & `bindings/aorg.<env>.toml`), you can test an entire organization across **four progressively richer layers** before touching a single real API or customer.

---

## Testing Ladder

| Layer | Network / LLMs? | External Side Effects? | Tool / Entry Point | What It Catches |
| :--- | :---: | :---: | :--- | :--- |
| **1. Formal Proofs** | None | None | `aorg verify` + Z3 SMT | Policy leaks, taint violations, `tunable` gaps, race conditions, TOCTOU stale-approval bugs |
| **2. Sans-I/O Kernel Unit Tests** | None | None | `OrgStepKernel` (xUnit) / `PythonOrgStepKernel` (pytest) | Actor edge cases, `stash_until`, `ensures` rollback, dedup, exact Outbox `IdempotencyKey`s |
| **3. Trace Replay & Conformance** | None | None | `aorg replay`, `aorg conformance`, `aorg diff` | Production incident regressions, `.NET` ↔ `Python` parity drift, breaking contract changes |
| **4. Dry-Runs & Simulated Worlds** | Foundry LLMs (optional for 0-LLM specs) | None (mocked / in-memory) | `aorg run --mock-tools`, `aorg viz --mock-tools`, simulated world agents | Prompt quality, multi-turn negotiation behavior, human-gate UX, end-to-end tool schemas |

---

## 1. Zero-LLM Formal Verification (`aorg verify`)

Run before writing a single line of C# or Python host code:

```bash
# Static taint/policy checks + continuous tunable proofs + exhaustive demonic-agent BFS
dotnet run --project src/core/AutoOrg.Cli -- verify examples/SalesOrg/sales-org.aorg

# Optional: export .tla + .cfg for TLC / Apalache model checking
dotnet run --project src/core/AutoOrg.Cli -- verify examples/SalesOrg/sales-org.aorg --emit-tla /tmp/tla-out

# Optional: run unbounded Z3 SMT proofs in Python
cd src/langgraph && .venv/bin/pytest -v
```

Because `OrgModelChecker` models every AI `agent` as **adversarially prompt-injected** (demonic non-determinism within its declared `emits`), passing `aorg verify` proves your safety `invariant`s hold *regardless* of what any LLM outputs.

---

## 2. Offline Unit Testing the Sans-I/O `OrgStepKernel`

`OrgStepKernel` (`.NET`) and `PythonOrgStepKernel` (`Python`) perform **zero I/O**. You can drive any actor turn synchronously in xUnit or pytest, injecting fake judge scores, fake `extern fn` outputs, and out-of-order envelopes.

### C# (xUnit) — Testing `ensures` Rollback & Outbox Idempotency

```csharp
var spec = AorgParser.Parse(File.ReadAllText("sales-org.aorg"));
var kernel = new OrgStepKernel(spec);
var actor = spec.Actors.First(a => a.Name == "PayoutActor");
var initial = kernel.CreateInitialState(actor);

var env = new OrgEnvelope("env-1", "TX1", "Customer", "PayoutActor", "PayoutReq",
    new Dictionary<string, object?> { ["tx_id"] = "TX1", ["captured"] = 100, ["days_used"] = 5 });

// 1. Faulty extern fn returns 150 (> captured=100) -> kernel rolls back BEFORE touching Outbox!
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

### Python (pytest) — Testing LangGraph `interrupt()` Offline with Fake Judge & Agent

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
assert "__interrupt__" in paused and len(payouts) == 0  # Paused on Manager gate!

resumed = graph.invoke(Command(resume={"approved": True, "principal": "mgr@example.com"}), config=cfg)
assert len(payouts) == 1  # Executed ONLY after Manager approval!
```

---

## 3. Deterministic Trace Replay & Contract Diffing

### Replay Recorded Envelopes (`aorg replay`)
Capture production or test envelopes as JSON and replay them offline through `OrgStepKernel` to verify deduplication, state transitions, and zero invariant violations:

```bash
dotnet run --project src/core/AutoOrg.Cli -- replay dist/desk.orgir.json traces/incident-42.json
```

### Verify Safe Upgrades (`aorg diff`)
Check whether editing your `.aorg` spec requires redeploying Plane 3 tool adapters (`REDEPLOY_REQUIRED` when `contract_sha256` changes) or is a safe zero-rebuild hot-swap (`HOT_SWAP_SAFE` when only `law_sha256` changes):

```bash
dotnet run --project src/core/AutoOrg.Cli -- diff main-desk.aorg new-desk.aorg
```

### Cross-Language Golden Parity (`aorg conformance`)
Export golden `.NET` kernel execution vectors and replay them in Python to prove both runtimes produce identical state fields and Outbox idempotency keys:

```bash
dotnet run --project src/core/AutoOrg.Cli -- conformance examples/SimpleSupportDesk/desk.aorg \
  -o src/langgraph/tests/fixtures/desk.conformance.json
cd src/langgraph && .venv/bin/pytest -v
```

---

## 4. Dry-Runs (`--mock-tools`) & Simulated Worlds

### Auto-Stubbed Dry-Runs via `aorg run` & `aorg viz`
Pass `--mock-tools` to substitute every `tool` with `RecordingMockToolAdapter` and every `extern fn` with `ContractSatisfyingMockExternDispatcher`—zero real emails, refunds, or GitHub PRs:

```bash
# Headless terminal dry-run (works completely offline for 0-LLM specs like learning-curve 01, 02, 05)
dotnet run --project src/core/AutoOrg.Cli -- run examples/learning-curve/02-human-gate.aorg \
  --mock-tools --auto-approve

# Interactive browser visualizer with mocked tools (safe for any org!)
dotnet run --project src/core/AutoOrg.Cli -- viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml --mock-tools --port 5186
```

### Simulated World Agents & In-Memory ERP Books
When you want to test **real LLM reasoning, negotiation, and tool-calling** without touching real customers or production systems:
1. **Model the outside world as a simulated agent**—like `SimulatedCustomerAgent` in `examples/SalesOrg/sales-org.aorg` roleplaying eager buyers, tough enterprise CFOs, and edge-case orders against `MarketingAgent`, `SalesAgent`, and `FinanceAgent`.
2. **Swap external APIs for in-memory or ephemeral sandboxes**—like `CompanyBooks` (in-memory inventory + general ledger in `examples/SalesOrg`) or `DotNetWorkspaceManager` (isolated `/tmp` build/test sandboxes in `examples/MiniSoftwareFactory`).
3. **Inspect persisted artifacts locally**—every `json_kv`, `jsonl_hash_log` (`VerifyHashChain()`), `artifact_dir`, and `json_dir` thread store writes inspectable files under `data/` so you can assert memory isolation and tamper resistance before binding to Cosmos DB or Foundry IQ in production.
