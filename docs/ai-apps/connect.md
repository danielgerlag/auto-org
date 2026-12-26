---
title: Connect tools, models and secrets
description: Connect an organization built in your AI app to real services, an AI model and stored secrets, and limit what it spends.
---

# Connect tools, models and secrets

A new organization is a draft, and its tools are simulated. Before you take it live, each tool needs a real service. Your AI app writes these settings. You sign in, enter keys and approve.

You do your part on the **Connections** page. Run `aorg-server open` and choose **AI model, tools and spending limits**, or ask your app for the link. Never put a key or password in the chat.

## Connect a service that has an MCP server

This is the way to connect most public services. Ask your app, for example:

> "Connect the MCP server at https://mcp.example.com to aorg, and use it in this organization."

You can also give it a command that runs a server on your computer. If the server needs a sign-in, you do that on the **Connections** page. Running a program, or sending it a stored secret, needs your approval first.

aorg treats every operation as irreversible unless the server marks it as read-only.

## Connect a program or your own web service

Tell your app what to connect and let it write the bindings. Bindings are the part of an organization's settings that says what each tool connects to.

- For a service that has a command-line tool, use `backend = "cli"`. [Tool libraries](/tool-libraries) has examples, including Stripe.
- For a web service you write yourself, use `backend = "http"`. It sends requests in aorg's own format, so it can't call a public API directly.

For example, the expense approvals template declares this tool:

```text
irreversible tool Payments {
  pay(expense_id: Id, amount: Int) -> Str
}
```

These bindings connect it to your own service:

```toml
[tools.Payments]
backend = "http"
url = "https://payments.example.com/v1"
header.Authorization = "Bearer ${secret:payments_token}"
map.pay = "/payouts"
```

The name after `tools.` must match the tool's name in the organization. `Payments.pay` now sends this to `https://payments.example.com/v1/payouts`:

```json
{
  "tool": "Payments",
  "op": "pay",
  "correlationId": "...",
  "caller": "ExpenseDesk",
  "idempotencyKey": "...",
  "args": { "expense_id": "E2", "amount": 20 }
}
```

The same call can arrive twice after a crash. Your service must do the work once for each `idempotencyKey`. [Declarative bindings](/server/bindings) lists the other settings.

Bindings are stricter here than on a server you run yourself:

- They can't read environment variables, because your AI app writes them. Use `${secret:name}`.
- aorg manages storage, approvals and server settings, so it refuses `[server]`, `[actors]`, `[threads]`, `[ingress]`, `[files]`, `[checkpointer]` and `[mcp_server]`.

To use bindings you wrote yourself, paste them into the chat and ask the app to apply them.

## When a change takes effect

| | Draft | Live |
| :--- | :--- | :--- |
| Tool bindings | Saved, but the tools stay simulated | Used |
| Model settings | Used | Used |
| Changing either | At once | After you approve with your passkey |

An organization can't go live while one of its tools has no bindings.

## Store a secret

On the **Connections** page, open **Add a secret**, then enter a name and a value. Bindings refer to it as `${secret:name}`. Your AI app sees the name and never the value.

aorg keeps secrets in the macOS Keychain, encrypted for your account on Windows, or in the Linux keyring. On Linux without a keyring, it uses a file only you can read, and the page says so. Any program that runs as you can still ask the system for them.

## Connect an AI model

An organization needs a model only if it has AI agents or judges. Connect one on the **Connections** page, and every organization uses it:

- Sign in with OpenRouter.
- Use a GitHub token for Copilot. Copilot can't run judges.
- Enter a key for any service with an OpenAI-compatible API.

To give one organization a different model, ask your app to set it in that organization's bindings.

## Limit what it spends

Each organization can spend $2 a day on AI, and all drafts together $5. Change a limit on the **Connections** page. Raising one needs your passkey.

aorg doesn't make a call that could pass the limit. If it doesn't know a model's price, it assumes a high one. It counts only what it sends to the model, so set a limit with your provider too.
