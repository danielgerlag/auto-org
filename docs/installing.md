---
title: Installing
description: Install the aorg CLI and aorg-server, then choose optional .NET 10 or Python 3.12 SDKs for custom hosts.
---

# Installing

## Install the `aorg` CLI {#aorg-cli}

The CLI verifies and compiles `.aorg` files and runs Mission Control locally. Homebrew, Chocolatey, and the standalone release binaries include the runtime, so you don't need the .NET SDK. They run on Linux, Windows, and Macs with Apple silicon. On an Intel Mac, use the [.NET global tools](/installing-other#net-10-global-tools-nuget-org).

::: code-group
```bash [macOS or Linux (Homebrew)]
brew install autonomous-organization/tap/aorg
```

```powershell [Windows (Chocolatey)]
choco install aorg --pre
```
:::

Verify your install:

```bash
aorg --version
```

If you see a version number, you're ready to [build a refund desk in Language Basics](/language-tutorial). Any text editor works.

To upgrade the CLI, run `brew upgrade aorg` or `choco upgrade aorg --pre`.

> Using winget, Scoop, `.NET` global tools, Docker, or building from `main`? See **[Other install methods](/installing-other)**.

The `.NET` global-tool installation and a source build require the .NET 10 SDK. The Python package can run a pre-compiled `*.orgir.json` bundle without the .NET SDK, but it still needs `aorg` when you change `.aorg` source.

Examples on `main` can use features newer than the latest released CLI or Python package. If you installed a release, check out the matching repository release tag before running an example. If you use an example from `main`, install the matching `main` CLI or build from source.

---

## VS Code extension (optional)

If you use VS Code, [install Autonomous Organization Language (.aorg) from the Marketplace](https://marketplace.visualstudio.com/items?itemName=auto-org.aorg) for syntax highlighting and live verification. The [extension guide](/vscode-extension) shows how to edit an organization visually and step through a failed check.

## Install `aorg-server` (optional) {#aorg-server}

Install the server to [host an organization as a service](/server-tutorial).

::: code-group
```bash [macOS or Linux (Homebrew)]
brew install autonomous-organization/tap/aorg-server
```

```powershell [Windows (Chocolatey)]
choco install aorg-server --pre
```
:::

To upgrade the server, run `brew upgrade aorg-server` or `choco upgrade aorg-server --pre`. Once a stable release is published, omit `--pre` from Chocolatey commands.

## Create a new project

Scaffold a starter organization with `aorg init`:

```bash
aorg init ./my-org --target maf
# or:
aorg init ./my-org --target langgraph
```

This creates `specs/org.aorg` (a verified starter org with a tool, policy, decision table, human role, agent, actor, and `verify` block) and `bindings/aorg.dev.toml`.

---

## Install coding-agent skills

Install `auto-org-author` and `auto-org-implement` so coding agents (GitHub Copilot, Claude Code, Codex, Cursor, and other Agent Skills clients) write valid `.aorg` specs and bindings on the first try.

**From your installed `aorg` CLI (offline, version-matched):**

```bash
# Project-local (.agents/skills/)
aorg skill install

# Specific client or all clients (agents, copilot, claude, codex, all)
aorg skill install --target copilot      # .github/skills/
aorg skill install --target claude       # .claude/skills/
aorg skill install --target all --global # user-level (~/.agents, ~/.copilot, ~/.claude, ~/.codex)
```

**Or via the Agent Skills CLI (no `aorg` install needed):**

```bash
npx skills add danielgerlag/auto-org
```

---

## Optional SDKs

Only needed if you are embedding `auto-org` inside your own `.NET` or `Python` service instead of hosting with `aorg-server`:

**`.NET 10` (Microsoft Agent Framework):**

```bash
dotnet add package AutoOrg.Runtime.Maf --prerelease
dotnet add package AutoOrg.Runtime.Foundry --prerelease   # or Bedrock / Vertex / OpenRouter / GitHubCopilot / CopilotSdk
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
- **[Use aorg from your AI app](/ai-apps) (preview):** Let Claude Desktop or another MCP app build and run organizations on your computer.
