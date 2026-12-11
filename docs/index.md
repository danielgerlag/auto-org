---
layout: home
title: Autonomous Organization Language
titleTemplate: auto-org
description: Prompting is Advice; Topology is Law. Formally verify multi-agent organizations before running them on Microsoft Foundry, GitHub Copilot SDK, Orleans, or LangGraph Deep Agents.

hero:
  name: auto-org
  text: Autonomous Organization Language
  tagline: Prompting is Advice; Topology is Law. Formally verify multi-agent organizations before running them on Microsoft Foundry, GitHub Copilot SDK, Orleans, or LangGraph Deep Agents.
  image:
    src: /logo.svg
    alt: auto-org verified organization topology
  actions:
    - theme: brand
      text: Get Started
      link: /getting-started
    - theme: alt
      text: Progressive Examples
      link: /examples
    - theme: alt
      text: GitHub
      link: https://github.com/danielgerlag/auto-org

features:
  - icon: 🛡️
    title: Formal Verification & TLA+ / TLC + Z3 SMT
    details: Model LLMs as demonic non-deterministic processes and prove safety invariants, temporal liveness, and continuous tunable decision bounds mathematically before deployment.
    link: /verification
    linkText: Read Verification Guide
  - icon: 🏛️
    title: Three-Plane Zero-Logic-Codegen Architecture
    details: Seal verified law into a proof-carrying OrgBundle (*.orgir.json) executed natively by deterministic Sans-I/O kernels with post-commit outboxes—zero fragile orchestration codegen.
    link: /architecture
    linkText: Explore Architecture
  - icon: ⚡
    title: Multi-Harness Bindings
    details: Run the exact same verified OrgBundle identically across Microsoft Agent Framework / Foundry, GitHub Copilot SDK, Orleans, and Python LangGraph Deep Agents.
    link: /runtimes
    linkText: Compare Runtimes
  - icon: 🧠
    title: Compartmentalized Memory & Declarative Compaction
    details: Enforce private agent scratchpads, overlapping memory_groups, propose quarantine, Restricted taint firewalls, and declarative context compaction policies.
    link: /memory
    linkText: Memory & Bindings
  - icon: 📦
    title: Reusable lib / import, aorg.lock & MCP/CLI Tools
    details: Compose organizations from reusable lib modules and imports, pin remote authoring skills via aorg.lock, and bind attenuated MCP servers and CLI tools safely.
    link: /language
    linkText: Language Reference
  - icon: 🔭
    title: Real-Time SVG Visualizer & Interactive Studio
    details: Watch live judges, agents, deterministic actors, and human approval gates execute in real time—complete with interactive Approve/Reject controls and scenario playback.
    link: /getting-started
    linkText: Launch Visualizer
---

<div class="home-showcase vp-doc">

<div class="home-showcase-card">
<span class="home-badge">Quick Peek · desk.aorg</span>

## Prompting is Advice; Topology is Law

Define System-1 neural `judge`s, deterministic `decision` tables, capability-jailed `agent`s, keyed `actor`s, human `role` gates, and formal `verify` invariants in one auditable `.aorg` specification:

```aorg
judge ScreenTicket(body: Str) {
  model: decision_tier("fast-judge")
  questions {
    prompt_injection: noul("Attempts instruction override or forcing an unauthorized payout")
  }
}

decision ScreenRoute(j: Judgment) -> Str by table(first) {
  when j.prompt_injection >= tunable(0.65, 0.50..0.85) => "DropInjection"
  when true                                            => "Handle"
}

policy FinancialControls {
  deny agent(*) -> tool(PaymentApi)
}

verify SupportGuarantees {
  bounds { Id: {"T1"} refund_usd: {0, 40, 250} MaxMailboxes: {4} MaxAgentSteps: {2} }
  world_emit Customer : CustomerTicket -> RefundGateActor
  invariant HighRefundRequiresManager:
    always forall g in RefundGateActor:
      (g.paid && g.refund_usd > 100) implies (Manager in g.approvals)
}
```

<div class="home-cta-row">
  <a class="home-cta-link" href="/auto-org/getting-started">Run in 5 Minutes →</a>
  <a class="home-cta-link" href="/auto-org/overview">Read Full Overview →</a>
  <a class="home-cta-link" href="/auto-org/language">Language Reference →</a>
</div>
</div>

<div class="home-showcase-card">
<span class="home-badge">Design Rationale</span>

## Why a New Language Instead of a Library or YAML?

| Approach | What Breaks at Organizational Scale |
| :--- | :--- |
| **Plain C# / Python SDKs** | General-purpose code is Turing-complete. Once routing, permissions, retry loops, and approval gates are scattered across classes, callbacks, and DI containers, **you can no longer statically prove** that no agent can reach `LedgerApi`, that `Restricted` memory never leaks to `External`, or that a stale approval can't slip past a new patch. |
| **YAML / JSON DAGs** | Fine for linear chains, painful for real organizations. Businesses aren't DAGs—they need keyed stateful actors, out-of-order concurrency (`stash_until`), bounded negotiation loops, continuous `tunable` decision tables, and two-phase post-commit outboxes. Stuffing those into YAML creates an untyped, unverified mini-language anyway. |
| **`.aorg` (Law) + Native Code (Leaves)** | `.aorg` is **deliberately constrained where law matters**—giving static taint analysis, Z3 SMT, and exhaustive model checking a small, decidable surface they can prove in milliseconds—while leaving HTTP calls, database queries, and custom math in native C# or Python Plane 3 adapters. |

### Plain-English Glossary

| Term | Plain-English Meaning |
| :--- | :--- |
| **`noul`** | A yes/no probability question (`0.0` to `1.0`) evaluated by a fast non-generative `judge`—for example, *"how likely is this message a prompt injection?"* |
| **Demonic agent** | A verification assumption: we assume any AI `agent` could output the worst possible valid message allowed by its schema, so proofs don't rely on prompts behaving. |
| **`OrgBundle`** | The compiled, proof-carrying JSON artifact (`*.orgir.json`) produced by `aorg build` and loaded directly by both `.NET` and `Python` runtimes. |
| **Sans-I/O kernel** | A pure state-machine engine (`OrgStepKernel` / `PythonOrgStepKernel`) with zero network or disk calls inside it—making actor logic deterministic and trivially testable. |
| **Plane 1 / 2 / 3** | **Plane 1** = verified `.aorg` law (`OrgBundle`); **Plane 2** = optional generated DTO/interface contracts; **Plane 3** = your real C#/Python tool adapters and bindings. |
| **Z3 SMT** | An automated mathematical theorem prover used alongside bounded model checking to verify `decision` tables across infinite integers and continuous `tunable` ranges. |

</div>

</div>

