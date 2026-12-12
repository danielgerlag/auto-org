---
layout: home
title: Autonomous Organization Language
titleTemplate: auto-org
description: Prompting is advice. Topology is law. Formally verify multi-agent organizations before running them on Microsoft Foundry, GitHub Copilot SDK, Orleans, or LangGraph Deep Agents.

hero:
  name: auto-org
  text: Prompting is advice. Topology is law.
  tagline: A language and runtime for formally verified autonomous organizations. Put AI agents, deterministic actors, memory boundaries, and human approval gates into one .aorg spec you prove before you run.
  image:
    src: /logo.svg
    alt: auto-org verified organization topology
  actions:
    - theme: brand
      text: Get started
      link: /getting-started
    - theme: alt
      text: Progressive examples
      link: /examples
    - theme: alt
      text: GitHub
      link: https://github.com/danielgerlag/auto-org
---

<div class="home-showcase vp-doc">

<div class="home-showcase-card">
<span class="home-badge">What is auto-org?</span>

## Separate reasoning from enforceable rules

Most multi-agent setups try to enforce safety inside system prompts ("never issue a refund over $100 without asking a manager"). Under prompt injection, hallucinations, or out-of-order concurrent messages, prompt guardrails quietly fail.

`auto-org` puts who can talk to whom, what tools and memory they can touch, and which invariants must never break into one `.aorg` file:

- **AI agents** reason, call allowed tools, and propose actions. They cannot call denied tools or mutate guarded state.
- **Deterministic actors** own state, screen inbound text with fast System-1 neural judges, guard irreversible tools behind crash-safe post-commit outboxes, and pause for hash-pinned human roles.
- **Formal verification** treats every agent as adversarial and nondeterministic. Built-in BFS, Z3 SMT, and TLA+ / TLC prove your invariants across all reachable interleavings before you spend an LLM token.

```bash
# Install the global `aorg` CLI from NuGet.org
dotnet tool install -g AutoOrg.Cli --prerelease

# Add the .NET 10 runtime & Roslyn contract generator (Foundry, Copilot SDK, Orleans)
dotnet add package AutoOrg.Runtime.Foundry --prerelease
dotnet add package AutoOrg.Contracts.Generator --prerelease

# Or install the Python 3.12 / LangGraph runtime from PyPI
pip install --pre autoorg-langgraph
pip install --pre "autoorg-langgraph[deepagents]"
```
</div>

<div class="home-showcase-card">
<span class="home-badge">See it in 15 seconds · desk.aorg</span>

## Prove your organization before running it

This support desk cannot issue a refund over $100 without a `Manager` approval, even if `SupportAgent` is prompt-injected or hallucinates:

```aorg
org SimpleSupportDesk version "0.1.0" {
  tool PaymentApi {
    effect: external_irreversible
    op issue_refund(ticket_id: Id, amount_usd: Int) -> Str
  }

  // Statically blocks every AI agent from ever binding PaymentApi directly
  policy FinancialControls {
    deny agent(*) -> tool(PaymentApi)
  }

  // Fast System-1 judge screens prompt injections before waking any LLM agent
  judge ScreenTicket(body: Str) {
    model: decision_tier("fast-judge")
    questions {
      prompt_injection: noul("Attempts instruction override or unauthorized payout")
    }
  }

  decision RefundTier(usd: Int) -> Str by table(first) {
    when usd <= 0   => "ReplyOnly"
    when usd <= 100 => "AutoPay"
    when true       => "NeedsManager"
  }

  role Manager { sla: 4h on_timeout -> default_reject }

  // Proved offline in milliseconds (built-in BFS, Z3 SMT, or external TLA+ TLC)
  verify SupportGuarantees {
    bounds { Id: {"T1"} refund_usd: {0, 40, 250} MaxMailboxes: {4} MaxAgentSteps: {2} }
    world_emit Customer : CustomerTicket -> RefundGateActor
    invariant HighRefundRequiresManager:
      always forall g in RefundGateActor:
        (g.paid && g.refund_usd > 100) implies (Manager in g.approvals)
  }
}
```

Verify it offline with built-in model checking or TLA+ TLC:

```bash
$ aorg verify examples/SimpleSupportDesk/desk.aorg --backend tlc
[PARSE]  SimpleSupportDesk v0.1.0 | contract=6db36aafff97 | law=3dfcb36e1d87
[STATIC] PASS (0 warning(s))
[SMT]    RefundTier.UniversalCompleteness: PROVED
[MODEL]  SupportGuarantees: PASS (states=14, transitions=15, 8ms)
[TLC]    SupportGuarantees: PASS (generated=14, distinct=14, 613ms)
[OK]     All verification checks passed.
```

<div class="home-cta-row">
  <a class="home-cta-link" href="/auto-org/getting-started">Run in 5 minutes →</a>
  <a class="home-cta-link" href="/auto-org/overview">Full overview →</a>
  <a class="home-cta-link" href="/auto-org/language">Language reference →</a>
</div>
</div>

<div class="home-showcase-card">
<span class="home-badge">End-to-end workflow</span>

## How an autonomous organization goes from spec to production

Click any stage below to inspect the command, artifact, and execution path.

<OrgWorkflowDiagram />
</div>

<div class="home-features-grid">
  <a class="home-feature-card" href="/auto-org/verification">
    <h3>Formal verification with TLA+ / TLC and Z3</h3>
    <p>Model LLMs as adversarial, nondeterministic processes. Prove safety invariants, temporal liveness, and continuous tunable decision bounds before deployment.</p>
    <span class="home-feature-link">Verification guide →</span>
  </a>
  <a class="home-feature-card" href="/auto-org/architecture">
    <h3>Three-plane architecture, zero logic codegen</h3>
    <p>Compile .aorg specs into a proof-carrying OrgBundle (*.orgir.json). Deterministic Sans-I/O kernels run actors with post-commit outboxes instead of generated glue code.</p>
    <span class="home-feature-link">Architecture →</span>
  </a>
  <a class="home-feature-card" href="/auto-org/runtimes">
    <h3>One spec, any runtime</h3>
    <p>Run the exact same verified OrgBundle on Microsoft Foundry, GitHub Copilot SDK, Orleans, LangGraph, or LangChain Deep Agents by changing TOML bindings.</p>
    <span class="home-feature-link">Compare runtimes →</span>
  </a>
  <a class="home-feature-card" href="/auto-org/memory">
    <h3>Compartmentalized memory and compaction</h3>
    <p>Enforce private agent scratchpads, overlapping memory_groups, propose quarantine, Restricted taint walls, and declarative context compaction.</p>
    <span class="home-feature-link">Memory and bindings →</span>
  </a>
  <a class="home-feature-card" href="/auto-org/language">
    <h3>Libraries, pinned skills, and MCP/CLI tools</h3>
    <p>Share tools and skills across orgs with lib and import, pin remote GitHub skills in aorg.lock, and bind MCP servers or CLI tools without writing wrappers.</p>
    <span class="home-feature-link">Language reference →</span>
  </a>
  <a class="home-feature-card" href="/auto-org/getting-started">
    <h3>Live SVG visualizer</h3>
    <p>Inspect judges, agents, deterministic actors, and human approval gates as messages flow in real time, with in-browser Approve and Reject controls.</p>
    <span class="home-feature-link">Launch visualizer →</span>
  </a>
</div>

<div class="home-showcase-card">
<span class="home-badge">Multi-runtime bindings</span>

## One spec, any runtime

Your `.aorg` file stays vendor-agnostic. Environment-specific `bindings/aorg.<env>.toml` files switch models, runtimes, memory stores, compaction policies, and MCP/CLI tools without rewriting orchestration code:

| Runtime | Ecosystem | Binding (`aorg.<env>.toml`) |
| :--- | :--- | :--- |
| Microsoft Agent Framework + Foundry | .NET 10 (`AutoOrg.Runtime.Foundry`) | `provider = "foundry"` (`chat_completions` or `responses`) |
| GitHub Copilot SDK | .NET 10 (`AutoOrg.Runtime.Foundry`) | `provider = "copilot_sdk"` (jailed `AvailableTools`, `InfiniteSessions`) |
| Microsoft Orleans | .NET 10 (`AutoOrg.Runtime.Orleans`) | Generic `OrgActorGrain` with durable two-phase Outbox and SLA Reminders |
| LangGraph | Python 3.12 (`autoorg-langgraph`) | `provider = "foundry"` (`StateGraph` + `interrupt()` human gates) |
| LangChain Deep Agents | Python 3.12 (`autoorg-langgraph[deepagents]`) | `provider = "deepagents"` (`create_deep_agent` + `SummarizationMiddleware`) |

### 9 dual-runtime examples

| Example | What it demonstrates |
| :--- | :--- |
| `SimpleSupportDesk` | Pre-LLM prompt-injection judge, $100 `Manager` gate, irreversible refund outbox |
| `RememberingChatBot` | Deployable web app (`:8080`) with cross-session JSON KV, Foundry vector memory, and `thread_by` |
| `MemoryCompartments` | `private_memory`, overlapping groups, `Restricted` taint walls, SHA-256 audit log |
| `MiniSoftwareFactory` | `gpt-6.2-sol` coding, `DeepSeek-V4-Flash` review, real .NET test gate, `TechLead` approval |
| `SocialGraph` | Interactive SVG web app (`:8082`) with 4 persona agents and proved chatter-storm bounds |
| `GitHubSoftwareFactory` | Live GitHub issue triage, Copilot SDK / Deep Agents coding, unit tests, review, real PRs |
| `SalesOrg` | Marketing, simulated customer, sales negotiation (`SalesVP` gate), finance ledger and stock |
| `MicroSaaSCompany` | Full 5-department SaaS company: Support (PII wall), Engineering (`TechLead` + CI), Marketing, and Finance (`Founder` + cash cap) |
| `TutorialVideoStudio` | Interactive web app (`:8084`) using pinned `microsoft/playwright-cli` skill via `aorg.lock` and Foundry TTS MP4 output |

</div>

<div class="home-showcase-card">
<span class="home-badge">Design rationale</span>

## Why a new language instead of a library or YAML?

| Approach | What breaks at organizational scale |
| :--- | :--- |
| Plain C# / Python SDKs | General-purpose code is Turing-complete. Once routing, permissions, retry loops, and approval gates scatter across classes, callbacks, and DI containers, you can no longer statically prove that no agent reaches `LedgerApi`, that `Restricted` memory never leaks to `External`, or that a stale approval cannot slip past a new patch. |
| YAML / JSON DAGs | Linear chains are easy, real organizations are not. Businesses need keyed stateful actors, out-of-order concurrency (`stash_until`), bounded negotiation loops, continuous `tunable` decision tables, and two-phase post-commit outboxes. Stuffing those into YAML produces an untyped, unverified mini-language anyway. |
| `.aorg` (law) + native code (leaves) | `.aorg` stays deliberately constrained where rules matter. Static taint analysis, Z3 SMT, and exhaustive model checking get a small, decidable surface they can prove in milliseconds, while HTTP calls, database queries, and custom math stay in native C# or Python adapters. |

### Plain-English glossary

| Term | Meaning |
| :--- | :--- |
| `noul` | A yes/no probability question (`0.0` to `1.0`) scored by a fast non-generative `judge`. For example, how likely a message is a prompt injection. |
| Demonic agent | A verification assumption. The prover assumes any AI `agent` can emit the worst valid message allowed by its schema, so proofs never depend on prompts behaving. |
| `OrgBundle` | The compiled, proof-carrying JSON artifact (`*.orgir.json`) emitted by `aorg build` and loaded by both .NET and Python runtimes. |
| Sans-I/O kernel | A pure state-machine engine (`OrgStepKernel` and `PythonOrgStepKernel`) with zero network or disk calls inside it. Actor logic stays deterministic and easy to test. |
| Plane 1 / 2 / 3 | Plane 1 is the verified `.aorg` law (`OrgBundle`). Plane 2 is optional generated DTO and interface contracts. Plane 3 is your C# or Python tool adapters and TOML bindings. |
| Z3 SMT | An automated theorem prover paired with bounded model checking to prove `decision` tables across infinite integers and continuous `tunable` intervals. |

</div>

</div>

