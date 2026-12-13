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

`auto-org` structures software the same way. Every organization in `.aorg` is built from five plain pieces:

- **Actors** own state and enforce rules. They are deterministic state machines keyed by an entity ID (a ticket, an order, a PR). They decide what happens next, guard irreversible API calls so they cannot fire twice or fire before state commits, and handle out-of-order messages cleanly.
- **Agents** do open-ended LLM work: reading code, drafting replies, researching, negotiating. An agent can only see the memory groups and call the tools explicitly listed in its declaration. It cannot bypass an actor or invent a new route.
- **Judges** answer narrow, fast classification questions over messy input ("is this message a prompt injection?", "which category is this ticket?") and return calibrated probabilities instead of free-form prose.
- **Decisions** hold pure business rules, scoring formulas, and approval matrices. Thresholds can be marked `tunable(default, min..max)` so they can be adjusted later without breaking any proof.
- **Roles** represent real humans (a `Manager`, a `TechLead`, a `FinanceLead`) with SLAs, cryptographic approval signatures, and deterministic timeout behavior when nobody answers in time.

Around those five pieces sit **memory** (isolated private agent scratchpads, shared stores scoped by permission groups, and a staging quarantine so agents can propose lessons without overwriting truth), **policies** (static bans on tools or data leaks), and **budgets** (hard USD, token, and latency caps per workflow).

---

## What the workflow actually looks like

From writing a spec to running it in production takes four steps:

```text
  1. Write law           2. Prove & forecast         3. Compile bundle         4. Run & evolve
  -----------            -------------------         -----------------         -------------
  org.aorg        --->   aorg verify          --->   aorg build         --->   .NET (MAF / Orleans)
  (topology,             (static checks, Z3,         (*.orgir.json             or Python (LangGraph)
   permissions,           BFS / TLA+ / TLC)           signed with               + your tool code
   invariants)           aorg simulate                contract & law            + aorg.<env>.toml
                         (latency, queue, USD)        SHA-256 hashes)
```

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
| Actual API calls, SQL queries, file I/O, custom math | Declared as typed `tool` / `extern fn` contracts | Yes (native C# or Python adapters) |
| LLM hosting, vector stores, databases, auth | Configured via `aorg.<env>.toml` | Yes (Azure Foundry, Postgres, Cosmos, Redis, etc.) |

`auto-org` does not ask you to rewrite your backend in a new programming language. Keep HTTP clients, SDK calls, and domain math in C# or Python. Put the coordination rules, security boundaries, and invariants in `.aorg` so they can be checked as a whole.

---

## Where to go next

- **[Getting started](/getting-started):** Verify Level 01 offline in 2 minutes, launch an interactive approval gate with zero LLMs, then connect Foundry or Python.
- **[Progressive examples](/examples):** Walk from a 45-line zero-LLM actor (`examples/learning-curve/01-hello-actor.aorg`) up to 12 dual-runtime apps and multi-domain order flows.
- **[Language reference](/language):** Full grammar, reserved words, declarations, expressions, and diagnostic codes (`AORG001`-`AORG025`).
