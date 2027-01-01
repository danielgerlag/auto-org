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
| See that work keeps failing, and give you the link | [Decide what happens](#when-work-keeps-failing) with work that failed |

## What an approval covers

The approval page shows what is asked for before you agree. Each approval is for one exact request and works once. If the organization changes first, the approval stops working.

The computer stores only the public half of your passkey. Neither your app nor anything it can read is able to approve.

## When work keeps failing

A call that fails, such as a payment, is [tried again by itself for up to 23 hours](/persistence#failed-deliveries). The page **Delayed and stopped work** shows what failed, the last error, and when it tries next and gives up. The notification opens it, and the approvals page links to it. Each choice needs your passkey, in drafts too:

- **Retry now** tries it again within a few seconds.
- **Stop** ends the retries. An organization can't [move](/ai-apps-remote#move-an-organization-from-a-computer) while something is being retried, so this also frees it to move. What you stopped doesn't move with it.
- **Send it again** is for work that stopped. After the 23 hours, check in the service itself whether it already happened, and confirm that on the page. The service may no longer recognize a repeat, so a payment could be paid twice.
- **It already went through** is for a stopped call that worked after all. It counts as done and isn't made again. What comes after it, such as telling you the result, goes on.
- **Drop it** gives up the call and everything after it. The page lists what is lost. It can't be brought back.

The organization's history says that you decided it. aorg can't check what really happened at the service, so look there first.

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
