---
title: Overview
description: Autonomous Organization Language (.aorg) — formally verifiable multi-agent and actor organizations.
---

# Autonomous Organization Language (`auto-org`)

> **Prompting is Advice; Topology is Law.**
> Define an entire autonomous organization—AI agents, System-1 neural judges, deterministic actors, compartmentalized memories, and human authority roles—in a single dense `.aorg` specification, formally verify its safety before deployment, and run it natively on **Microsoft Agent Framework / Foundry (+ Orleans)**, **GitHub Copilot SDK**, or **LangGraph Deep Agents (Python)**.

---

## Why `auto-org`?

Building real autonomous businesses or software factories purely out of prompt chains breaks down at organizational scale:

1. **System prompts are not security boundaries.** Telling an LLM *"never issue refunds over $100 without Manager approval"* fails under prompt injection, context drift, or model upgrades.
2. **Not everything should be an LLM agent.** Ledgers, merge queues, payout gates, and approval quorums belong in deterministic **Actors** cooperating seamlessly with generative **Agents** and fast non-generative **Judges**.
3. **Flat shared memory poisons itself.** Real organizations separate private agent scratchpads from compartmentalized **`memory_group`** scopes, using **`propose`** quarantine so an agent cannot pollute canonical shared memory with unverified lessons.
4. **Happy-path evals miss distributed race conditions.** `auto-org` verifies your organization exhaustively—modeling LLMs as *demonic non-deterministic processes* bounded strictly by their declared capabilities—so safety invariants hold regardless of what the LLM outputs.

---

## Why a New Language (Instead of a Library or YAML)?

A fair first question is: *"Why invent `.aorg` instead of writing this in C#, Python, or a YAML workflow?"*

| Approach | What Breaks at Organizational Scale |
| :--- | :--- |
| **Plain C# / Python SDKs** | General-purpose code is Turing-complete. Once routing, permissions, retry loops, and approval gates are scattered across classes, callbacks, and DI containers, **you can no longer statically prove** that no agent can reach `LedgerApi`, that `Restricted` memory never leaks to `External`, or that a stale approval can't slip past a new patch. |
| **YAML / JSON DAGs** | Fine for linear chains, painful for real organizations. Businesses aren't DAGs—they need keyed stateful actors, out-of-order concurrency (`stash_until`), bounded negotiation loops, continuous `tunable` decision tables, and two-phase post-commit outboxes. Stuffing those into YAML creates an untyped, unverified mini-language anyway. |
| **`.aorg` (Law) + Native Code (Leaves)** | `.aorg` is **deliberately constrained where law matters**—giving static taint analysis, Z3 SMT, and exhaustive model checking a small, decidable surface they can prove in milliseconds—while leaving HTTP calls, database queries, and custom math in native C# or Python Plane 3 adapters. |

In short, `.aorg` gives you three things neither libraries nor YAML provide together:
- **Auditable density**: An entire department—agents, judges, human authorities, memory walls, and safety invariants—fits in ~100 lines readable by engineers, security reviewers, and coding agents alike.
- **Provability before deployment**: Safety and liveness are checked mathematically *before* the org ever runs, not hoped for after the fact.
- **Runtime portability**: One verified `.aorg` bundle executes identically on **Microsoft Agent Framework / Orleans (`.NET`)** and **LangGraph (`Python`)** with zero rewritten orchestration logic.

### Quick Glossary (Plain English)

| Term | Plain-English Meaning |
| :--- | :--- |
| **`noul`** | A yes/no probability question (`0.0` to `1.0`) evaluated by a fast non-generative `judge`—for example, *"how likely is this message a prompt injection?"* |
| **Demonic agent** | A verification assumption: we assume any AI `agent` could output the worst possible valid message allowed by its schema, so proofs don't rely on prompts behaving. |
| **`OrgBundle`** | The compiled, proof-carrying JSON artifact (`*.orgir.json`) produced by `aorg build` and loaded directly by both `.NET` and `Python` runtimes. |
| **Sans-I/O kernel** | A pure state-machine engine (`OrgStepKernel` / `PythonOrgStepKernel`) with zero network or disk calls inside it—making actor logic deterministic and trivially testable. |
| **Plane 1 / 2 / 3** | **Plane 1** = verified `.aorg` law (`OrgBundle`); **Plane 2** = optional generated DTO/interface contracts; **Plane 3** = your real C#/Python tool adapters and bindings. |
| **Z3 SMT** | An automated mathematical theorem prover used alongside bounded model checking to verify `decision` tables across infinite integers and continuous `tunable` ranges. |

---

## The Organizational Quartet

`auto-org` contains zero domain-specific keywords. Every organization emerges from composing four active roles plus memory and governance:

| Primitive | Role | Execution Model |
| :--- | :--- | :--- |
| **`judge`** | **Assesses** unstructured/multimodal inputs (~120 ms) | Non-generative decision model (`Microsoft Decision 1.1`, OpenAI Decisions, TypeSafe Jev, or calibrated `logprobs`) returning `noul`/`choice`/`score` probabilities—**zero text output**. |
| **`agent`** | **Synthesizes**, plans, negotiates, authors code/prose | Generative LLM (`Microsoft.Agents.AI` / GitHub Copilot SDK / `LangGraph` Deep Agents) wrapped in hard `max_turns` & token-budget middleware and attenuated capability tools. |
| **`decision`** | **Governs** rules, trade-offs, and quorums | Pure `table(unique \| first \| collect)`, `utility` scoring, or `protocol(daci)` verified across continuous `tunable(min..max)` bounds. |
| **`actor`** | **Executes** stateful transitions & irreversible effects | Deterministic keyed actor (`OrgStepKernel`) with `envelope_id` dedup, `stash_until`, copy-on-write `ensures`/invariant checks, and a post-commit idempotent **Outbox**. |

---

## Three-Plane Execution Model

Instead of brittle full-code transpilation, `auto-org` separates law, contracts, and leaf code cleanly:

```text
  *.aorg Spec ──► aorg verify + build ──► Plane 1: Proof-Carrying OrgBundle (*.orgir.json)
                                                   Executed natively by AutoOrg.Foundry / Orleans
                                                   or autoorg-langgraph (ZERO logic codegen!)
                                      ──► Plane 2: Optional Zero-Logic Contracts
                                                   Roslyn I*Tool / Python Protocol & DTOs
                                      ──► Plane 3: Developer & Coding-Agent Leaves
                                                   Tool adapters, extern fns, aorg.<env>.toml
```

## Explore the Documentation

### Start
- **[Getting Started](/getting-started)** — Verify, build, and visualize `SimpleSupportDesk` in 5 minutes.
- **[Progressive Examples](/examples)** — Learning curve from a 40-line zero-LLM actor to a multi-model software factory.

### Tutorials
- **[Remembering Chatbot Web App](/chatbot-tutorial)** — Minimal-boilerplate walkthrough to build, run, and deploy a cross-session chatbot to Azure Container Apps on MAF or LangGraph.
- **[GitHub Software Factory](/github-factory-tutorial)** — Connect `.aorg` to a real GitHub repo, map tools 1:1 in MAF and LangGraph, and open formally verified PRs.
- **[MAF (`.NET 10`) Integration](/maf-guide)** — Wiring Plane 2 Roslyn tools, `extern fn`, human approvals, ASP.NET Core ingress/egress, and Orleans hosting.
- **[LangGraph (`Python 3.12`) Integration](/langgraph-guide)** — Building `OrgBundle`s + `contracts.py`, wiring Python tools, FastAPI async `interrupt()` approvals, and memory inspection.
- **[Deploying to Azure](/deploy-azure)** — Azure Container Apps / Orleans & LangGraph reference architecture, Managed Identity setup, Azure memory plane mappings, and CI verification gates.

### Core Concepts & Reference
- **[Language Reference](/language)** — Complete `.aorg` syntax for judges, decisions, agents, actors, roles, memories, policies, and verification.
- **[Three-Plane Architecture](/architecture)** — How `OrgBundle`, `OrgStepKernel`, two-phase Outbox, and optional zero-logic contracts fit together.
- **[Memory & Concrete Bindings](/memory)** — Private agent memory, compartmentalized `memory_group`s, `propose` quarantine, and concrete disk/vector/hash-log bindings.
- **[Formal Verification](/verification)** — Continuous `tunable` interval/Z3 proofs, demonic-agent BFS model checking, TLA+ export, and cross-language conformance.
- **[Testing & Simulation](/testing)** — Offline Sans-I/O `OrgStepKernel` unit tests, `aorg replay`, `--mock-tools` dry-runs, and simulated-world testing patterns.
- **[Runtimes Overview](/runtimes)** — How the exact same `OrgBundle` runs natively across `.NET 10` and `Python 3.12`.
- **[CLI & Authoring Skills](/cli)** — `aorg` CLI commands plus `auto-org-author` and `auto-org-implement` skills.
- **[Roadmap](/roadmap)** — Shipped v1.0 baseline and upcoming v1.1–v3.0 milestones.
