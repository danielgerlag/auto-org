---
title: How aorg works with AI apps
description: The two processes behind aorg in an AI app, when each one runs, where your organizations are stored, and what chats and apps share.
---

# How aorg works with AI apps

Your organizations belong to your user account, not to a chat. Every chat in every AI app on the computer talks to the same background host, and the host runs them all.

```text
Claude, chat 1 ─┐
Claude, chat 2 ─┴─ aorg-server mcp ─┐
VS Code ────────── aorg-server mcp ─┼─► background host ─► files on your disk
Your browser (map and approvals) ───┘
```

## What runs, and when

| | Connector, `aorg-server mcp` | Background host |
| :--- | :--- | :--- |
| Does | Passes requests from one AI app to the host | Runs organizations and reminders, [listens to other apps](/ai-apps/connect#act-on-what-happens-in-another-app), and shows the map and the approval pages |
| How many | At least one for each AI app | One for your user account |
| Starts | With the AI app | When something first needs it |
| Stops | With the AI app | When you log out or shut down, or if it crashes |

The host doesn't stop when it has nothing to do. Quitting your AI app doesn't stop it either, because the app isn't its parent process.

After a restart or a crash, the host stays off until an AI app uses aorg or you run `aorg-server open`. It then continues from its saved state. Nothing runs in between, so a reminder that came due is late.

To start the host when you log in and restart it after a crash:

```bash
aorg-server service install     # also: service status, service uninstall
```

On Linux the service stops when you log out, unless you run `loginctl enable-linger`. Nothing runs while the computer is asleep or off. If you need that, [use a server](/ai-apps-remote).

If two apps have different versions of aorg, the newer version takes over the host and the older one uses it. Your organizations and unfinished work move with it.

## What chats share

- **Every chat sees every organization.** You can build one in Claude today and use it from VS Code tomorrow. Any chat with aorg can also change your drafts.
- **Chats don't share what was said.** A new chat knows nothing about your organization until it looks. Ask it to list your aorg organizations.
- **Another user account on the computer has its own host and data.** So does each person on [a server](/ai-apps-remote).

## Where your data is

Organizations, their records and their history stay on your computer, in files only your user account can read. There is no copy in the cloud. When an organization uses an AI model or a connected tool, what it sends there leaves the computer.

| System | Folder |
| :--- | :--- |
| macOS | `~/Library/Application Support/aorg` |
| Windows | `%LOCALAPPDATA%\aorg` |
| Linux | `$XDG_DATA_HOME/aorg`, or `~/.local/share/aorg` |

| Inside it | Contents |
| :--- | :--- |
| `registry` | Each organization's source, its bindings, and whether it is a draft or live |
| `actors` | Current state, queued work, reminders and waiting decisions |
| `orgs` | History, and the conversations of AI agents |
| `files` | Files that organizations store |
| `owner` | The public half of your passkey, and the approval log |
| `host.log` | The host's own log |

Don't edit these files. Ask your AI app to make the change instead. To use another folder, set `AORG_DESKTOP_HOME`.

Keys and passwords are [stored separately](/ai-apps/connect#store-a-secret).

Drafts and live organizations keep separate state, so a simulated payment never counts as a real one. State, approvals and history survive a crash of the program. A power cut can still lose the last moments of work. If the computer stops during a call to an outside service, the host repeats that call with the same idempotency key, so connect services that honor one.

## Let your app react

Your app can start work by itself when an organization finishes something, for example when a refund you approved an hour ago has been paid. The app must support [MCP Events](https://github.com/modelcontextprotocol/ext-events) and be running. Many apps don't yet. Try it by asking:

> "When my refund organization sends RefundPaid, write a short note about it."

[The tutorial](/ai-apps/tutorial#_6-let-your-ai-app-hear-about-it) shows this with a practice app.

There is one event for each kind of message that an organization can send to `External`. Its name is the organization's id and the message, such as `refunds.RefundPaid`.

- **It covers everything the organization sends out,** also what no chat asked for, such as a reminder. Something that waits for your decision isn't an event. That is a [notification](#notifications).
- **Drafts send events too,** and say that they are drafts. Going live starts a new list.
- **An app that was closed catches up.** aorg keeps what was sent for a day. If the app comes back later than that, it is told that something is missing.
- **The app can receive an event twice,** for example after a crash. Each has an id that stays the same.
- **A host that you stop stays stopped** while your app only waits for events. Using aorg or restarting the app starts it again, and the app then gets what it missed.

::: warning
An event can contain text that other people wrote, and your app's AI reads it. An app that answers an event by sending work to the same organization can also go round in circles. aorg doesn't stop that, so check whether your app does.
:::

For the other direction, an organization can [listen to another app](/ai-apps/connect#act-on-what-happens-in-another-app). That works with every AI app closed.

## Notifications

You get a desktop notification when something needs your decision, when an organization stopped listening to another app, or when its work keeps failing. The last one comes after about 15 seconds. The work isn't lost then: it is [retried for up to 23 hours](/persistence#failed-deliveries). You hear about it once more if it is given up. Both open the page where you can [retry or stop it](/ai-apps/approvals#when-work-keeps-failing). Many items that fail for the same reason count as one. On macOS, clicking it doesn't open the page. Run `aorg-server open`, or use the link in your app. To turn notifications off, run `aorg-server notifications off`.

## What your app can call

| Tool | What it does |
| :--- | :--- |
| `list_templates`, `get_template` | Starter organizations to use or change |
| `get_authoring_guide` | How to write an organization or connect its tools |
| `verify_org` | Checks source. Each problem has a code, a fix and usually a line. A broken rule shows the steps that break it |
| `create_org` | Creates a draft |
| `list_orgs`, `show_org` | Lists organizations, or shows one on the map, with up to ten results it sent out in the last day |
| `send_work`, `get_status` | Sends a message and follows it |
| `simulate_decision` | Answers a decision, in drafts only |
| `list_approvals` | What waits for you, with the link |
| `propose_change` | Changes a draft, or asks you to change a live organization or take one live |
| `connect_model`, `connect_tool` | Shows what is connected and gives you the link to connect more |
| `pause_org`, `delete_org` | Stops an organization taking new work, or removes it |
| `move_org` | Moves an organization to [a server](/ai-apps-remote) |

`send_work` accepts only messages declared as an `input` in a `verify` block that checks at least one rule.
