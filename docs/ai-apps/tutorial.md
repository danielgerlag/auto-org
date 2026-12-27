---
title: "Tutorial: work with your other apps"
description: Another app starts work in an organization, you approve what matters, and your AI app hears about the result. With a practice app that needs no account.
---

# Tutorial: work with your other apps

In this tutorial, somebody asks for a chair on a web page. An organization notices, asks you, and marks the request as approved. Your AI app is closed the whole time.

It takes about ten minutes. You need `aorg-server` [connected to your AI app](/ai-apps#install), and Python 3. You don't need an account or an AI model.

::: info Preview
This is new, and it hasn't been tried in every app yet. [Which apps work](/ai-apps#which-apps-work) says what has.
:::

## The idea

```text
            a new request              "it's answered"
Request board ─────────► Organization ─────────► Your AI app
     ▲                    │        ▲             (if open)
     └─ approved or not ──┘        │
                             you decide what's big
```

**The organization is the part that keeps running.** It runs in the background on your computer, not in a chat. Your AI app builds it and can look at it, but closing the app doesn't stop it.

**The request board stands for any app you already use.** It has an MCP server, which is how an organization hears from it and changes things in it. It knows nothing about aorg.

## 1. Start the request board

From a clone of [the repository](https://github.com/danielgerlag/auto-org):

```bash
python3 examples/RequestBoard/board.py
```

Open `http://127.0.0.1:4100`, and leave the terminal running. On Windows the command may be `python`.

## 2. Build the organization

Attach [`requests.aorg`](https://github.com/danielgerlag/auto-org/blob/main/examples/RequestBoard/requests.aorg) and [`bindings.toml`](https://github.com/danielgerlag/auto-org/blob/main/examples/RequestBoard/bindings.toml) to a chat, or paste their contents. Then say:

> "Connect the MCP server at http://127.0.0.1:4100/mcp to aorg as Board. Then create an aorg organization called requests from these two files, exactly as they are, and take it live."

You get a link. Before you open it, here is what you're about to approve.

**The rules.** Up to $50 is approved without you. Anything above that waits for you.

<<< ../../examples/RequestBoard/requests.aorg#desk{aorg}

`emit … -> External` is how the organization says that it's done. You'll need that in step 6.

The file also has a `verify` block. aorg tries every order in which things can happen, with a request on each side of the limit. It only accepts the organization if nothing above $50 gets approved without you.

**The connections.** The first part is what the organization can do on the board. The second is what it hears from it.

<<< ../../examples/RequestBoard/bindings.toml

## 3. Take it live

Open the link. The first time, you set up a passkey. The page then lists what the organization can change and what it listens to:

![The approval page for RequestDesk. It says that Board can take actions that can't be undone, that the organization is told about request.made, and which rules were checked.](/screenshots/request-board-approval.png)

The second yellow box warns that an organization which writes to the app it listens to could end up answering itself. This one can't, because an answer isn't a new request. Choose **Approve**.

Until now it was a draft, and a draft doesn't listen to other apps. From now on it hears each new request, but not the ones that were already on the board.

## 4. Close your AI app

Really close it. Then ask for two things on the board:

| What you need | Cost | What happens |
| :--- | :--- | :--- |
| Notebook | 12 | It says **approved** after a second or two. Nobody was asked |
| Office chair | 300 | It stays **waiting**, and you get a desktop notification |

![The request board. The notebook for $12 is approved, and the office chair for $300 is waiting.](/screenshots/request-board.png)

The organization did both without a chat. It also remembers both. If aorg stops or crashes, the chair still waits for you [when it runs again](/ai-apps/how-it-works#what-runs-and-when). Only the practice board forgets, so leave its terminal open.

You have seven days. After that, the organization declines the request, as the `on timeout` rule says.

## 5. Decide

```bash
aorg-server open
```

Choose the request, then **Approve**. The board says **approved**.

Your AI app couldn't have done this for you. It can see that something waits and give you the link, but only your passkey decides.

## 6. Let your AI app hear about it

Open your AI app again and ask:

> "Show me the requests organization. What happened to the chair?"

This works in every app. Some apps can also be told by themselves, through [MCP Events](https://modelcontextprotocol.io/extensions/events/overview). We have tried this with OpenCode. In an app like that, say:

> "Whenever the requests organization sends RequestAnswered, tell me in one sentence what was decided."

Ask for a second monitor for $400 on the board, and decide it as before. The app writes its sentence without being asked. The app has to be running for this. If it was closed, [it catches up](/ai-apps/how-it-works#let-your-app-react) when it's back.

## What did what

| Part | In this tutorial | Keeps running without a chat |
| :--- | :--- | :--- |
| Another app | Tells about a request, and shows the answer | Yes |
| The organization | Remembers each request, applies your rules, and waits for you | Yes |
| You | Decide what the rules leave to you, with a passkey | |
| Your AI app | Builds the organization, looks at it, and reacts to it | No |

If you want something to happen for certain, put it in the organization. If you want an AI to do something extra when it happens to be around, let the app react.

## Use it with a real app

Give your AI app the address of the service's MCP server and say what should happen:

> "Connect the MCP server at https://mcp.example.com to aorg. When a new item appears there, ask me before anything is changed."

The service doesn't need to support events. If it doesn't, aorg [reads it on a timer](/ai-apps/connect#act-on-what-happens-in-another-app) instead.

If yours ever answers itself in a loop, it stops after 120 messages in an hour and tells you.

## Clean up

Ask your AI app to delete the requests organization, and approve that with the link. Then stop the board with Ctrl+C. The board keeps its requests in memory, so they are gone too.
