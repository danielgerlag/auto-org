---
layout: home
title: Autonomous Organization Language
titleTemplate: auto-org
description: Prompting is advice. Topology is law. Verify multi-agent rules, permissions, and human approval gates before running them on .NET or Python.

hero:
  name: auto-org
  text: Prompting is advice. Topology is law.
  tagline: An AI agent can recommend a refund. It cannot issue one without the required approval. Write permissions, approval gates, and invariants in one .aorg file, check them offline, and run the same bundle on .NET 10 or Python 3.12.
  image:
    src: /logo.svg
    alt: auto-org verified organization topology
  actions:
    - theme: brand
      text: Try it in your browser
      link: '#try-it'
    - theme: alt
      text: Install aorg
      link: /installing
    - theme: alt
      text: Plain-English overview
      link: /overview
    - theme: alt
      text: Progressive examples
      link: /examples
    - theme: alt
      text: GitHub
      link: https://github.com/danielgerlag/auto-org
---

<script setup>
import refundDesk from '../examples/RefundPlayground/playground.trace.json'
</script>

<div class="home-showcase vp-doc">

<div class="home-showcase-card">
<span class="home-badge">Try it now · no install, no keys</span>

## Break an approval gate and watch the verifier catch it {#try-it}

An AI agent handles refund requests. It can be wrong or prompt-injected, so it may only *propose* a refund; a deterministic `RefundGate` actor decides whether money moves, and refunds over $1,000 need FinanceLead's approval. Send the agent a $10,000 request, then weaken the rule and run the verifier. It finds a concrete counterexample and points at the instruction that let it through. Repair the rule and the guarantee holds again.

<VerificationPlayground :trace="refundDesk" source-base="https://github.com/danielgerlag/auto-org/blob/main" />
</div>

<div class="home-showcase-card">
<span class="home-badge">Start here</span>

## Three ways to try `auto-org`

Choose the track that matches your machine. The first two need **no Azure account and no API keys**:

| Track | Prerequisites | First command |
| :--- | :--- | :--- |
| **1. Verify & visualize rules offline** | `.NET 10 SDK` + git clone | `aorg verify examples/learning-curve/01-hello-actor.aorg` then `aorg viz examples/learning-curve/02-human-gate.aorg --mock-tools --port 5180` |
| **2. Run a shipped Python bundle** | `Python 3.12+` + git clone (no `.NET` needed until you edit `.aorg`) | `pip install --pre autoorg-langgraph` then `python examples/ExternContractGate/langgraph/app.py` |
| **3. Run live AI agents & judges** | Microsoft Foundry + `az login` + `.env` | `aorg viz examples/SimpleSupportDesk/desk.aorg --bindings examples/SimpleSupportDesk/bindings/aorg.dev.toml --mock-tools --port 5180` |

In a clone of `main`, run `aorg` as `dotnet run --project src/core/AutoOrg.Cli --` so the CLI matches the examples' grammar; with an installed release, clone the matching tag instead ([details](/installing#match-the-cli-to-the-examples)).

<div class="home-cta-row">
  <a class="home-cta-link" href="/installing">Install aorg →</a>
  <a class="home-cta-link" href="/overview">Read Plain-English Overview →</a>
  <a class="home-cta-link" href="/examples">Browse 6 Levels & 12 Apps →</a>
</div>
</div>

<div class="home-showcase-card">
<span class="home-badge">End-to-end workflow</span>

## How an organization goes from `.aorg` spec to production

Click any stage below to inspect the command, artifact, and execution path.

<OrgWorkflowDiagram />
</div>

<div class="home-features-grid">
  <a class="home-feature-card" href="/installing">
    <h3>Install CLI, server, or SDKs</h3>
    <p>Install standalone binaries or .NET global tools for <code>aorg</code> and <code>aorg-server</code>, add the .NET or Python SDK, and scaffold a project with <code>aorg init</code>.</p>
    <span class="home-feature-link">Install →</span>
  </a>
  <a class="home-feature-card" href="/examples">
    <h3>6-level ladder & 13 dual-runtime apps</h3>
    <p>Climb from a zero-LLM actor to human gates, jailed agents, fast judges, concurrency, and full dual-runtime .NET + Python applications.</p>
    <span class="home-feature-link">Explore examples →</span>
  </a>
  <a class="home-feature-card" href="/verification">
    <h3>Verification: static, SMT, and model checking</h3>
    <p>Treat AI agents as adversarial. Check tool policies statically, prove decision tables across infinite integers, and exhaustively test interleavings.</p>
    <span class="home-feature-link">Verification guide →</span>
  </a>
  <a class="home-feature-card" href="/runtimes">
    <h3>One bundle, five runtimes</h3>
    <p>Run the exact same compiled OrgBundle (*.orgir.json) on Microsoft Foundry, Amazon Bedrock, Google Vertex AI, Copilot SDK, Orleans, LangGraph, or Deep Agents via TOML bindings.</p>
    <span class="home-feature-link">Compare runtimes →</span>
  </a>
  <a class="home-feature-card" href="/memory">
    <h3>Compartmentalized memory & compaction</h3>
    <p>Enforce private agent scratchpads, scoped memory groups, propose quarantine queues, Restricted taint walls, and declarative context compaction.</p>
    <span class="home-feature-link">Memory & bindings →</span>
  </a>
  <a class="home-feature-card" href="/language">
    <h3>`.aorg` language reference</h3>
    <p>Complete grammar, declaration index, actor handler statements, diagnostic codes (AORG001–AORG025), and reusable libraries and pinned skills.</p>
    <span class="home-feature-link">Language reference →</span>
  </a>
</div>

<div class="home-showcase-card">
<span class="home-badge">Design rationale & glossary</span>

## Why a dedicated rule language instead of a library, YAML, or policy engine?

| Approach | What breaks at organizational scale |
| :--- | :--- |
| **Plain C# / Python SDKs & prompt guardrails** | Prompts fail under injection, and once routing, retries, and approval gates scatter across general-purpose classes, you can no longer prove that no agent reaches `PaymentApi` or that a stale approval cannot slip past a new edit. |
| **Stateless policy engines (OPA / Cedar)** | Great for single-request allow/deny, but multi-agent safety is stateful and concurrent (human sign-off bound to an exact diff hash, out-of-order messages, post-commit outboxes). |
| **YAML / JSON DAGs** | Linear chains are easy; keyed stateful actors, `stash_until` concurrency, bounded retries, and `tunable` decision tables turn YAML into an untyped, unverified mini-language anyway. |
| **`.aorg` (law) + native code (leaves)** | `.aorg` stays deliberately small where rules matter so static analysis, SMT, and model checking run in milliseconds, while HTTP calls, SQL queries, and custom math stay in native C# or Python adapters. |

### Plain-English glossary

| Term | Meaning |
| :--- | :--- |
| `actor` / `agent` | An `actor` is a deterministic state machine that owns state and enforces rules; an `agent` is an LLM worker that can only propose messages and call allowed tools. |
| `judge` / `noul` | A fast non-generative classifier; `noul("...")` asks a yes/no probability question (`0.0`–`1.0`) such as prompt-injection likelihood. |
| `decision` / `role` | A `decision` is a pure rule table or scoring function; a `role` is a human approver with an SLA and deterministic timeout behavior. |
| Demonic agent | A verification assumption: the checker assumes any AI `agent` can emit the worst valid message allowed by its schema, so proofs never depend on prompts behaving. |
| `OrgBundle` | The compiled, proof-carrying JSON artifact (`*.orgir.json`) emitted by `aorg build` and loaded by both `.NET` and `Python` runtimes. |
| Plane 1 / 2 / 3 | Plane 1 is the verified `.aorg` law (`OrgBundle`). Plane 2 is optional generated DTO and tool interfaces. Plane 3 is your C# or Python tool adapters and TOML bindings. |
| Z3 SMT | An automated theorem prover paired with bounded model checking to verify `decision` tables across infinite integers and continuous `tunable` intervals. |

</div>

</div>

