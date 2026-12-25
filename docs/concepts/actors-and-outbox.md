---
title: Actors & the Outbox
description: Deterministic state machines, keyed entity instances, message stashing, and crash-safe irreversible tool calls.
---

# Actors & the Outbox

An `actor` is a deterministic state machine that owns state and enforces organizational rules. Every irreversible side effect (charging a card, deploying code, opening a PR) belongs inside an actor, never inside an LLM agent.

## Keyed instances

Every actor is keyed by an entity ID such as `ticket_id`, `order_id`, or `scan_id`:

```aorg
msg DraftResolution(ticket_id: Id, refund_usd: Int)
role Manager sla 4h timeout expire
approval ApproveRefund(ticket_id: Id, amount_usd: Int) {
  prompt "Approve this refund?"
}
irreversible tool PaymentApi {
  issue_refund(ticket_id: Id, amount_usd: Int) -> Str
}

actor RefundGateActor[ticket_id: Id] {
  state {
    paid = false
    pending_usd = 0
    approvals: Set<Role> = {}
  }

  on d: DraftResolution from SupportAgent {
    require !paid && pending_usd == 0
    if d.refund_usd <= 100 {
      paid = true
      call PaymentApi.issue_refund(ticket_id, d.refund_usd)
    } else {
      pending_usd = d.refund_usd
      assign ApproveRefund(ticket_id, pending_usd) -> Manager
        for PaymentApi.issue_refund(ticket_id, pending_usd)
    }
  }
}
```

Messages with the same `ticket_id` are serialized against that single instance; messages for different tickets run concurrently without sharing mutable state.

## Guards and out-of-order messages

- **`require <cond>`** rejects a message if the precondition is false, leaving actor state unchanged.
- **`stash_until <cond>`** parks a message that arrived early (for example, a CI callback arriving before the PR metadata) and replays it automatically once state satisfies the condition.

## Two-phase post-commit outbox

Tools declared as `irreversible tool` cannot be called pre-commit and cannot bind a return value inside a handler. When an actor executes `call PaymentApi.issue_refund(...)`:

1. The runtime commits the new actor state and the outbound call intent atomically in one transaction.
2. A background outbox worker executes the external API call with a deterministic `idempotency_key` derived from `(org, actor, key, envelope_id, call_index)`.

Delivery is at least once. If the process crashes before acknowledging a call, the outbox retries it with the same `idempotency_key`. The tool adapter or downstream API must deduplicate that key to prevent a repeated side effect.

## Related

- [Language Reference: Cognition & Actors](/language/cognition-and-actors)
- [Persistence & Recovery](/persistence)
