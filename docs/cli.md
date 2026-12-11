---
title: CLI & Authoring Skills
description: Complete aorg CLI reference and AI agent authoring/implementation skills.
---

# `aorg` CLI Reference & Authoring Skills

## `aorg` CLI Commands (`src/core/AutoOrg.Cli`)

Run directly from source with `dotnet run --project src/core/AutoOrg.Cli -- <command>`, or install globally via `dotnet pack src/core/AutoOrg.Cli && dotnet tool install -g --add-source src/core/AutoOrg.Cli/nupkg AutoOrg.Cli`.

| Command | Purpose |
| :--- | :--- |
| **`aorg verify <spec.aorg> [--emit-tla <dir>]`** | Parses `.aorg`, runs `StaticAnalyzer`, runs `DecisionIntervalProver` over continuous `tunable` bounds, executes `OrgModelChecker`, and optionally emits `.tla` + `.cfg` files. |
| **`aorg build <spec.aorg> [-o <bundle.orgir.json>]`** | Verifies the spec and seals a proof-carrying Plane 1 **`OrgBundle`** with `contract_sha256`, `law_sha256`, attestation, and polymorphic JSON IR. |
| **`aorg contracts <spec.aorg> --lang csharp\|python [-o <file>]`** | Projects Plane 2 zero-logic DTOs, enums, name constants, and `I*Tool`/`Protocol` interfaces. |
| **`aorg diff <old.aorg> <new.aorg>`** | Compares `contract_sha256` and `law_sha256` to report `NO_SEMANTIC_CHANGE`, `HOT_SWAP_SAFE`, or `REDEPLOY_REQUIRED`. |
| **`aorg conformance <spec.aorg> -o <vectors.json>`** | Exports golden `.NET OrgStepKernel` execution vectors for cross-language runtime parity tests. |
| **`aorg replay <bundle.orgir.json> <trace.json>`** | Deterministically replays recorded `OrgEnvelope` JSON traces through `OrgStepKernel` and verifies invariants + dedup. |
| **`aorg run <spec.aorg> [--bindings <file.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--auto-approve]`** | Executes scenarios in the terminal using either a real Plane 3 `IOrgToolModule` plugin or generic recording mock tool/`extern fn` stubs. |
| **`aorg viz <spec.aorg> [--port 5179] [--bindings <file.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools]`** | Launches the interactive real-time SVG network visualizer—either plugged into real tools via `--tools-assembly` or safe dry-run mode via `--mock-tools`. |
| **`aorg init <dir> --target foundry\|langgraph`** | Scaffolds a starter autonomous organization repo (`specs/org.aorg`, `bindings/aorg.dev.toml`, and `contracts.py` for LangGraph). |

---

## AI Agent Skills (`skills/`)

`auto-org` ships with two domain-agnostic agent skills designed for Copilot CLI and coding agents:

1. **`skills/auto-org-author/SKILL.md`**:
   - Teaches coding agents the `.aorg` v1 grammar, the Organizational Quartet heuristics (`judge` / `agent` / `decision` / `actor`), `stash_until`, `propose` quarantine, and counterexample-driven repair.
   - Cold-tested blind against a brand-new procurement domain: parsed and verified zero-shot on the first attempt (`638` states, `0` static errors, Z3 completeness proved).
2. **`skills/auto-org-implement/SKILL.md`**:
   - Guides coding agents implementing **Plane 3 leaves** (`I*Tool` / `Protocol` adapters with `ctx.IdempotencyKey`, `extern fn` hooks, `aorg.<env>.toml` overlays, and jailed `external_impl` custom agents) without ever duplicating Plane 1 actor logic.

---

## Enabling GitHub Pages for This Documentation

In your GitHub repository settings:
1. Go to **Settings $\rightarrow$ Pages**.
2. Under **Build and deployment $\rightarrow$ Source**, choose **Deploy from a branch**.
3. Select your default branch (`main`) and folder **`/docs`**, then click **Save**.

GitHub Pages will build this Jekyll site natively with zero external build actions or CDN dependencies.
