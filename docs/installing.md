---
title: Installing
description: Install the aorg CLI, aorg-server, and optional .NET 10 or Python 3.12 SDKs via Homebrew or Chocolatey.
---

# Installing

Install the **`aorg`** CLI to verify and compile `.aorg` specs and **`aorg-server`** to host them with Mission Control. No `.NET SDK` required.

## Install `aorg` and `aorg-server` {#aorg-cli}

### macOS & Linux (Homebrew)

```bash
brew install autonomous-organization/tap/aorg
brew install autonomous-organization/tap/aorg-server
```

Upgrade anytime with `brew upgrade aorg aorg-server`.

### Windows (Chocolatey)

```powershell
choco install aorg --pre
choco install aorg-server --pre
```

Upgrade anytime with `choco upgrade aorg aorg-server --pre`. *(Once a stable release is published, omit `--pre`.)*

Verify your install:

```bash
aorg --version
```

> Using winget, Scoop, `.NET` global tools, Docker, or building from `main`? See **[Other install methods](/installing-other)**.

---

## Create a new project

Scaffold a starter organization with `aorg init`:

```bash
aorg init ./my-org --target maf
# or:
aorg init ./my-org --target langgraph
```

This creates `specs/org.aorg` (a verified starter org with a tool, policy, decision table, human role, agent, actor, and `verify` block) and `bindings/aorg.dev.toml`.

---

## Optional SDKs

Only needed if you are embedding `auto-org` inside your own `.NET` or `Python` service instead of hosting with `aorg-server`:

**`.NET 10` (Microsoft Agent Framework):**

```bash
dotnet add package AutoOrg.Runtime.Maf --prerelease
dotnet add package AutoOrg.Runtime.Foundry --prerelease   # or Bedrock / Vertex / OpenRouter / GitHubCopilot
dotnet add package AutoOrg.Contracts.Generator --prerelease
```

**`Python 3.12+` (LangGraph):**

```bash
pip install --pre autoorg-langgraph
```

See the [.NET SDK (MAF) guide](/maf-guide) and [Python SDK (LangGraph) guide](/langgraph-guide) for full setup.

---

## Next steps

- **[Language Basics](/language-tutorial):** Write your first `.aorg` organization.
- **[Verification Walkthrough](/verification-walkthrough):** Run static checks, SMT proofs, and bounded model checking.
- **[Running with `aorg-server`](/server-tutorial):** Host a verified spec with Mission Control.
- **[Progressive Examples](/examples):** Try the 6-level learning curve and dual-runtime apps.
