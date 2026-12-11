# Autonomous Organization Language (`auto-org` / `.aorg`) — v1

> **Prompting is Advice; Topology is Law.**
> A dense, formally verifiable DSL and Three-Plane execution platform for building autonomous organizations out of **System-1 Neural Judges**, **Generative AI Agents**, **Deterministic Decisions & Actors**, **Compartmentalized Memories**, and **Human Governance Roles**.

## Three-Plane Architecture

| Plane | Packages / Artifacts | Responsibility |
| :--- | :--- | :--- |
| **Plane 1 — Verified Law** | `src/core/*`, `src/maf/*`, `src/langgraph` | Compiles `.aorg` into a proof-carrying **`OrgBundle`** (`contract_sha256` + `law_sha256` + structured JSON IR). Executes actors via a pure Sans-I/O two-phase **`OrgStepKernel`** (`envelope_id` dedup, `stash_until`, `ensures`/invariant rollback, post-commit idempotent Outbox) and materializes native **Microsoft Agent Framework / Orleans** or **LangGraph** primitives—**zero logic codegen**. |
| **Plane 2 — Zero-Logic Contracts** | `src/maf/AutoOrg.Contracts.Generator` (Roslyn), `aorg contracts --lang python\|csharp` | Optional DTO records, enums, typed `I*Tool` / `Protocol` interfaces, and name constants—zero control flow or framework imports. |
| **Plane 3 — Leaves & Bindings** | `examples/<Name>/{maf,langgraph}`, `bindings/aorg.<env>.toml`, `skills/` | Developer- or coding-agent-owned tool adapters, `extern fn`s, `external_impl` custom agents, and environment bindings (validating `[tunables]` against proven `[min..max]` bounds). |

---

## Quickstart

### 1. Run the `aorg` CLI
```bash
# Verify a spec (static/taint checks + continuous tunable interval proofs + exhaustive model checking)
dotnet run --project src/core/AutoOrg.Cli -- verify examples/SimpleSupportDesk/desk.aorg

# Seal a proof-carrying OrgBundle + emit Python Plane 2 contracts
dotnet run --project src/core/AutoOrg.Cli -- build examples/SimpleSupportDesk/desk.aorg -o /tmp/desk.orgir.json
dotnet run --project src/core/AutoOrg.Cli -- contracts examples/SimpleSupportDesk/desk.aorg --lang python

# Check whether an org edit is a safe zero-rebuild hot-swap or requires adapter redeploy
dotnet run --project src/core/AutoOrg.Cli -- diff old.aorg new.aorg

# Launch the interactive real-time SVG network visualizer for any .aorg spec
dotnet run --project src/core/AutoOrg.Cli -- viz examples/SimpleSupportDesk/desk.aorg --port 5180

# Scaffold a new starter project (`foundry` or `langgraph`)
dotnet run --project src/core/AutoOrg.Cli -- init ./my-org --target foundry
```

### 2. Run the Examples on BOTH MAF (`.NET 10`) and LangGraph (`Python 3.12`)
Every runnable example shares the same `.aorg` law and `bindings/aorg.dev.toml` at the example root, with symmetric `maf/` and `langgraph/` folders:

```bash
# 1. SimpleSupportDesk (1 actor, 1 agent, 1 judge, 2 decisions, 1 human role, 1 tool)
dotnet run --project examples/SimpleSupportDesk/maf
src/langgraph/.venv/bin/python examples/SimpleSupportDesk/langgraph/app.py

# 2. RememberingChatBot (Web UI at http://localhost:8080, cross-session JSON KV + Foundry vectors + threads)
dotnet run --project examples/RememberingChatBot/maf
src/langgraph/.venv/bin/python examples/RememberingChatBot/langgraph/app.py

# 3. MemoryCompartments (private_memory, overlapping groups, Restricted wall, SHA-256 hash-chained log)
dotnet run --project examples/MemoryCompartments/maf
src/langgraph/.venv/bin/python examples/MemoryCompartments/langgraph/app.py

# 4. MiniSoftwareFactory (gpt-6.2-sol Responses API + DeepSeek-V4-Flash + real .NET 10 CI + TechLead gate)
dotnet run --project examples/MiniSoftwareFactory/maf
src/langgraph/.venv/bin/python examples/MiniSoftwareFactory/langgraph/app.py

# 5. SocialGraph (Web UI at http://localhost:8082 — 4 persona agents chatting randomly across an SVG graph)
dotnet run --project examples/SocialGraph/maf
src/langgraph/.venv/bin/python examples/SocialGraph/langgraph/app.py

# 6. GitHubSoftwareFactory (real GitHub repo issue triage -> BugFixer/FeatureBuilder -> unittest -> DeepSeek review -> PR!)
dotnet run --project examples/GitHubSoftwareFactory/maf -- --repo danielgerlag/auto-org-factory-demo --issue 1
src/langgraph/.venv/bin/python examples/GitHubSoftwareFactory/langgraph/app.py --repo danielgerlag/auto-org-factory-demo --issue 2 --issue 3

# 7. SalesOrg (Marketing -> SimulatedCustomer -> Sales negotiation + VP gate -> Finance ledger & stock!)
dotnet run --project examples/SalesOrg/maf
src/langgraph/.venv/bin/python examples/SalesOrg/langgraph/app.py
```

### 3. Run All `.NET` and `Python / LangGraph / Z3` Verification Tests
```bash
# .NET 10 (Core, Verify, Roslyn Contracts, Foundry Harness, live Orleans Silo, Visualizer, CLI E2E)
dotnet test AutoOrg.slnx

# Python 3.12 (shared .NET golden conformance vectors, TOML bounds, LangGraph interrupt(), Z3 SMT)
cd src/langgraph && .venv/bin/pytest -v
```

---

## Repository Layout

- `src/core/` — Target-agnostic `.aorg` toolchain:
  - `AutoOrg.Core` — `.aorg` parser, AST, static/taint/two-phase analyzer, `OrgBundle`, `OrgStepKernel`, `OrgBindingsLoader`, `ContractCodeEmitter`.
  - `AutoOrg.Verify` — Exhaustive BFS model checker (`stash_until`, demonic agents, judge intervals), `DecisionIntervalProver`, `TlaEmitter`, `ConformanceExporter`.
  - `AutoOrg.Visualizer` — Domain-agnostic live SVG network + SSE telemetry server.
  - `AutoOrg.Cli` — `aorg` CLI (`verify`, `build`, `contracts`, `diff`, `conformance`, `replay`, `run`, `viz`, `init`).
- `src/maf/` — Microsoft Agent Framework / Microsoft Foundry / Orleans (`.NET 10`) target:
  - `AutoOrg.Runtime.Foundry` — MAF `ResponsesClient` + `ChatClientAgent`, `OrgHarnessEnforcingChatClient`, `FoundryJudgeDriver`, concrete memory backends, `IAgentThreadStore`.
  - `AutoOrg.Runtime.Orleans` — Generic `OrgActorGrain` with crash-safe persisted `Outbox` and Orleans Reminders for `role` SLA `on_timeout`.
  - `AutoOrg.Contracts.Generator` — Plane 2 Roslyn incremental source generator (`*.Contracts.g.cs`).
- `src/langgraph/` — LangGraph (`Python 3.12`) target:
  - `autoorg` — `PythonOrgStepKernel`, `AutoOrgLangGraphEngine` (`StateGraph` + `interrupt()`), Foundry drivers, concrete memory backends, Z3 SMT verifier.
  - `tests` — Cross-runtime golden conformance, concrete memory/thread, and Z3 proof pytest suite.
- `examples/` — Progressive `learning-curve/` specs (`01`–`06`) plus 7 isolated dual-runtime live apps (`SimpleSupportDesk`, `RememberingChatBot`, `MemoryCompartments`, `MiniSoftwareFactory`, `SocialGraph`, `GitHubSoftwareFactory`, `SalesOrg`), each with shared `*.aorg` + `bindings/` and symmetric `maf/` & `langgraph/` folders.
- `tests/AutoOrg.Tests` — `.NET 10` xUnit verification suite.
- `skills/` — `auto-org-author` and `auto-org-implement` agent skills.
- `editors/vscode-aorg` — VS Code TextMate syntax highlighting extension for `.aorg`.
- `docs/` — GitHub Pages documentation site (enable via **Settings → Pages → Deploy from branch → `/docs`**).
- `ROADMAP.md` — Project roadmap from v1.0 through v1.1 durability, v1.2 closed-loop learning, and v2.0 enterprise composition.
- `brainstorm/` — Complete design specifications and empirical experiment logs (`01`–`12`).
