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

## Pull request CI

CI selects jobs using `scripts/ci_scope.py` and the PR's merge-base diff. New commits
cancel superseded runs on the same PR, but never cancel an in-progress `main` run.
Markdown changes run the dedicated documentation-snippet job, not the full Python
suite or database containers. Documentation site assets and configuration do not
trigger runtime checks.

Selection follows known project and test dependencies: ordinary .NET test changes
run the .NET suite; provider contract tests also run their live provider harness.
Server and Orleans changes do not rerun Python or every example. Shared kernel and
runtime changes retain provider, example, and cross-runtime coverage. The desktop
safeguard mutation suite (`scripts/check_desktop_safeguards.py`) runs as its own
job beside the desktop acceptance tests, and only when a file it mutates, the
desktop acceptance tests, or the mutation runner and its tests change. CI
configuration changes and unclassified paths conservatively run every job.

The Linux safeguard job builds a clean server in a temporary directory and runs
the selected acceptance cases once per test file before mutating the copy.
Each mutation must fail the same test at the expected assertion. A timeout,
a skipped target or a different failure is inconclusive and fails the job.
The final counts must show every selected mutation detected and zero surviving
or inconclusive cases. To check one safeguard locally with Node 24, .NET 10 and
the desktop test dependencies installed, run
`python scripts/check_desktop_safeguards.py --only "approvals need the owner"`.

.NET tests/TLC proofs, .NET examples, persistence TLA+ models, Python tests/examples,
and documentation snippets run in independent jobs. NuGet and pip caches reuse
downloaded dependencies, not compiled outputs. Each runner owns its builds, and
example checks reuse its CLI build with a matching Debug or Release configuration.
Selected PR binary checks build and smoke-test only `linux-x64`.

Pushes to `main` run the entire CI suite. Configure branch protection to require
**CI required**, replacing the individual CI job requirements. This gate runs
even when jobs are skipped. It fails if change detection fails or any selected
job fails, is cancelled, or is unexpectedly skipped.

CI does not run on macOS. The release workflow builds and smoke-tests the
`osx-arm64` binaries, and signs them when signing is configured. If that fails, the
GitHub release and its Homebrew, Chocolatey, Scoop and WinGet packages are not
published, but the NuGet and PyPI packages may be.
After a release, run **Test installers** to check the published Homebrew packages
on macOS. Test changes to macOS-specific behavior on a Mac before merging them.

Release verification blocks publication when NuGet cannot load advisory data
(`NU1900`) or detects a high or critical vulnerability (`NU1903` or `NU1904`).
For a feed error, restore access. For an affected dependency, use
`dotnet nuget why <project> <package>` to locate the reference and update it.
Rerun the direct and transitive audit with
`dotnet restore AutoOrg.slnx -p:NuGetAuditMode=all -warnAsError:NU1900,NU1903,NU1904`.

To check the selection rules and gate locally:

```bash
python3 -m unittest discover -s scripts -p 'test_*.py' -v
```

## Check the shipped examples

From the repository root, use Python 3.12 and the .NET 10 SDK:

```bash
python3.12 -m venv .venv
.venv/bin/python -m pip install -e "src/python/autoorg-core" -e "src/langgraph[dev,sqlite]"

# One-time network preparation: restore the public skill pinned in aorg.lock.
# This does not update the dependency or require a Foundry account.
dotnet run --project src/core/AutoOrg.Cli -- fetch examples/TutorialVideoStudio/video-studio.aorg

.venv/bin/python scripts/verify_examples.py --report /tmp/autoorg-examples.json
```

The runner verifies every shipped spec (including the deliberately failing factory), compares shipped bundle hashes, builds every .NET example, and runs the offline examples in both runtimes. It exercises learning-curve mutations, curation, tuning, shadow evaluation, replay, scaffolding, conformance export, and .NET certification in temporary directories without changing example bindings or data. It also compiles and exercises the C# adapter snippets, executes the kernel/approval snippets below, and tests the FastAPI guide with a real local engine, SQLite, and fake judge/agent/tool adapters.

Use `--group dotnet`, `--group python`, or `--group snippets` for a smaller run, or `--group inventory` to list documentation blocks without executing examples. `--python /path/to/python` selects the interpreter containing the Python dependencies; otherwise the root `.venv` is preferred. Each child command has a 180-second timeout, adjustable with `--timeout`.

The runner builds and runs the CLI and .NET examples in Debug by default.
`--configuration Release` uses Release consistently, including generated C# snippet
projects. When the CLI was already built in that configuration, use
`--skip-cli-build` to reuse it; missing outputs fail the checks rather than
triggering a fallback build. Example projects and generated snippets still compile.

The JSON report distinguishes **executed**, **syntax-only**, **parse-only**, and **needs-context-verification** blocks. Parsing a language fragment is not semantic verification. Live apps, model calls, remote mutations, PostgreSQL, container builds, and Azure deployment are not exercised by this offline runner; they remain explicitly unverified. A zero exit code means no attempted check failed, not that those blocked paths passed. CI runs the same offline groups and retains their reports.

---

## 1. Zero-LLM formal verification (`aorg verify`)

Run this before writing any C# or Python host code:

```bash
# Static taint/policy checks + continuous tunable proofs + exhaustive adversarial-agent BFS
aorg verify examples/SalesOrg/sales-org.aorg

# Optional: export .tla + .cfg for TLC / Apalache model checking
aorg verify examples/SalesOrg/sales-org.aorg --emit-tla /tmp/tla-out

# Optional: unbounded inductive proofs (all keys, all payload values; needs z3/cvc5 or pip install z3-solver)
aorg prove examples/SalesOrg/sales-org.aorg
```

Because `OrgModelChecker` treats every AI `agent` as adversarially prompt-injected (demonic non-determinism within its declared `emits`), passing `aorg verify` proves your safety `invariant`s hold regardless of what any LLM outputs.

---

## 2. Offline unit testing the Sans-I/O `OrgStepKernel`

`OrgStepKernel` (.NET) and `PythonOrgStepKernel` (Python) perform no I/O. You can drive any actor turn synchronously in xUnit or pytest, injecting fake judge scores, fake `extern` outputs, and out-of-order envelopes.

### C# (xUnit): testing `ensures` rollback and outbox idempotency

Run this test from the repository root with `AutoOrg.Core`, `AutoOrg.Runtime`, and xUnit imported:

```csharp
var spec = AorgParser.Parse(File.ReadAllText("examples/ExternContractGate/refund-calculator.aorg"));
var kernel = new OrgStepKernel(spec);
var actor = spec.Actors.First(a => a.Name == "RefundDesk");
var initial = ActorInstanceState.CreateInitial(actor);

var env = new OrgEnvelope("env-1", "TX1", "Customer", "RefundDesk", "RefundRequest",
    new Dictionary<string, object?> { ["order_id"] = "TX1", ["captured_usd"] = 100, ["days_used"] = 5 });

// 1. Faulty extern returns 150 (> captured=100) -> kernel rolls back before touching Outbox
var bad = kernel.BeginTurn(actor, "TX1", initial, env);
var need = Assert.IsType<NeedPreCommitEffect>(bad.Advance());
var violated = Assert.IsType<ContractViolation>(bad.Resume(need.ContinuationId, 150));
Assert.Equal("ENSURES_VIOLATION", violated.Code);
Assert.Equal(false, initial.Fields["settled"]);

// 2. Valid extern returns 80 -> commits state + emits deterministic IdempotencyKey
var good = kernel.BeginTurn(actor, "TX1", initial, env);
var need2 = Assert.IsType<NeedPreCommitEffect>(good.Advance());
var committed = Assert.IsType<Committed>(good.Resume(need2.ContinuationId, 80));
var outbox = Assert.Single(committed.Outbox.OfType<InvokeIrreversibleToolOutbox>());
Assert.Equal("ExternContractGate:RefundDesk:TX1:env-1:1", outbox.IdempotencyKey);
```

### Python (pytest): testing LangGraph `interrupt()` offline with a fake judge and agent

```python
import json
from pathlib import Path
from types import SimpleNamespace
from autoorg import AgentTurnResult, AutoOrgLangGraphEngine

bundle = json.loads(Path("examples/SimpleSupportDesk/langgraph/desk.orgir.json").read_text())
payouts = []

def draft(activation, **kwargs):
    return AgentTurnResult(emitted=[{
        "envelope_id": "ag_1", "sender": activation.agent_name, "target": "RefundGateActor",
        "msg_type": "DraftResolution",
        "payload": {"ticket_id": activation.payload["ticket_id"], "reply": "Escalating $250", "refund_usd": 250},
    }])

with AutoOrgLangGraphEngine(
    bundle, "examples/SimpleSupportDesk/bindings/aorg.dev.toml",
    tools={"PaymentApi": lambda op, ctx, args: payouts.append(args) or "OK"},
) as engine:
    engine.judge_driver = SimpleNamespace(
        evaluate=lambda *args: ({"status": "Ok", "prompt_injection": 0.01}, "safe", 0),
    )
    engine.agent_runner = SimpleNamespace(run=draft)
    paused = engine.submit_external(
        "T-250", "Customer", "RefundGateActor", "CustomerTicket",
        {"ticket_id": "T-250", "body": "3-day outage, refund $250"},
    )
    assert "__interrupt__" in paused and not payouts
    engine.resume_role_task("T-250", {"response": {"approved": True}, "principal": "mgr@example.com"})
    assert payouts == [{"ticket_id": "T-250", "amount_usd": 250}]
```

---

## 3. Deterministic trace replay and contract diffing

### Replay recorded envelopes (`aorg replay`)

Capture production or test envelopes as JSON and replay them offline through `OrgStepKernel` to verify deduplication, state transitions, and invariant preservation:

```bash
aorg replay dist/desk.orgir.json traces/incident-42.json
```

### Verify safe upgrades (`aorg diff`)

Check whether an edit to your `.aorg` spec requires redeploying Plane 3 tool adapters (`REDEPLOY_REQUIRED` when `contract_sha256` changes) or qualifies for a hot-swap (`HOT_SWAP_SAFE` when only `law_sha256` changes):

```bash
aorg diff main-desk.aorg new-desk.aorg
```

Add `--impact` to also re-check the old version's guarantees against the new spec and report what the edit makes possible, even when both versions pass their own proofs (see [Behavioral policy diffs](/cli#behavioral-policy-diffs)):

```bash
aorg diff main-desk.aorg new-desk.aorg --impact --fail-on confirmed
```

### Cross-language golden parity (`aorg conformance`)

Export golden .NET kernel execution vectors and replay them in Python to prove both runtimes produce identical state fields and outbox idempotency keys:

```bash
aorg conformance examples/SimpleSupportDesk/desk.aorg \
  -o src/langgraph/tests/fixtures/desk.conformance.json
cd src/langgraph && .venv/bin/pytest -v
```

---

## 4. Dry-runs (`--mock-tools`) and simulated worlds

### Auto-stubbed dry-runs via `aorg run` and `aorg viz`

Pass `--mock-tools` to substitute every `tool` with `RecordingMockToolAdapter` and every `extern` with `ContractSatisfyingMockExternDispatcher`. No emails, refunds, or GitHub PRs leave the machine:

```bash
# Headless terminal dry-run (works offline for 0-LLM specs like learning-curve 01, 02, 05)
aorg run examples/learning-curve/02-human-gate.aorg \
  --mock-tools --auto-approve

# Interactive browser visualizer with mocked tools (safe for any org)
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.dev.toml --mock-tools --port 5186
```

### Simulated world agents and in-memory ERP books

When you want to test live LLM reasoning, negotiation, and tool calling without touching real customers or production systems:

1. **Model the outside world as a simulated agent.** In `examples/SalesOrg/sales-org.aorg`, `SimulatedCustomerAgent` roleplays eager buyers, tough enterprise CFOs, and edge-case orders against `MarketingAgent`, `SalesAgent`, and `FinanceAgent`.
2. **Swap external APIs for in-memory or ephemeral sandboxes.** Examples include `CompanyBooks` (in-memory inventory and general ledger in `examples/SalesOrg`) and `DotNetWorkspaceManager` (isolated `/tmp` build and test sandboxes in `examples/MiniSoftwareFactory`).
3. **Inspect persisted artifacts locally.** Every `json_kv`, `jsonl_hash_log` (`VerifyHashChain()`), `artifact_dir`, and `json_dir` thread store writes plain files under `data/`. You can check memory isolation and hash-chain integrity locally before binding to Cosmos DB or Foundry IQ in production.
