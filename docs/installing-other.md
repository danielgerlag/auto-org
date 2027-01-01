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

Broker plugins are separate downloads. Follow the [server installation steps](/server#distributing-trusted-messaging-plugins)
to install a release ZIP, or [run the Kafka example from source](/messaging/getting-started).

## Container image (`aorg-server`)

```bash
docker pull ghcr.io/danielgerlag/aorg-server:latest
```

See [No-code server (`aorg-server`)](/server) for container flags and configuration.
