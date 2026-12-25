---
title: Use aorg from your AI app
description: Let Claude, ChatGPT, Antigravity, VS Code or another MCP app build, run and watch small organizations on your computer, with approvals only you can give.
---

# Use aorg from your AI app

Ask your AI app for an organization and it builds one that keeps working after the chat closes. You watch it on a live map, and you decide anything that matters.

> "Set up an expense desk. Pay small claims automatically, and ask me about anything over $50."

To use it from the web or a phone, or with several people, [run it on a server](/ai-apps-remote).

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

Restart the app afterwards. `aorg-server connect --dry-run` shows what would change, and `--undo` takes it out again. Your other settings and servers stay as they are, and a settings file that isn't valid is reported, not changed.

Two of these settings are shared: VS Code's entry is also used by Copilot CLI, and ChatGPT's by Codex.

**Without a terminal.** Each [release](https://github.com/danielgerlag/auto-org/releases) has packages that download the server for you and check it before running it:

- **Claude Desktop:** open `aorg-claude-desktop.mcpb`.
- **Apps that support Agent Plugins** (ChatGPT desktop, Antigravity, VS Code): install `aorg-agent-plugin.zip` as a plugin.

Any other MCP app can use the server directly: the command is `aorg-server` with the argument `mcp`.

| App | Tools | Live map |
| :--- | :---: | :--- |
| Claude Desktop | Yes | In the chat |
| VS Code (GitHub Copilot) | Yes | In the chat |
| Antigravity app | Yes | In the side panel |
| ChatGPT desktop | Yes | Not confirmed for local servers. You get text and a link to Mission Control |
| Terminal agents | Yes | Text and a link to Mission Control |

This table follows each app's own documentation. If yours behaves differently, [tell us](https://github.com/danielgerlag/auto-org/issues).

## How it works

1. **It starts as a draft.** Your app writes the organization, checks its rules, and starts it. A draft really runs, but every outside tool is simulated, so nothing it does reaches anyone.
2. **You try it.** Ask the app to send some work through, and watch the map. In a draft the app can also play your part in a decision, to test what happens next.
3. **You take it live.** The app asks; you approve on a page that lists what the organization can do for real and what it connects to.
4. **It asks you.** When it needs a decision, you get a link to the approval page.

Not sure where to start? Ask for a starter organization. There are templates for expense approvals, renewal reminders, hiring, publishing, maintenance and an inbox.

The organization runs in a small background host, not in the chat. By default the host starts when an AI app needs it, so after a restart your organizations wait until you open one. To keep them running from login:

```bash
aorg-server service install     # also: service status, service uninstall
```

On Linux the service stops when you log out, unless you run `loginctl enable-linger`.

You get a desktop notification when something needs your decision. On macOS, clicking it doesn't open the page; run `aorg-server open`, or use the link in your app. `aorg-server notifications off` turns them off.

## Approvals

Approvals use a passkey: your fingerprint, face or computer PIN. You set it up the first time you approve something.

| Your app can | Only you can |
| :--- | :--- |
| Write, check and create drafts | Take an organization live |
| Send work and read results | Answer a decision an organization asks for |
| Change drafts | Change a live organization, unless the edit has no effect |
| Pause an organization | Change what a live organization's tools connect to |
| | Resume or delete a live organization, or delete one that was live before |

The computer stores only the passkey's public half, so neither your app nor anything it can read is able to approve. Each approval is tied to one exact request, works once, and stops working if the organization changes first.

::: warning What this doesn't protect against
An AI app that can run any command on your computer is running as you. It can't use your passkey, but it could edit this program's files directly. If you give an app that much access, treat a live organization as only as safe as that app.
:::

**Lost your passkey?** Run `aorg-server owner reset`. Every live organization goes back to draft and everything waiting for approval is discarded, so resetting never approves anything.

## What your app can call

| Tool | What it does |
| :--- | :--- |
| `list_templates`, `get_template` | Starter organizations to use or change |
| `get_authoring_guide` | How to write an organization or connect its tools |
| `verify_org` | Checks source. Each problem has a code, a fix and usually a line; a broken rule shows the steps that break it |
| `create_org` | Creates a draft |
| `list_orgs`, `show_org` | Lists organizations, or shows one on the map |
| `send_work`, `get_status` | Sends a message and follows it |
| `simulate_decision` | Answers a decision, in drafts only |
| `list_approvals` | What waits for you, with the link |
| `propose_change` | Changes a draft, or asks you to change a live organization or take one live |
| `connect_model`, `connect_tool` | Shows what is connected and gives you the link to connect more |
| `pause_org`, `delete_org` | Stops intake, or removes an organization |
| `move_org` | Moves an organization to [a server](/ai-apps-remote) |

`send_work` accepts only messages declared as an `input` in a `verify` block that checks at least one rule.

## Connect a model, tools and secrets

Run `aorg-server open` and choose **AI model, tools and spending limits**, or ask your app for the link. You type keys and passwords there, never in the chat, and your app sees only their names.

**AI model.** Only organizations with AI agents or judges need one. Sign in with OpenRouter, use a GitHub token for Copilot, or enter a key for any service with an OpenAI-compatible API. Copilot can't run judges.

**Spending limit.** Each organization can spend $2 a day on AI until you change it, and all drafts together $5. Raising a limit needs your passkey. A call that could pass the limit isn't made. When a model's price isn't known, a high one is assumed. Limits count what aorg sends to the model, so set a limit with your provider too.

**Tools.** Your app can connect any MCP server by address, or by a command that runs it. You sign in on the page when the server asks for it. Running a program, or sending it a stored secret, needs your approval first. Every operation the server doesn't mark as read-only is treated as irreversible.

**By hand.** Each tool of a live organization needs a `[tools.<Name>]` section in its [bindings](/server/bindings). Two things differ from a server deployment:

- Bindings can't read environment variables, because your app writes them. Store the value as a secret and use `${secret:name}`.
- Storage, approvals and server settings are managed for you, so `[server]`, `[actors]`, `[threads]`, `[ingress]`, `[files]`, `[checkpointer]` and `[mcp_server]` are refused.

Secrets are kept in the macOS Keychain, encrypted for your account on Windows, or in the Linux keyring. A Linux computer without a keyring gets a file only you can read, and the page says so. Any program that runs as you can still ask the system for them.

## Your data

Everything stays on your computer, readable only by your user account:

| System | Folder |
| :--- | :--- |
| macOS | `~/Library/Application Support/aorg` |
| Windows | `%LOCALAPPDATA%\aorg` |
| Linux | `$XDG_DATA_HOME/aorg`, or `~/.local/share/aorg` |

Drafts and live organizations keep separate state, so a simulated payment never counts as a real one. State, approvals and history survive a crash or restart of the program. A sudden power cut can still lose the last moments of work. If the computer stops while an outside call is in progress, that call is repeated with the same idempotency key, so connect services that honor one.

`host.log` in that folder has the host's log. Set `AORG_DESKTOP_HOME` to use another folder.

To remove everything:

```bash
aorg-server connect --undo
aorg-server service uninstall --delete-data   # or --keep-data
```

`--delete-data` removes your organizations, history, passkey and stored secrets.

## Work on the map

The map is built from Mission Control's own code into one file. After changing `src/mission-control` or `tools/map-app`:

```bash
cd tools/map-app
npm ci
npm run build   # writes src/maf/AutoOrg.Server/Desktop/map-app.html
npm test
```

The acceptance tests in `tests/desktop` drive the real server over MCP, and a browser with a passkey.
