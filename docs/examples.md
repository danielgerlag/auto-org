---
title: Examples
description: Full dual-runtime .NET and Python applications, dedicated walkthroughs, and no-code aorg-server examples.
---

# Examples

## Walkthroughs

- **[Event-driven orders](/messaging/getting-started):** Map JSON and headers, run a stateful actor, and inspect its reply on a local broker. Try the same bundle with `aorg-server`, .NET, or Python.

- **[Verification playground](/#try-it):** In-browser refund desk (`examples/RefundPlayground/`): send a fallible agent a $10,000 request, break the approval gate, and read the verifier's counterexample. No install.
- **[6-Level Learning Curve](/learning-curve):** Progressive specs (`examples/learning-curve/`) from a 45-line zero-LLM actor to DACI protocols and taint walls.
- **[Live Treasury Bank](/live-treasury-bank):** Standalone Python bank UI + `/mcp` server wired to vanilla `aorg-server` with capability-jailed MCP tools and a `FinanceController` approval gate.
- **[Request Board](/ai-apps/tutorial):** A practice app (`examples/RequestBoard/`) starts work in an organization, you approve what matters, and your AI app hears about the result. No account or AI model.
- **[MicroSaaS Company](/micro-saas-company):** Six [guided walkthroughs](/micro-saas-company#guided-walkthroughs) on macOS, Linux and Windows. Follow a customer request, a failed rollout, an incident, a refund, a paid launch or an audit across seven local vendor APIs. No model key required for rehearsal.
- **[Memory Compartments](/memory-compartments):** Private agent scratchpads, overlapping `group` ACLs, `Restricted` taint walls, and 4 concrete storage backends.
- **[SLA Reminder Desk](/sla-reminder-desk):** Zero-LLM example comparing ephemeral `timer` and durable repeating `reminder`, cancellation, temporal liveness, and restart recovery in `aorg-server`.
- **[GitHub Software Factory](/github-factory-tutorial):** Issue triage, coding/review agents, unit tests, sandboxes, and automated PRs against a real GitHub repo.
- **[Self-Learning Loop](/self-learning-tutorial):** Offline quarantine curation (`aorg curate`), bounded threshold optimization (`aorg learn`), and shadow testing (`aorg shadow-report`).
- **[Structural Redesign](/structural-redesign):** `examples/RefundDeskRedesign/` proposes a verified routing change from recorded history with `aorg redesign` and promotes it only with a signed `FinanceController` approval.

---

## Dual-runtime apps (`.NET 10` MAF and `Python 3.12` LangGraph)

Every app below ships side-by-side `.NET 10` (`maf/`) and `Python 3.12` (`langgraph/`) implementations sharing the same `.aorg` spec, compiled `*.orgir.json` bundle, and `bindings/aorg.dev.toml`.

> **Python setup:** Install `pip install --pre autoorg-langgraph` (or create a local clone venv with `cd src/langgraph && python3.12 -m venv .venv && .venv/bin/pip install -e ".[dev,deepagents]" && source .venv/bin/activate && cd ../..`), then run any `python examples/...` command below.
>
> **Foundry apps:** Apps marked **Foundry** read `FOUNDRY_ENDPOINT` from `.env` (or your shell). Authenticate via `az login` or [configure a Foundry API key](/foundry#authentication). Edit the deployment names in `bindings/aorg.dev.toml` to match your resource.
>
> **Other providers:** The .NET and Python hosts both take the model provider from the bindings file. Ready-to-run Amazon Bedrock (`bindings/aorg.bedrock.toml`) and Google Vertex AI (`bindings/aorg.vertex.toml`) overlays ship with `SimpleSupportDesk`, `SecurityScanner`, and `GitHubSoftwareFactory`, and `MicroSaaSCompany` supports `--provider bedrock` and `--provider vertex`. See [Amazon Bedrock](/bedrock), [Google Vertex AI](/vertex), [OpenRouter](/openrouter), and [GitHub Copilot](/copilot).

| # | Example | Mode | What it covers | MAF (`.NET 10`) | LangGraph (`Python 3.12`) |
| :---: | :--- | :---: | :--- | :--- | :--- |
| 1 | `ExternContractGate` | Offline | Host-code `extern ... ensures` postcondition checks and automatic rollback | `dotnet run --project examples/ExternContractGate/maf` | `python examples/ExternContractGate/langgraph/app.py` |
| 2 | `SelfTuningFraudDesk` | Offline | Quarantine `aorg curate` + in-spec `curate`, offline `aorg learn`, `[shadow]` + `aorg shadow-report` ([Walkthrough](/self-learning-tutorial)) | `dotnet run --project examples/SelfTuningFraudDesk/maf` | `python examples/SelfTuningFraudDesk/langgraph/app.py` |
| 3 | `SimpleSupportDesk` | Foundry | Starter org: 1 judge, 2 decisions, 1 agent, 1 actor, `Manager` gate, outbox payout | `dotnet run --project examples/SimpleSupportDesk/maf` | `python examples/SimpleSupportDesk/langgraph/app.py` |
| 4 | `RememberingChatBot` | Foundry | Azure-deployable web chat app, cross-session KV + vector memory, `[thread_field]`, secret guard | `dotnet run --project examples/RememberingChatBot/maf` (`:8080`) | `python examples/RememberingChatBot/langgraph/app.py` (`:8080`) |
| 5 | `MemoryCompartments` | Foundry | `private_memory`, overlapping groups, `Restricted` wall, SHA-256 artifacts, hash-chained log ([Walkthrough](/memory-compartments)) | `dotnet run --project examples/MemoryCompartments/maf` | `python examples/MemoryCompartments/langgraph/app.py` |
| 6 | `SocialGraph` | Foundry | Live SVG web app of 4 persona agents chatting randomly with proven `hops <= 4` termination | `dotnet run --project examples/SocialGraph/maf` (`:8082`) | `python examples/SocialGraph/langgraph/app.py` (`:8082`) |
| 7 | `MiniSoftwareFactory` | Foundry | Multi-model coding & review (configurable in TOML), real `.NET 10` CI, hash-pinned `TechLead` gate | `dotnet run --project examples/MiniSoftwareFactory/maf` | `python examples/MiniSoftwareFactory/langgraph/app.py` |
| 8 | `GitHubSoftwareFactory` | Foundry + GitHub | Connected to a real GitHub repo: issue triage -> bug/feature agents -> `unittest` -> review -> PR ([Walkthrough](/github-factory-tutorial)) | `dotnet run --project examples/GitHubSoftwareFactory/maf -- --repo owner/repo --issue 1` | `python examples/GitHubSoftwareFactory/langgraph/app.py --repo owner/repo --issue 2` |
| 9 | `GitKnowledgeDesk` | Foundry + GitHub | Git-backed `memory-graph` remote sync with quarantined knowledge proposals | `dotnet run --project examples/GitKnowledgeDesk/maf` | `python examples/GitKnowledgeDesk/langgraph/app.py` |
| 10 | `SalesOrg` | Foundry | Marketing -> simulated customer -> sales negotiation (`SalesVP` gate) -> finance ledger and stock | `dotnet run --project examples/SalesOrg/maf` | `python examples/SalesOrg/langgraph/app.py` |
| 11 | `TutorialVideoStudio` | Foundry | Storyboard -> script + Producer gate -> voiceover + animated SVG diagrams + live Playwright recording -> QA -> `ffmpeg` MP4 | `dotnet run --project examples/TutorialVideoStudio/maf` | `python examples/TutorialVideoStudio/langgraph/app.py` |
| 12 | `DocumentReviewDesk` | Foundry | Typed `File` and `List<File>` attachments, document review and report delivery | `dotnet run --project examples/DocumentReviewDesk/maf` | `python examples/DocumentReviewDesk/langgraph/app.py` |
| 13 | `SecurityScanner` | Foundry + GitHub | Parallel Kimi K3 + DeepSeek security audit -> collator agent -> capped GitHub issue outbox (supports Foundry, Copilot SDK BYOK, DeepAgents, and Mission Control) | `dotnet run --project examples/SecurityScanner/maf -- --repo owner/repo --dry-run` | `python examples/SecurityScanner/langgraph/app.py --repo owner/repo --dry-run` |

Plus **`examples/EnterpriseOrderFlow/`** (Offline CLI): covers cost/token `budget`s, multi-domain composition, Monte Carlo `aorg simulate`, and zero-downtime `migrate` upgrades (see [Enterprise-scale composition](/enterprise-scale)).

---

## Run examples directly in `aorg-server` (no host code)

Five examples wire all models, memory backends, and MCP tools declaratively and run in vanilla `aorg-server` with no custom org host code and no `--mock-tools`:

```bash
# Offline, zero config (pure actor + decision table)
aorg-server --spec examples/learning-curve/01-hello-actor.aorg --ui --watch

# SLA Reminder Desk (offline, zero LLM keys, durable json_dir reminders)
aorg-server --spec examples/SlaReminderDesk/sla-desk.aorg \
  --bindings examples/SlaReminderDesk/bindings/aorg.dev.toml --ui --watch

# RememberingChatBot (requires FOUNDRY_ENDPOINT)
aorg-server --spec examples/RememberingChatBot/chatbot.aorg \
  --bindings examples/RememberingChatBot/bindings/aorg.dev.toml --ui --watch

# MemoryCompartments (requires FOUNDRY_ENDPOINT; starts from existing data/ without pre-seeding)
aorg-server --spec examples/MemoryCompartments/memory-demo.aorg \
  --bindings examples/MemoryCompartments/bindings/aorg.dev.toml --ui --watch

# GitKnowledgeDesk (requires FOUNDRY_ENDPOINT, MEMORY_GRAPH_REMOTE, GITHUB_TOKEN)
aorg-server --spec examples/GitKnowledgeDesk/knowledge-desk.aorg \
  --bindings examples/GitKnowledgeDesk/bindings/aorg.dev.toml --ui --watch

# LiveTreasuryBank (requires FOUNDRY_ENDPOINT + `python3 examples/LiveTreasuryBank/app/server.py` for its live UI & /mcp server)
aorg-server --spec examples/LiveTreasuryBank/treasury.aorg \
  --bindings examples/LiveTreasuryBank/bindings/aorg.dev.toml --ui --watch

# SecurityScanner (requires FOUNDRY_ENDPOINT + `gh` CLI; set SECURITY_SCANNER_DRY_RUN=1 to preview issues in Mission Control)
SECURITY_SCANNER_DRY_RUN=1 aorg-server --spec examples/SecurityScanner/scanner.aorg \
  --bindings examples/SecurityScanner/bindings/aorg.dev.toml --ui --watch
```

All other examples declare `tool` or `extern` handlers implemented in C# or Python. Pass `--mock-tools` to stub them in `aorg-server`, or bind them declaratively in TOML. See [No-code server (`aorg-server`)](/server) for `curl` ingress examples and declarative tool bindings.
