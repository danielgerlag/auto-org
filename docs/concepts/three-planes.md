---
title: The Three Planes
description: How auto-org separates verified organizational law (Plane 1), typed contracts (Plane 2), and native host adapters & bindings (Plane 3).
---

# The Three Planes

`auto-org` separates organizational rules from application code and environment configuration across three clean planes:

| Plane | Artifact | Responsibility |
| :--- | :--- | :--- |
| **Plane 1: Law** | `*.aorg` → `*.orgir.json` (`OrgBundle`) | Declares topology, actors, agents, roles, policies, and formal proofs. Compiled once and verified offline. |
| **Plane 2: Contracts** | Generated C# interfaces / Python `TypedDict`s | Zero-logic DTOs and typed tool interfaces projected directly from `.aorg` (`AutoOrg.Contracts.Generator` or `aorg contracts`). |
| **Plane 3: Leaves & Bindings** | Native C#/Python adapters + `aorg.<env>.toml` | Concrete HTTP/SQL/git tool implementations, model deployments (Foundry, Bedrock, Vertex, Copilot, OpenRouter), and storage backends. |

## Why this separation matters

- **Swap providers without touching law:** Moving an agent from Microsoft Foundry to Amazon Bedrock, Google Vertex AI, OpenRouter, or GitHub Copilot is a TOML edit in `bindings/aorg.<env>.toml`. Neither `contract_sha256` nor `law_sha256` changes, so your formal proofs remain valid.
- **One bundle, every runtime:** `aorg-server`, `.NET 10` MAF (with optional Orleans), and `Python 3.12` LangGraph (with optional Deep Agents) all load the same `*.orgir.json` bundle and execute actors through the same deterministic step kernel.
- **Keep native code where it belongs:** You never rewrite HTTP clients, SDK calls, or SQL queries in `.aorg`. `.aorg` stays small enough to verify in milliseconds while your leaf tools stay in idiomatic C# or Python.

## Related

- [Runtimes Overview](/runtimes)
- [Memory & Bindings](/memory)
- [Runtime Target Spec](/runtime-target-spec)
