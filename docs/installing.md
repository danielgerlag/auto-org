---
title: Installing
description: Install the aorg CLI, aorg-server, and optional .NET 10 or Python 3.12 SDKs.
---

# Installing

Install the `aorg` CLI to verify and compile `.aorg` specs, `aorg-server` to run specs without custom host code, or the `.NET` / `Python` SDKs to embed `auto-org` in your own service.

## `aorg` CLI

### Option A: Homebrew (macOS / Linux)

```bash
brew install autonomous-organization/tap/aorg
```

### Option B: winget (Windows)

```powershell
winget install AutonomousOrganization.AutoOrg
```

### Option C: Prebuilt standalone binary (no `.NET SDK` required)

Each [GitHub Release](https://github.com/danielgerlag/auto-org/releases) publishes self-contained binaries for `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, and `win-x64` alongside `SHA256SUMS.txt`.

```bash
# macOS / Linux (set RID to osx-arm64, osx-x64, linux-x64, or linux-arm64)
VERSION="v0.1.0-preview.10"
RID="osx-arm64"
mkdir -p ~/.local/bin
curl -fsSL "https://github.com/danielgerlag/auto-org/releases/download/${VERSION}/aorg-${RID}.tar.gz" \
  | tar -xz -C ~/.local/bin
chmod +x ~/.local/bin/aorg
# On macOS, clear Gatekeeper quarantine on unsigned downloads:
# xattr -d com.apple.quarantine ~/.local/bin/aorg
```

```powershell
# Windows (PowerShell, win-x64)
$Version = "v0.1.0-preview.10"
Invoke-WebRequest "https://github.com/danielgerlag/auto-org/releases/download/$Version/aorg-win-x64.zip" -OutFile aorg.zip
Expand-Archive aorg.zip -DestinationPath "$HOME\.local\bin" -Force
# Add $HOME\.local\bin to your PATH
```

Verify downloads against `SHA256SUMS.txt` with `sha256sum -c SHA256SUMS.txt --ignore-missing` (or `shasum -a 256 -c` on macOS). Unpublished builds from `main` are available as `binaries-<rid>` artifacts on [GitHub Actions](https://github.com/danielgerlag/auto-org/actions/workflows/ci.yml).

### Option D: `.NET 10` global tool (NuGet.org)

Requires the [`.NET 10 SDK`](https://dotnet.microsoft.com/download):

```bash
dotnet tool install -g AutoOrg.Cli --prerelease
```

To run from a local clone without installing globally, replace `aorg` with `dotnet run --project src/core/AutoOrg.Cli --`.

Check your installation:

```bash
aorg --version
```

### Match the CLI to the examples

Each release reads the `.aorg` grammar of its own tag, and the examples on `main` can use newer syntax than the latest release. Use one of these pairings:

- **Installed release (any option above):** clone the examples at the same tag, for example `git clone --branch v0.1.0-preview.10 https://github.com/danielgerlag/auto-org.git` for `aorg` `0.1.0-preview.10`.
- **Fresh clone of `main`:** run the CLI built from that clone, for example `dotnet run --project src/core/AutoOrg.Cli -- verify examples/learning-curve/01-hello-actor.aorg`, or use a `binaries-<rid>` artifact from the same commit's CI run.

To try verification without installing anything, use the [interactive playground](/#try-it) on the home page.

---

## `aorg-server` (No-code HTTP server)

Install `aorg-server` to host `.aorg` specs or compiled `.orgir.json` bundles directly as an HTTP service with Mission Control.

**Homebrew (macOS / Linux):**

```bash
brew install autonomous-organization/tap/aorg-server
```

**winget (Windows):**

```powershell
winget install AutonomousOrganization.AutoOrgServer
```

**Standalone binary (no `.NET SDK` required):**

```bash
VERSION="v0.1.0-preview.10"
RID="osx-arm64" # or osx-x64, linux-x64, linux-arm64
mkdir -p ~/.local/bin
curl -fsSL "https://github.com/danielgerlag/auto-org/releases/download/${VERSION}/aorg-server-${RID}.tar.gz" \
  | tar -xz -C ~/.local/bin
chmod +x ~/.local/bin/aorg-server
```

**`.NET 10` global tool:**

```bash
dotnet tool install -g AutoOrg.Server --prerelease
```

See [No-code server (`aorg-server`)](/server) for Windows PowerShell commands, container images, and server configuration.

---

## SDKs (Optional)

If you are embedding `auto-org` in your own `.NET` or `Python` service instead of using `aorg-server`:

### `.NET 10` (Microsoft Agent Framework)

```bash
dotnet add package AutoOrg.Runtime.Foundry --prerelease
dotnet add package AutoOrg.Contracts.Generator --prerelease
```

See the [.NET SDK (MAF) guide](/maf-guide) for full setup and Orleans hosting.

### `Python 3.12+` (LangGraph)

```bash
# Install from PyPI (no .NET SDK required to run pre-compiled *.orgir.json bundles)
pip install --pre autoorg-langgraph
```

Or install in editable mode from a local clone:

```bash
cd src/langgraph && python3.12 -m venv .venv && .venv/bin/pip install -e ".[dev,deepagents]" && cd ../..
```

See the [Python SDK (LangGraph) guide](/langgraph-guide) for compiling bundles and wiring Python tools.

---

## Create a new project

Scaffold a starter organization with `aorg init`:

```bash
aorg init ./my-org --target maf
# or:
aorg init ./my-org --target langgraph
```

This creates:
- `specs/org.aorg`: a minimal organization with a tool, policy, decision table, human role, agent, actor, and `verify` block
- `bindings/aorg.dev.toml`: environment bindings for model deployments
- `contracts.py` (for `--target langgraph`): typed message dicts and name constants

---

## Next steps

- **[Language Basics](/language-tutorial):** Write your first `.aorg` organization.
- **[Verification Walkthrough](/verification-walkthrough):** Run static checks, SMT proofs, and bounded model checking.
- **[Running with `aorg-server`](/server-tutorial):** Start a verified spec as an HTTP service and test human approvals in Mission Control.
- **[Progressive Examples](/examples):** Clone the repo and try the 6-level learning curve and 13 dual-runtime apps.
