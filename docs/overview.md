---
title: Overview
description: Autonomous Organization Language (.aorg) for formally verifiable multi-agent and actor organizations.
---

# Autonomous Organization Language (`auto-org`)

> **Prompting is advice; topology is law.**
> Define an autonomous organization in a single `.aorg` spec: AI agents, System-1 neural judges, deterministic actors, compartmentalized memories, and human authority roles. Verify its safety before deployment, then run the same compiled bundle on Microsoft Agent Framework / Foundry (with Orleans), GitHub Copilot SDK, or LangGraph Deep Agents (Python).

---

## Why `auto-org`?

Prompt chains work for demos, then break down once an organization handles real money, permissions, or concurrent work:

1. **System prompts are not security boundaries.** Telling an LLM *"never issue refunds over $100 without Manager approval"* fails under prompt injection, context drift, or model upgrades.
2. **Not everything belongs in an LLM.** Ledgers, merge queues, payout gates, and approval quorums belong in deterministic actors cooperating with generative agents and fast non-generative judges.
3. **Flat shared memory poisons itself.** Real organizations separate private agent scratchpads from compartmentalized `memory_group` scopes. With `propose` quarantine, an agent cannot pollute canonical shared memory with unverified lessons.
4. **Happy-path evals miss distributed race conditions.** `auto-org` checks your organization exhaustively, modeling every LLM as a *demonic non-deterministic process* bounded strictly by its declared capabilities. If a safety invariant passes, it holds regardless of what the LLM outputs.

---

## Why a new language instead of a library or YAML?

A fair first question is why `.aorg` exists instead of writing this in C#, Python, or a YAML workflow.

| Approach | What breaks at organizational scale |
| :--- | :--- |
| Plain C# / Python SDKs | General-purpose code is Turing-complete. Once routing, permissions, retry loops, and approval gates scatter across classes, callbacks, and DI containers, you can no longer statically prove that no agent reaches `LedgerApi`, that `Restricted` memory never leaks to `External`, or that a stale approval cannot slip past a new patch. |
| YAML / JSON DAGs | Fine for linear chains, painful for real organizations. Businesses are not DAGs. They need keyed stateful actors, out-of-order concurrency (`stash_until`), bounded negotiation loops, continuous `tunable` decision tables, and two-phase post-commit outboxes. Stuffing those into YAML creates an untyped, unverified mini-language anyway. |
| `.aorg` (law) + native code (leaves) | `.aorg` stays deliberately narrow where rules matter, so static taint analysis, Z3 SMT, and exhaustive model checking finish in milliseconds. HTTP calls, database queries, and custom math stay in native C# or Python Plane 3 adapters. |

`.aorg` combines what libraries and YAML miss:
- **Auditable density.** An entire department of agents, judges, human authorities, memory walls, and safety invariants fits in ~100 lines that engineers, security reviewers, and coding agents can read in one sitting.
- **Proofs before deployment.** Safety and liveness checks run mathematically before the org starts, rather than relying on post-hoc monitoring.
- **Runtime portability.** One verified `.aorg` bundle runs identically on Microsoft Agent Framework / Orleans (`.NET`) and LangGraph (`Python`) without rewriting orchestration logic.

### Quick glossary

| Term | Plain-English meaning |
| :--- | :--- |
| `noul` | A yes/no probability question (`0.0` to `1.0`) scored by a fast non-generative `judge`, such as *"how likely is this message a prompt injection?"* |
| Demonic agent | A verification assumption that any AI `agent` will output the worst valid message allowed by its schema, so proofs never depend on prompts behaving. |
| `OrgBundle` | The compiled, proof-carrying JSON artifact (`*.orgir.json`) produced by `aorg build` and loaded directly by both `.NET` and `Python` runtimes. |
| Sans-I/O kernel | A pure state-machine engine (`OrgStepKernel` / `PythonOrgStepKernel`) with zero network or disk calls inside it, keeping actor logic deterministic and easy to unit-test. |
| Plane 1 / 2 / 3 | Plane 1 is the verified `.aorg` law (`OrgBundle`). Plane 2 holds optional generated DTO and interface contracts. Plane 3 holds your C# or Python tool adapters and environment bindings. |
| Z3 SMT | An automated theorem prover paired with bounded model checking to verify `decision` tables across infinite integers and continuous `tunable` ranges. |

---

## The organizational quartet

`auto-org` has zero domain-specific keywords. Every organization composes four active building blocks alongside memory and governance:

| Construct | Role | Execution model |
| :--- | :--- | :--- |
| `judge` | Assesses unstructured or multimodal inputs (~120 ms) | Non-generative decision model (`Microsoft Decision 1.1`, OpenAI Decisions, TypeSafe Jev, or calibrated `logprobs`) returning `noul`, `choice`, or `score` probabilities with zero text output. |
| `agent` | Synthesizes, plans, negotiates, authors code or prose | Generative LLM (`Microsoft.Agents.AI`, GitHub Copilot SDK, or LangGraph Deep Agents) wrapped in hard `max_turns` and token-budget limits plus attenuated capability tools. |
| `decision` | Governs rules, trade-offs, and quorums | Pure `table(unique \| first \| collect)`, `utility` scoring, or `protocol(daci)` verified across continuous `tunable(min..max)` bounds. |
| `actor` | Executes stateful transitions and irreversible effects | Deterministic keyed actor (`OrgStepKernel`) with `envelope_id` dedup, `stash_until`, copy-on-write `ensures` and invariant checks, and a post-commit idempotent outbox. |

---

## Three-plane execution model

Instead of brittle full-code transpilation, `auto-org` separates law, contracts, and leaf code:

```text
  *.aorg Spec ──► aorg verify + build ──► Plane 1: Proof-Carrying OrgBundle (*.orgir.json)
                                                   Executed natively by AutoOrg.Foundry / Orleans
                                                   or autoorg-langgraph (ZERO logic codegen!)
                                      ──► Plane 2: Optional Zero-Logic Contracts
                                                   Roslyn I*Tool / Python Protocol & DTOs
                                      ──► Plane 3: Developer & Coding-Agent Leaves
                                                   Tool adapters, extern fns, aorg.<env>.toml
```

## Explore the documentation

### Start
- [Getting started](/getting-started). Verify, build, and visualize `SimpleSupportDesk` in 5 minutes.
- [Progressive examples](/examples). A 6-level progression from a 40-line zero-LLM actor to a multi-model software factory.

### Tutorials
- [Remembering chatbot web app](/chatbot-tutorial). Build, run, and deploy a cross-session chatbot to Azure Container Apps on MAF or LangGraph.
- [GitHub software factory](/github-factory-tutorial). Connect `.aorg` to a real GitHub repo, map tools 1:1 in MAF and LangGraph, and open verified PRs.
- [MAF (`.NET 10`) integration](/maf-guide). Wire Plane 2 Roslyn tools, `extern fn`, human approvals, ASP.NET Core ingress/egress, and Orleans hosting.
- [LangGraph (`Python 3.12`) integration](/langgraph-guide). Build `OrgBundle` artifacts and `contracts.py`, wire Python tools, handle FastAPI async `interrupt()` approvals, and inspect memory.
- [Deploying to Azure](/deploy-azure). Azure Container Apps, Orleans, and LangGraph reference architecture, Managed Identity setup, Azure memory mappings, and CI verification gates.

### Core concepts and reference
- [Language reference](/language). Complete `.aorg` syntax for judges, decisions, agents, actors, roles, memories, policies, and verification.
- [Three-plane architecture](/architecture). How `OrgBundle`, `OrgStepKernel`, the two-phase outbox, and optional zero-logic contracts fit together.
- [Memory and concrete bindings](/memory). Private agent memory, compartmentalized `memory_group` scopes, `propose` quarantine, and concrete disk, vector, and hash-log bindings.
- [Formal verification](/verification). Continuous `tunable` interval and Z3 proofs, demonic-agent BFS model checking, TLA+ export, and cross-language conformance.
- [Testing and simulation](/testing). Offline Sans-I/O `OrgStepKernel` unit tests, `aorg replay`, `--mock-tools` dry-runs, and simulated-world testing patterns.
- [Runtimes overview](/runtimes). How the same `OrgBundle` runs natively across `.NET 10` and `Python 3.12`.
- [CLI and authoring skills](/cli). `aorg` CLI commands plus the `auto-org-author` and `auto-org-implement` skills.
- [Roadmap](/roadmap). Shipped v1.0 baseline and planned v1.1 to v3.0 milestones.
