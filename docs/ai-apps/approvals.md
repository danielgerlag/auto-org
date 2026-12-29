---
title: Approvals and safety
description: What an AI app can do with your organizations, what only you can approve, and what the approvals don't protect against.
---

# Approvals and safety

An AI app can build and run organizations for you. It can't make one real, or answer a decision that a live one asks you for. Those need your passkey: your fingerprint, face or computer PIN. You set it up the first time you approve something.

## Who can do what

| Your app can | Only you can |
| :--- | :--- |
| Write, check and create drafts | Take an organization live |
| Send work and read results | Answer a decision a live organization asks for |
| Change drafts, and answer decisions in them | Change a live organization, unless the edit has no effect |
| Pause an organization, or what it listens to | Change what a live organization connects or listens to |
| | Start listening again after it stopped itself |
| | Resume or delete a live organization, or delete one that was live before |

## What an approval covers

The approval page shows what is asked for before you agree. Each approval is for one exact request and works once. If the organization changes first, the approval stops working.

The computer stores only the public half of your passkey. Neither your app nor anything it can read is able to approve.

## What this doesn't protect against

::: warning
An AI app that can run any command on your computer is running as you. It can't use your passkey, but it could edit this program's files. If you give an app that much access, a live organization is only as safe as that app.
:::

- **A wrong address you approve.** Your app writes the bindings. The approval page shows them, but aorg can't tell whether an address is the one you meant.
- **A tool that isn't what it says.** aorg can't check a service's claim that an operation only reads.
- **Other programs.** Anything that runs as you can ask the system for your stored secrets.

## If you lose your passkey

```bash
aorg-server owner reset
```

Every live organization goes back to draft, and aorg discards everything that was waiting for approval. Resetting never approves anything.
