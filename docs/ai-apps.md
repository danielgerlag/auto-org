---
title: Use aorg from your AI app
description: Let Claude, ChatGPT, Antigravity, VS Code or another MCP app build, run and watch small organizations on your computer, with approvals only you can give.
---

# Use aorg from your AI app

Ask your AI app for an organization and it builds one that keeps working after the chat closes. You watch it on a live map, and you decide anything that matters.

> "Set up an expense desk. Pay small claims automatically, and ask me about anything over $50."

## Install

Install `aorg-server`, then let it register itself with the apps you have:

::: code-group
```bash [macOS or Linux]
brew install autonomous-organization/tap/aorg-server
aorg-server connect
```

```powershell [Windows]
choco install aorg-server --pre
aorg-server connect
```
:::

`aorg-server connect --dry-run` shows what would change. `--undo` takes it out again. Restart the app afterwards.

Any other MCP app can use the server directly: the command is `aorg-server` with the argument `mcp`.

| App | Tools | Live map |
| :--- | :---: | :--- |
| Claude Desktop | Yes | In the chat |
| VS Code (GitHub Copilot) | Yes | In the chat |
| Antigravity app | Yes | In the side panel |
| ChatGPT desktop | Yes | Not confirmed for local servers. You get text and a link to Mission Control |
| Terminal agents | Yes | Text and a link to Mission Control |

## How it works

1. **It starts as a draft.** Your app writes the organization, checks its rules, and starts it. A draft really runs, but every outside tool is simulated, so nothing it does reaches anyone.
2. **You try it.** Ask the app to send some work through, and watch the map.
3. **You take it live.** The app asks; you approve on a page that lists what the organization can do for real and what it connects to.
4. **It asks you.** When it needs a decision, you get a link to the approval page.

The organization runs in a small background host, not in the chat. To keep it running after you restart your computer, run `aorg-server service install`.

## Approvals

Approvals use a passkey: your fingerprint, face or computer PIN. You set it up the first time you approve something.

| Your app can | Only you can |
| :--- | :--- |
| Write, check and create drafts | Take an organization live |
| Send work and read results | Answer a decision an organization asks for |
| Change drafts | Change a live organization, unless the edit has no effect |
| Pause an organization | Change what a live organization's tools connect to |
| | Resume or delete a live organization |

The computer stores only the passkey's public half, so neither your app nor anything it can read is able to approve. Each approval is tied to one exact request, works once, and stops working if the organization changes first.

::: warning What this doesn't protect against
An AI app that can run any command on your computer is running as you. It can't use your passkey, but it could edit this program's files directly. If you give an app that much access, treat a live organization as only as safe as that app.
:::

**Lost your passkey?** Run `aorg-server owner reset`. Every live organization goes back to draft and everything waiting for approval is discarded, so resetting never approves anything.

## What your app can call

| Tool | What it does |
| :--- | :--- |
| `get_authoring_guide` | How to write an organization or connect its tools |
| `verify_org` | Checks source. Each problem has a code, a fix and usually a line; a broken rule shows the steps that break it |
| `create_org` | Creates a draft |
| `list_orgs`, `show_org` | Lists organizations, or shows one on the map |
| `send_work`, `get_status` | Sends a message and follows it |
| `list_approvals` | What waits for you, with the link |
| `propose_change` | Changes a draft, or asks you to change a live organization or take one live |
| `pause_org`, `delete_org` | Stops intake, or removes an organization |

`send_work` accepts only messages declared as an `input` in a `verify` block that checks at least one rule.

## Connect real tools

A draft needs no connections. To go live, each tool needs a `[tools.<Name>]` section in the organization's [bindings](/server/bindings). Two things differ from a server deployment:

- Bindings can't read environment variables, because your app writes them. Store the value as a secret and use `${secret:name}`.
- Storage, approvals and server settings are managed for you, so `[server]`, `[actors]`, `[threads]`, `[ingress]`, `[files]`, `[checkpointer]` and `[mcp_server]` are refused.

## Your data

Everything stays on your computer, readable only by your user account:

| System | Folder |
| :--- | :--- |
| macOS | `~/Library/Application Support/aorg` |
| Windows | `%LOCALAPPDATA%\aorg` |
| Linux | `$XDG_DATA_HOME/aorg`, or `~/.local/share/aorg` |

Drafts and live organizations keep separate state, so a simulated payment never counts as a real one. State, approvals and history survive a crash or restart. If the computer stops while an outside call is in progress, that call is repeated with the same idempotency key, so connect services that honor one.

`host.log` in that folder has the host's log. Set `AORG_DESKTOP_HOME` to use another folder.

## Work on the map

The map is built from Mission Control's own code into one file. After changing `src/mission-control` or `tools/map-app`:

```bash
cd tools/map-app
npm ci
npm run build   # writes src/maf/AutoOrg.Server/Desktop/map-app.html
npm test
```

The acceptance tests in `tests/desktop` drive the real server over MCP, and a browser with a passkey.
