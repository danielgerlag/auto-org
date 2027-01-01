---
title: Other Install Methods
description: Install aorg and aorg-server via winget, Scoop, .NET global tools, GitHub Releases, or from source.
---

# Other Install Methods

Prefer **[Homebrew or Chocolatey](/installing)** on macOS, Linux, and Windows; they keep `aorg` and `aorg-server` up to date automatically. Use the alternatives below if you need another package manager, a `.NET` global tool, or a build from `main`.

## Windows: winget

```powershell
winget install AutonomousOrganization.AutoOrg
winget install AutonomousOrganization.AutoOrgServer
```

## Windows: Scoop

```powershell
scoop bucket add autonomous-organization https://github.com/autonomous-organization/scoop-bucket
scoop install autonomous-organization/aorg autonomous-organization/aorg-server
```

## `.NET 10` global tools (NuGet.org)

Requires the [`.NET 10 SDK`](https://dotnet.microsoft.com/download). This is also how to install on an Intel Mac:

```bash
dotnet tool install -g AutoOrg.Cli --prerelease
dotnet tool install -g AutoOrg.Server --prerelease
```

## Option A: build a standalone binary from your clone {#option-a-standalone-binary-built-from-your-clone}

This option requires the [`.NET 10 SDK`](https://dotnet.microsoft.com/download). Build and run the CLI directly from a local clone of `main`:

```bash
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org

# Run directly without installing
dotnet run --project src/core/AutoOrg.Cli -- verify examples/learning-curve/01-hello-actor.aorg

# Or publish self-contained binaries into ~/.local/bin (set RID to osx-arm64, linux-x64, linux-arm64, or win-x64)
RID="osx-arm64"
dotnet publish src/core/AutoOrg.Cli -c Release -r "$RID" --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None \
  -o ~/.local/bin
```

## GitHub Releases (manual download)

Prebuilt self-contained archives (`linux-x64`, `linux-arm64`, `osx-arm64`, `win-x64`) and `SHA256SUMS.txt` are attached to each release on the [GitHub Releases page](https://github.com/danielgerlag/auto-org/releases). These binaries need no .NET SDK. Download the archive for your platform and extract `aorg` / `aorg-server` onto your `PATH`.

Examples on `main` can be newer than these binaries. Check out the repository tag that matches the release before running its examples.

### Install a messaging plugin

For releases that include plugins, download the archive matching `aorg-server --version`.
For example, use the GitHub CLI to download Kafka:

```sh
version=$(aorg-server --version | awk '{print $2}')
gh release download "v$version" --repo danielgerlag/auto-org \
  --pattern "aorg-plugin-kafka-$version.zip" --pattern SHA256SUMS.txt
```

Check the matching entry in `SHA256SUMS.txt` against trusted release metadata.
Stop the server and set `TRUSTED_SHA256` to the expected digest before installing:

```sh
export AORG_PLUGIN_DIR="$HOME/.aorg/plugins"
aorg-server plugin install "aorg-plugin-kafka-$version.zip" --sha256 "$TRUSTED_SHA256"
aorg-server plugin list
```

See [plugin deployment](/server#distributing-trusted-messaging-plugins) for the trust
model and [the Kafka walkthrough](/messaging/getting-started) for a source build.

The **Test installers** workflow exercises the installed `aorg-server` on Homebrew,
Chocolatey, and Scoop. It downloads all four plugins for the installed version,
checks that a wrong digest fails, then installs, lists, and removes the plugins
in a temporary directory. Releases through `0.1.0-preview.12` predate plugins.
For a trusted same-repository PR, supply a `pr_run_id` with the `binaries-*`
and `server-plugins` artifacts. The workflow uses that run's archives and checksums
instead of a published release.

## Container image (`aorg-server`)

```bash
docker pull ghcr.io/danielgerlag/aorg-server:latest
```

See [No-code server (`aorg-server`)](/server) for container flags and configuration.
