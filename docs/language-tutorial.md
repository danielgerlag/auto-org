# `.aorg` Language Basics

Build a refund desk that pays small claims automatically and requires a manager's approval above $500. Copy the `.aorg` blocks in order into `refund.aorg`. The example needs no LLM or payment credentials to verify.

## 1. Organizations and messages

The `org` header names and versions the whole file. Declarations follow it directly. `msg` describes the fields each sender must supply.

```aorg
org RefundDesk version "1.0.0"

msg RefundRequested(ticket_id: Id, amount_usd: Int)
msg RefundIssued(ticket_id: Id, amount_usd: Int)
```

Here `Id` identifies a ticket and `Int` represents whole dollars. See [types](/language/lexical-and-keywords#type-system) for other choices.

## 2. Tools and roles

```aorg
irreversible tool PaymentApi {
  refund(ticket_id: Id, amount_usd: Int) -> Str
  cost_usd: 0.02
}

role Manager sla 4h timeout expire

approval ApproveRefund(ticket_id: Id, amount_usd: Int) {
  prompt "Approve this refund over $500?"
  optional reason: Str = ""
}
```

An `irreversible` call goes to the durable outbox after the actor commits. The actor cannot bind its return value. `approval` supplies a Boolean `approved` response and authorizes the bound instruction only if the role approves it. Use a general [`task`](/language/declarations#tasks-and-approvals-task-approval) for a custom response and authorization condition.

## 3. Pure decisions

```aorg
decision RefundTier(usd: Int) first {
  usd > 500 => NeedsManager
  else => AutoPay
}
```

`first` picks the first matching row. Only `first` accepts a final `else`. Because both results are symbolic labels, the compiler infers the closed enum `RefundTierResult`. For strings, use an explicit `-> Str` before `first` and quote the results. See [decision modes](/language/cognition-and-actors#decisions-decision).

## 4. Actors, handlers and actions

```aorg
actor RefundGate[ticket_id: Id] {
  state {
    closed = false
    pending_usd = 0
  }

  action pay(usd: Int) {
    closed = true
    call PaymentApi.refund(ticket_id, usd)
    emit RefundIssued(ticket_id, usd) -> External
  }

  on RefundRequested { amount_usd: amount } from Customer {
    require !closed && pending_usd == 0 && amount > 0
    match RefundTier(amount) {
      AutoPay => do pay(amount)
      NeedsManager => {
        pending_usd = amount
        assign ApproveRefund(ticket_id, amount) -> Manager for PaymentApi.refund(ticket_id, amount)
      }
    }
  }

  on reply: ApproveRefund from Manager {
    require !closed && pending_usd > 0
    if reply.approved {
      do pay(pending_usd)
    } else {
      closed = true
    }
  }
}
```

- `[ticket_id: Id]` isolates state per ticket. The initial values infer `Bool` and `Int`; give an empty set an explicit type, for example `approvals: Set<Role> = {}`.
- The first handler binds the message field `amount_usd` as `amount`. The second names the whole response `reply`. `from` restricts senders. A failed `require` aborts the turn without committing changes or effects.
- `match` covers every possible result. `do pay(...)` expands the local action in the same turn, not as a new message. `External` routes the notification outside the organization.
- `assign ... for` binds the approval to the operation and **all** its arguments. It does not call the tool. While the request is pending, a second message cannot replace the amount. A refusal closes the ticket without a payment.

## 5. Verify what gets paid

```aorg
verify RefundSafety {
  bounds {
    Id: {"T-1"}
    amount_usd: {0, 500, 501}
    max_mailboxes: 2
  }
  input Customer: RefundRequested -> RefundGate

  for RefundGate {
    invariant NonNegativePending: pending_usd >= 0
  }

  effect PaymentApi.refund from RefundGate {
    invariant LargeRefundApproved: amount_usd > 500 implies approved_by(Manager)
    at_most_once OneRefundPerTicket by ticket_id
  }
}
```

The actor invariant checks each ticket's state. The effect invariant checks the **actual call arguments**, not merely what the actor recorded. The last rule forbids a second committed instruction for the same ticket. The payment adapter still needs to deduplicate delivery retries.

```bash
aorg fmt refund.aorg
aorg verify refund.aorg
```

Try changing the decision threshold to `600` without changing the effect invariant. A $501 payment can now bypass approval, so verification should produce a counterexample. Restore `500` before continuing.

## 6. Add an agent without granting payment authority

The [SimpleSupportDesk example](https://github.com/danielgerlag/auto-org/blob/main/examples/SimpleSupportDesk/desk.aorg) adds a `judge` to screen tickets and an `agent` to propose a reply and amount. A `policy` denies agents access to the payment tool. The actor still checks the proposal and owns the payment. See [agents and actors](/language/cognition-and-actors) for the complete capability syntax.

Next, follow the [Verification Walkthrough](/verification-walkthrough) to read static diagnostics, decision proofs, counterexamples, and coverage reports.
