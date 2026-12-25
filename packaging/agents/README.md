# Desktop-agent packages

`manifest.json` is the only place that names, describes and lists what we ship to desktop AI apps.
`scripts/build_agent_packages.py` turns it into packages that give an app our stdio MCP server
(`aorg-server mcp`) and, where the format allows, the skills in `skills/`.

```bash
python3 scripts/build_agent_packages.py --sha256sums SHA256SUMS.txt   # writes dist-agents/
python3 scripts/build_agent_packages.py --check                       # are the committed files current?
python3 -m unittest discover -s scripts -p 'test_build_agent_packages.py'
```

The build needs the .NET SDK for the Windows launcher, or `--windows-launcher <aorg-mcp.exe>`. Without
`--sha256sums` the packages contain no digests, so they start an installed server but never download one.

| Output | For | Contents |
|---|---|---|
| `aorg-claude-desktop.mcpb` | Claude Desktop chat | MCP server only; the format has no skills |
| `aorg-claude-plugin.zip` | Cowork (local sessions) and Claude Code | Server and skills. Chat loads the skills and ignores the server |
| `aorg-agent-plugin.zip` | ChatGPT desktop and Codex, Antigravity, VS Code, Copilot CLI | Server and skills in the [Agent Plugins 1.0.0](https://github.com/agentplugins/agent-plugins-spec/blob/main/spec/1.0.0.md) format |
| `vscode-install-links.txt` | VS Code | `vscode:mcp/install` links. They only work once `aorg-server` is installed, because a link cannot carry a launcher |
| `marketplace/` | Git marketplaces | The two plugins unpacked, for the `agent-plugins` branch |

## Why these packages

- **One portable package.** OpenAI, Antigravity and VS Code all document Agent Plugins support, so they share one.
  It targets 1.0.0, not 1.1.0: Codex accepts only the 1.0.0 MCP schema
  ([source](https://github.com/openai/codex/blob/main/codex-rs/codex-mcp/src/agent_plugin_config.rs)), and Antigravity
  supports 1.1.0 only in its app ([docs](https://antigravity.google/docs/build-plugins/)).
- **The portable package also has `mcp_config.json`.** `agy plugin validate` 1.6.3 reports that `mcp.json` is read only
  while its `enable-agent-plugins-spec` flag is on. The extra file gives Antigravity the server either way, and saves a
  separate package.
- **Claude needs two.** Chat ignores local servers in plugins, so chat gets the `.mcpb`
  ([support table](https://claude.com/docs/plugins/platform-support.md)). The launcher is in `launcher/` because a
  top-level `bin/` stops chat and Cowork from installing a plugin.
- **The server is not inside.** It is about 80 MB for each of five platforms, against a 200 MB plugin limit.

## The launcher

Clients start `launcher/aorg-mcp`. That one path is a POSIX shell script on macOS and Linux, and resolves to
`aorg-mcp.exe` on Windows.

| Option | Verdict |
|---|---|
| Node script | Only Claude Desktop [ships Node](https://claude.com/docs/connectors/building/mcpb). Elsewhere it needs `node` on a `PATH` that desktop apps often do not have |
| NativeAOT binary per platform | Agent Plugins allows [one `command`](https://github.com/agentplugins/agent-plugins-spec/blob/main/spec/1.0.0.md#721-discovery-and-configuration) with no per-platform choice, so one file cannot serve two macOS and two Linux targets. Each binary also needs its own build machine and signature |
| `.cmd` on Windows | Codex resolves it, but VS Code looks for the exact path and hands it to Node ([source](https://github.com/microsoft/vscode/blob/main/src/vs/base/node/processes.ts)), which tries only `.com` and `.exe` ([source](https://github.com/libuv/libuv/blob/v1.x/src/win/process.c)) |
| **Shell script plus a .NET Framework exe** | **Chosen.** macOS and Linux always have `sh`, `tar` and `awk`, and a script needs no signing. .NET Framework is part of Windows 10 and 11, so the exe is about 20 KB, needs no runtime, runs on x64 and Arm64, and builds on any OS |

The cost is two implementations. `scripts/test_build_agent_packages.py` runs the same scenarios against both.

What it does:

1. Runs an installed `aorg-server` when it is the pinned version or a newer compatible one: same major version, and
   the same minor version while the major version is 0. It searches `PATH` and the usual install folders.
2. Otherwise runs the copy it downloaded before, from `<data>/aorg/launcher/<version>-<digest>/`, where `<data>` is
   `~/Library/Application Support`, `$XDG_DATA_HOME` (`~/.local/share`) or `%LOCALAPPDATA%`.
3. Otherwise downloads the pinned release asset and compares its SHA-256 with `server.pin`, which was written when
   the package was built. On a mismatch it deletes the file, explains on stderr and exits with 1. On a match it
   extracts only the server file and renames it into place.

- **Slow first starts.** Codex and Claude Code wait 30 seconds for a server by default. An interrupted download resumes
  on the next start. On macOS and Linux the transfer also continues after the client stops the launcher.
- **Concurrent starts** share one download.
- **stdout** carries nothing until the server owns it. Messages go to stderr.
- **Signals and exit codes.** On macOS and Linux the launcher replaces itself with the server. On Windows it waits and
  returns the server's exit code; if a client kills only the launcher, the server stops when its stdin closes.
- **Old versions are kept**, because a background host may still be running from them. Delete the folder to remove them.
- `AORG_DOWNLOAD_BASE_URL` replaces the release URL, for tests and mirrors. The digest check still applies.

## Marketplaces

`.claude-plugin/marketplace.json` and `.agents/plugins/marketplace.json` at the repository root are generated and
committed; `--check` names whichever is stale. They point at the `agent-plugins` branch, which each release updates.
The plugins cannot live on `main`, because they embed digests of binaries that are built after the release is tagged.
**The marketplaces do not work until the first release has created that branch.**

`--check --out-dir <dir>` compares built packages too. `--check --server <aorg-server>` compares the tools in
`manifest.json` with the tools that server shows to the model.

## Signing

`release.yml` signs when these repository secrets exist, and otherwise releases unsigned files. If only some of a
platform's secrets exist it warns and does not sign.

| Secret | Value |
|---|---|
| `APPLE_CERTIFICATE` | `.p12` with the Developer ID Application certificate and its private key, as base64 |
| `APPLE_CERTIFICATE_PASSWORD` | Password of that `.p12` |
| `APPLE_ID` | Apple account that submits for notarization |
| `APPLE_TEAM_ID` | Its team ID |
| `APPLE_ID_PASSWORD` | App-specific password of that account, from [account.apple.com](https://account.apple.com) |
| `AZURE_TENANT_ID` | Microsoft Entra tenant |
| `AZURE_CLIENT_ID` | App registration with the Artifact Signing Certificate Profile Signer role |
| `AZURE_TRUSTED_SIGNING_ENDPOINT` | For example `https://eus.codesigning.azure.net/` |
| `AZURE_TRUSTED_SIGNING_ACCOUNT` | Artifact Signing (formerly Trusted Signing) account name |
| `AZURE_TRUSTED_SIGNING_CERT_PROFILE` | Certificate profile name |

Azure needs no stored password. The app registration needs a federated credential for this repository's `release`
environment instead:

```bash
az ad app federated-credential create --id <AZURE_CLIENT_ID> --parameters '{
  "name": "auto-org-release",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:danielgerlag@2357007/auto-org@1491971422:environment:release",
  "audiences": ["api://AzureADTokenExchange"]
}'
```

GitHub puts numeric ids in the subject of this repository. Take the part before `:environment` from
`gh api repos/danielgerlag/auto-org/actions/oidc/customization/sub`.

To test signing without publishing anything, run the Release workflow by hand with `dry_run` on.

Windows uses [Azure Artifact Signing](https://github.com/Azure/artifact-signing-action). It covers `aorg.exe`,
`aorg-server.exe` and `aorg-mcp.exe`.

`signing/entitlements.plist` holds the two entitlements the server needs under the hardened runtime. Each was tested
by removing it from an ad-hoc signed server: without `allow-jit`, CoreCLR does not start; without
`disable-library-validation`, a Wasm extern cannot load `libwasmtime.dylib`. The other two in
[.NET's default set](https://learn.microsoft.com/dotnet/core/install/macos-notarization-issues) were not needed on
arm64, or on x64 under Rosetta.
