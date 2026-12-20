---
title: Installing
description: Install the aorg CLI, aorg-server, and optional .NET 10 or Python 3.12 SDKs.
---

# Installing

Install the `aorg` CLI to verify and compile `.aorg` specs, `aorg-server` to run specs without custom host code, or the `.NET` / `Python` SDKs to embed `auto-org` in your own service.

## `aorg` CLI

::: warning Match the CLI to the examples
These docs and the examples on `main` use the current `.aorg` grammar. Older CLIs such as `v0.1.0-preview.10` expect a brace after the org header and cannot parse this syntax. To run the current examples, use a CLI built from the same clone ([Option A](#option-a-standalone-binary-built-from-your-clone)). With a released CLI (Options B–G), use the examples from that release's tag.
:::

### Option A: Standalone binary built from your clone

This build matches the examples and docs in the same checkout. Building needs the [`.NET 10 SDK`](https://dotnet.microsoft.com/download) once. The result is a self-contained `aorg` that runs without `.NET`:

```bash
# macOS / Linux (set RID to osx-arm64, osx-x64, linux-x64, or linux-arm64)
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org
RID="osx-arm64"
dotnet publish src/core/AutoOrg.Cli -c Release -r "$RID" --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None \
  -o ~/.local/bin
aorg verify examples/learning-curve/01-hello-actor.aorg
```

```powershell
# Windows (PowerShell, win-x64)
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org
dotnet publish src/core/AutoOrg.Cli -c Release -r win-x64 --self-contained `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:IncludeAllContentForSelfExtract=true -p:DebugType=None `
  -o "$HOME\.local\bin"
# Add $HOME\.local\bin to your PATH
aorg verify examples/learning-curve/01-hello-actor.aorg
```

After you `git pull`, rebuild so the CLI stays in step with the examples. A source build's `aorg --version` shows the project's base version, not the commit it was built from. To skip installing, run `dotnet run --project src/core/AutoOrg.Cli -- <command>` in the clone. Unpublished standalone builds of recent `main` commits are also available as `binaries-<rid>` artifacts on [GitHub Actions](https://github.com/danielgerlag/auto-org/actions/workflows/ci.yml). An artifact matches only a clone checked out at the same commit.

### Option B: Prebuilt release binary (no `.NET SDK` required)

Each [GitHub Release](https://github.com/danielgerlag/auto-org/releases) publishes self-contained binaries for `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, and `win-x64` alongside `SHA256SUMS.txt`. Each block also clones the examples from the same release, because the release reads that tag's grammar:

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

# Examples that match this release
git clone --depth 1 --branch "$VERSION" https://github.com/danielgerlag/auto-org.git "auto-org-$VERSION"
cd "auto-org-$VERSION"
aorg verify examples/learning-curve/01-hello-actor.aorg
```

```powershell
# Windows (PowerShell, win-x64)
$Version = "v0.1.0-preview.10"
Invoke-WebRequest "https://github.com/danielgerlag/auto-org/releases/download/$Version/aorg-win-x64.zip" -OutFile aorg.zip
Expand-Archive aorg.zip -DestinationPath "$HOME\.local\bin" -Force
# Add $HOME\.local\bin to your PATH

# Examples that match this release
git clone --depth 1 --branch $Version https://github.com/danielgerlag/auto-org.git "auto-org-$Version"
cd "auto-org-$Version"
aorg verify examples/learning-curve/01-hello-actor.aorg
```

Verify downloads against `SHA256SUMS.txt` with `sha256sum -c SHA256SUMS.txt --ignore-missing` (or `shasum -a 256 -c` on macOS).

### Option C: Homebrew (macOS / Linux)

```bash
brew install autonomous-organization/tap/aorg
```

### Option D: winget (Windows)

```powershell
winget install AutonomousOrganization.AutoOrg
```

### Option E: Scoop (Windows)

```powershell
scoop bucket add autonomous-organization https://github.com/autonomous-organization/scoop-bucket
scoop install autonomous-organization/aorg
```

### Option F: Chocolatey (Windows)

Current GitHub releases are prereleases, so install with `--pre`. Chocolatey package versions omit dots in the prerelease label, so GitHub release `v0.1.0-preview.10` is published as `0.1.0-preview10`:

```powershell
choco install aorg --pre
```

After a stable release is published to the Chocolatey Community Repository, omit `--pre` to install the latest stable package:

```powershell
choco install aorg
```

### Option G: `.NET 10` global tool (NuGet.org)

Requires the [`.NET 10 SDK`](https://dotnet.microsoft.com/download):

```bash
dotnet tool install -g AutoOrg.Cli --prerelease
```

Options C–G install a released CLI. Like Option B, it needs that release's examples: run `git clone --depth 1 --branch v<version> https://github.com/danielgerlag/auto-org.git`, using the version from `aorg --version`.

Check your installation:

```bash
aorg --version
```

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

**Scoop (Windows):**

```powershell
scoop bucket add autonomous-organization https://github.com/autonomous-organization/scoop-bucket
scoop install autonomous-organization/aorg-server
```

**Chocolatey (Windows):**

Current GitHub releases are prereleases, so install with `--pre`. Chocolatey package versions omit dots in the prerelease label, so GitHub release `v0.1.0-preview.10` is published as `0.1.0-preview10`:

```powershell
choco install aorg-server --pre
```

After a stable release is published to the Chocolatey Community Repository, omit `--pre` to install the latest stable package:

```powershell
choco install aorg-server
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

A released `aorg-server` also reads the `.aorg` grammar of its own tag. To serve specs written for `main`, build `src/maf/AutoOrg.Server` from your clone with the [Option A](#option-a-standalone-binary-built-from-your-clone) `dotnet publish` command.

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
