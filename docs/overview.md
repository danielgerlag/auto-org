---
title: Overview
description: A 10,000-foot view of what auto-org is, how an autonomous organization runs, and where it fits in your stack.
---

# Overview

`auto-org` is a language (`.aorg`), a verifier, and a runtime for building systems where AI agents, deterministic code, and human approvers work together without trusting prompts to hold security boundaries.

If you are building a single chatbot or a three-step script, you probably do not need `auto-org`. Once a system handles real money, customer data, concurrent work, or multiple agents passing tasks around, two things break fast: system prompts fail under pressure, and wiring rules across C# or Python classes makes it impossible to know what the whole system can actually do.

`auto-org` pulls the rules of the organization out of prompts and scattered application code and puts them into one small `.aorg` file that you can read, verify mathematically, simulate, and run on `.NET` or `Python`.

---

## The core idea: separate creative work from enforceable rules

Think about how a real company works. A support rep can draft a reply and recommend a refund, but they do not have root access to the bank wire API. Finance has a rule: under $100 goes through automatically, over $100 waits for a manager's sign-off. Legal has a rule: customer PII does not leave internal systems. Nobody enforces those rules by asking employees nicely in a memo and hoping for the best. They enforce them with permissions, queues, and approval gates.

`auto-org` structures software the same way. Every organization in `.aorg` is built from **five plain pieces**:

<div class="pieces-grid">
  <div class="piece-card piece-actor">
    <div class="piece-head"><span class="piece-title">Actors</span><span class="piece-kw">actor</span></div>
    <div class="piece-sub">Deterministic state &amp; gates</div>
    <p>Own state keyed by entity ID (ticket, order, PR), commit irreversible API calls to a post-commit outbox with stable idempotency keys, and handle out-of-order messages cleanly. The external adapter must deduplicate retried calls.</p>
  </div>
  <div class="piece-card piece-agent">
    <div class="piece-head"><span class="piece-title">Agents</span><span class="piece-kw">agent</span></div>
    <div class="piece-sub">Capability-jailed LLM workers</div>
    <p>Handle open-ended work (reading code, drafting replies, researching, negotiating) while staying jailed to declared tools, memory groups, and outbound message routes.</p>
  </div>
  <div class="piece-card piece-judge">
    <div class="piece-head"><span class="piece-title">Judges</span><span class="piece-kw">judge</span></div>
    <div class="piece-sub">Fast System-1 screening</div>
    <p>Answer narrow classification questions over messy input (e.g. prompt-injection risk or ticket category) and return calibrated scores instead of prose.</p>
  </div>
  <div class="piece-card piece-decision">
    <div class="piece-head"><span class="piece-title">Decisions</span><span class="piece-kw">decision</span></div>
    <div class="piece-sub">Pure, SMT-proved rules</div>
    <p>Hold deterministic routing tables, scoring formulas, and approval caps. Thresholds marked <code>tunable(default, min..max)</code> can be tuned later without breaking proofs.</p>
  </div>
  <div class="piece-card piece-role piece-card--wide">
    <div class="piece-head"><span class="piece-title">Roles</span><span class="piece-kw">role</span></div>
    <div class="piece-sub">Real human authority, cryptographic sign-off &amp; SLAs</div>
    <p>Represent real approvers (<code>Manager</code>, <code>TechLead</code>, <code>FinanceLead</code>) with hash-pinned approval signatures and deterministic timeout behavior when nobody answers in time.</p>
  </div>
</div>

<div class="guardrails-bar">
  <div><strong><code>memory</code> &amp; <code>group</code></strong>Isolated private scratchpads, scoped shared stores, and quarantine queues so agents propose lessons without overwriting truth.</div>
  <div><strong><code>policy</code></strong>Static compile-time bans on sensitive tools (<code>deny agent(*) -&gt; tool(PaymentApi)</code>) and <code>Restricted</code> data leaks.</div>
  <div><strong><code>budget</code></strong>Hard USD, token, and latency ceilings enforced outside the LLM per correlation.</div>
</div>

---

## What the workflow actually looks like

From writing a spec to running it in production takes four steps:

![Four-step auto-org workflow: Write law, Prove and forecast, Compile bundle, Run and evolve](/diagrams/overview-workflow.svg)

### 1. Describe the organization in `.aorg`

You write one `.aorg` file (or split a large company into `domain` files with explicit message contracts between them). The file declares messages, tools, memory scopes, judges, decisions, agents, actors, human roles, budgets, and safety invariants. A real department usually fits in 80 to 150 lines.

### 2. Verify and simulate before spending an LLM token

Run `aorg verify org.aorg`. Static analysis checks every permission wall, taint path, and decision table. Then the model checker explores every reachable interleaving of messages, timeouts, and approvals.

The important detail is how `auto-org` models AI agents during verification: it treats every agent as adversarial. The prover assumes an agent might emit the worst valid message allowed by its schema, at the worst time. If your invariant ("no refund over $100 without Manager approval", or "correlation spend never exceeds $2.00") passes, it holds even if the LLM hallucinates or gets prompt-injected.

Before launching, you can also run `aorg simulate org.aorg` against a `world` traffic profile to estimate p50/p95/p99 latency, human approval queue load, SLA breaches, and average cost per request.

### 3. Build one portable bundle and wire only the leaves

Run `aorg build org.aorg`. The compiler seals a single JSON artifact (`*.orgir.json`) carrying the parsed specification, its verification attestation, and two hashes:

- **`contract_sha256`** covers message schemas, enums, tools, and extern signatures.
- **`law_sha256`** covers actor transitions, decisions, policies, budgets, and migrations.

You do not transpile your org into generated orchestration code. Both the `.NET 10` runtime (Microsoft Agent Framework, Copilot SDK, Orleans) and the `Python 3.12` runtime (LangGraph, Deep Agents) load the exact same `.orgir.json` file and execute actors through the same deterministic step kernel.

The only code you write in C# or Python are the leaf adapters: calling Stripe, querying Postgres, running `git`, or hitting an internal API. Environment config (which LLM deployment, which database backend, which MCP servers or CLI tools) lives in `bindings/aorg.<env>.toml`.

### 4. Operate and improve without breaking proofs

Once the org is running, you can change how it behaves without redeploying from scratch:

- **Curate memory.** When agents propose new facts or playbook entries, they land in a quarantine queue. Humans or a gating actor inspect diffs and promote or discard entries (`aorg curate`).
- **Tune thresholds offline.** `aorg learn` replays recorded flight traces against a frozen labeled dataset to find better values for `tunable` thresholds, strictly inside the intervals already proved safe.
- **Shadow test new law.** Point `[shadow]` in TOML at a candidate bundle to evaluate new decisions on live traffic with zero extra LLM calls and zero side effects, then inspect divergences with `aorg shadow-report`.
- **Upgrade live actors with zero downtime.** When `contract_sha256` stays the same, you can hot-swap `law_sha256` live. If actor state fields changed, a `migrate from "1.0.0"` block transforms persisted state in place or drains in-flight actors cleanly.

---

## What `auto-org` does and does not replace

| Concern | Owned by `auto-org` (`.aorg` + runtime) | Owned by your app (C# / Python + infra) |
| :--- | :--- | :--- |
| Who can talk to whom and call which tools | Yes (statically checked and enforced at runtime) | No |
| Actor state transitions, dedup, out-of-order stash, crash-safe outbox | Yes (built into the step kernel) | No |
| Human approval gates, cryptographic signatures, SLA timeouts | Yes | UI / Slack / Teams delivery channel |
| Actual API calls, SQL queries, file I/O, custom math | Declared as typed `tool` / `extern` contracts | Yes (native C# or Python adapters) |
| LLM hosting, vector stores, databases, auth | Configured via `aorg.<env>.toml` | Yes (Azure Foundry, Postgres, Cosmos, Redis, etc.) |

`auto-org` does not ask you to rewrite your backend in a new programming language. Keep HTTP clients, SDK calls, and domain math in C# or Python. Put the coordination rules, security boundaries, and invariants in `.aorg` so they can be checked as a whole.

---

## Where to go next

- **[Installing](/installing):** Install `aorg`, `aorg-server`, and the `.NET` or `Python` SDKs, then scaffold a project with `aorg init`.
- **[Progressive examples](/examples):** Walk from a 45-line zero-LLM actor (`examples/learning-curve/01-hello-actor.aorg`) up to 13 dual-runtime apps and multi-domain order flows.
- **[Language reference](/language):** Full grammar, reserved words, declarations, expressions, and diagnostic codes (`AORG001`-`AORG025`).
