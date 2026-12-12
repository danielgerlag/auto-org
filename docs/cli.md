---
title: CLI & Authoring Skills
description: Complete aorg CLI reference and AI agent authoring/implementation skills.
---

# `aorg` CLI reference and authoring skills

## `aorg` CLI commands (`AutoOrg.Cli`)

Install globally from NuGet.org:

```bash
dotnet tool install -g AutoOrg.Cli --prerelease
```

Or run from source with `dotnet run --project src/core/AutoOrg.Cli -- <command>`.

| Command | Purpose |
| :--- | :--- |
| `aorg verify <spec.aorg> [--emit-tla <dir>] [--backend bfs\|tlc\|apalache\|z3]` | Parses `.aorg`, runs `StaticAnalyzer`, runs `DecisionIntervalProver` over continuous `tunable` bounds, verifies multi-department assume-guarantee contracts, executes `OrgModelChecker` (or TLC, Apalache, or Z3), and optionally emits `.tla` and `.cfg` files. |
| `aorg build <spec.aorg> [-o <bundle.orgir.json>] [--backend bfs\|tlc\|apalache\|z3]` | Verifies the spec and seals a proof-carrying Plane 1 `OrgBundle` (`dev_bfs`, or `strict_formal` with `--backend tlc\|apalache\|z3`) containing `contract_sha256`, `law_sha256`, attestation, and polymorphic JSON IR. |
| `aorg simulate <spec.aorg> [--world <Name>] [--runs N] [--seed N] [--bindings <file.toml>] [--json]` | Runs deterministic seeded Monte Carlo world simulations through `OrgStepKernel` to report p50/p95/p99 latency, human queue load, mean USD cost, and SLA/budget breach rates. |
| `aorg fetch <spec.aorg> [--update]` | Resolves remote `github:` and `https:` `import`s and `skill`s, pins immutable commit SHAs and SHA-256 digests in `aorg.lock`, and populates `.aorg/cache/` so `verify`, `build`, and runtime stay offline. |
| `aorg skill add <github:...\|https://...> [--dir <dir>] [--name <SkillName>]` | Fetches and pins a remote skill into `aorg.lock` and prints its `.aorg` declaration snippet. |
| `aorg contracts <spec.aorg> --lang csharp\|python [-o <file>]` | Projects Plane 2 zero-logic DTOs, enums, name constants, and `I*Tool`/`Protocol` interfaces. |
| `aorg diff <old.aorg> <new.aorg>` | Compares `contract_sha256`, `law_sha256`, and actor state schemas to report `NO_SEMANTIC_CHANGE`, `HOT_SWAP_SAFE`, `MIGRATION_SAFE`, or `REDEPLOY_REQUIRED`. |
| `aorg conformance <spec.aorg> -o <vectors.json>` | Exports golden .NET `OrgStepKernel` execution vectors for cross-language runtime parity tests. |
| `aorg replay <bundle.orgir.json> <trace.json\|trace.jsonl>` | Deterministically replays recorded `OrgEnvelope` JSON or JSONL traces (including pre-commit judge/tool `effectResults`) through `OrgStepKernel` and verifies invariants and deduplication. |
| `aorg curate <spec.aorg> [--bindings <file.toml>] [--store <Mem>] [--list \| --approve <idx\|all> \| --reject <idx\|all>]` | Inspects quarantine-staged memory proposals with closest-canonical diff previews and promotes or discards entries. |
| `aorg learn <spec.aorg> --trace <flight.jsonl> --labels <eval.jsonl> [--learn <Name>] [--bindings <file.toml>] [--out <candidate.toml>] [--apply] [--approved-by <Role>]` | Runs bounded counterfactual replay optimization strictly inside proven tunable `[min..max]` intervals against a frozen evaluator, enforcing `require_approval` before promotion. |
| `aorg shadow-report <shadow-diff.jsonl> [--json]` | Summarizes primary vs shadow turn divergence counts, rate, decision deltas, and outbox intent diffs from `.NET` or `Python` shadow logs. |
| `aorg certify (--builtin dotnet \| --adapter "<cmd>") [--suite <1-10\|id>] [--json]` | Runs the 10-suite, 37-check language-agnostic Runtime Certification Harness (TCK) against `.NET`, `Python`, or any third-party runtime adapter over JSON-lines stdio. |
| `aorg run <spec.aorg> [--bindings <file.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--auto-approve]` | Executes scenarios in the terminal using either a real Plane 3 `IOrgToolModule` plugin or generic recording mock tool and `extern fn` stubs. |
| `aorg viz <spec.aorg> [--port 5179] [--bindings <file.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools]` | Launches the interactive real-time SVG network visualizer, wired either to real tools via `--tools-assembly` or to dry-run mocks via `--mock-tools`. *(Python equivalent: `python -m autoorg.visualizer <bundle.orgir.json> --bindings <file.toml>`.)* |
| `aorg lsp` | Starts the stdio JSON-RPC 2.0 Language Server used by `editors/vscode-aorg` for live static/SMT diagnostics, go-to-definition, hover cards, document outline, and completions. |
| `aorg init <dir> --target foundry\|langgraph` | Scaffolds a starter autonomous organization repo (`specs/org.aorg`, `bindings/aorg.dev.toml`, and `contracts.py` for LangGraph). |

---

## AI agent skills (`skills/`)

`auto-org` ships with two domain-agnostic agent skills for Copilot CLI and coding agents:

1. **`skills/auto-org-author/SKILL.md`.**
   Teaches coding agents the `.aorg` v1 grammar, the four-part organization split (`judge`, `agent`, `decision`, `actor`), `stash_until`, `propose` quarantine, and counterexample-driven repair. Cold-tested blind against an unseen procurement domain, it parsed and verified on the first attempt (`638` states, `0` static errors, Z3 completeness proved).
2. **`skills/auto-org-implement/SKILL.md`.**
   Guides coding agents implementing Plane 3 leaves (`I*Tool` and `Protocol` adapters using `ctx.IdempotencyKey`, `extern fn` hooks, `aorg.<env>.toml` overlays, and jailed `external_impl` custom agents) without duplicating Plane 1 actor logic.

---

## Deploying this documentation (VitePress and GitHub Actions)

In your GitHub repository settings:
1. Open **Settings > Pages**.
2. Under **Build and deployment > Source**, select **GitHub Actions**.
3. Pushes to `main` touching `docs/**` trigger `.github/workflows/deploy-docs.yml` to build and publish the VitePress site.
