---
title: Use aorg from your AI app
description: Let Claude, ChatGPT, Antigravity, VS Code or another MCP app build, run and watch small organizations on your computer, with approvals only you can give.
---

# Use aorg from your AI app

Ask your AI app for an organization, and it builds one that keeps working after the chat closes. You watch it on a live map, and you decide anything that matters.

> "Set up an expense desk. Pay small claims automatically, and ask me about anything over $50."

::: info Preview
This is new, and it hasn't been tried in every app yet. [Which apps work](#which-apps-work) says what has. To write `.aorg` files yourself instead, start with [Language Basics](/language-tutorial).
:::

## Install

Install `aorg-server`, then let it add itself to the AI apps you have:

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

Restart the AI app afterwards.

To see what `connect` would change, run `aorg-server connect --dry-run`. To take it out again, run `aorg-server connect --undo`. Your other settings and servers stay as they are. If a settings file isn't valid, `connect` reports it and leaves it alone. VS Code shares its entry with Copilot CLI, and ChatGPT shares its entry with Codex.

**Without a terminal.** Each [release](https://github.com/danielgerlag/auto-org/releases) has packages that download the server and check it before running it:

- For Claude Desktop, open `aorg-claude-desktop.mcpb`.
- For apps that support Agent Plugins, install `aorg-agent-plugin.zip` as a plugin.

For any other MCP app, add a server with the command `aorg-server` and the argument `mcp`.

## Build your first organization

Say these to your AI app, one at a time:

1. **"Create an expense approvals organization from the aorg template."** The app creates a draft. A draft really runs, but every outside tool is simulated, so nothing it does reaches anyone.
2. **"Submit a $200 expense for train tickets."** The template pays up to $50 by itself, so this one waits for a manager. That's you.
3. **"What is waiting for me?"** The app gives you a link. Open it and choose the request. The first time, you set up a passkey. Then leave **Approved** on **Yes** and choose **Submit**.
4. **"What happened to the expense?"** The app reports that it was paid. In a draft, that payment was simulated.

There are templates for renewal reminders, hiring, publishing, maintenance and an inbox too. If none fits, describe what you want in your own words.

Next, [let another app start the work](/ai-apps/tutorial), with your AI app closed.

## See the map

Ask **"Show me the expense approvals organization on the map."** In an app that supports it, the map opens in the chat and follows the work as it happens.

If you only get text, open the **Full view** link in the answer. It shows the same map in your browser, in Mission Control. You can also run `aorg-server open` and choose **Your organizations on the map**.

## Make it real

1. [Connect its tools](/ai-apps/connect) to the services you use.
2. Ask the app to take the organization live.
3. Read the approval page. It lists what the organization can do for real, what each tool connects to and which secrets it can use. Your AI app wrote those settings, so check the addresses.

Try it with a service's test account first. To see a live organization without connecting anything of your own, use the [Live Treasury Bank](/live-treasury-bank#drive-it-from-your-ai-app-preview), a pretend bank that runs on your computer. For one that works on a real GitHub repository, see the [GitHub software factory](/github-factory-tutorial#run-it-from-your-ai-app-preview).

## Keep it running

Your organizations run in a background host, not in the chat. The host starts when an AI app needs it, so after a restart they wait until you use one. To start the host when you log in:

```bash
aorg-server service install
```

[How it works](/ai-apps/how-it-works) covers what runs when, and where your data is.

## Which apps work

| App | Map | Tried with a real app |
| :--- | :--- | :--- |
| Claude Desktop | In the chat | Tools, approvals and map on macOS |
| VS Code (GitHub Copilot) | In the chat | Tools and map on macOS |
| Antigravity | Next to the chat, and under **Organizations** in the sidebar | Tools, drafts and map on macOS |
| ChatGPT desktop | Unconfirmed for servers on your computer | Not yet. It works, with the map, with [a server](/ai-apps-remote) |
| Copilot CLI and other terminal agents | Link to your browser | Copilot CLI on macOS |

The map column follows each app's own documentation. If yours behaves differently, [tell us](https://github.com/danielgerlag/auto-org/issues).

To use aorg from the web or a phone, or with several people, [run it on a server](/ai-apps-remote).

## Remove it

```bash
aorg-server connect --undo
aorg-server service uninstall --delete-data   # or --keep-data
```

`--delete-data` removes your organizations, history, passkey and stored secrets.
