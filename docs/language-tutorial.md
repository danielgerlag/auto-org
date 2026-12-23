# `.aorg` Language Basics

Build a small support team. A customer sends a ticket, an actor tracks it, and a person in Finance handles larger requests. A payment tool issues the refund and the desk sends a receipt.

You'll run the desk in Mission Control and follow two tickets. The desk handles the first on its own. The second waits for you.

You need only the [installed CLI](/installing#aorg-cli). You'll enter the amount yourself instead of asking an agent to propose it. All payments are simulated.

Create an empty file called `refund.aorg`. Append each of the five `.aorg` blocks below to that file in order.

::: tip Using VS Code?
The optional [VS Code extension](/vscode-extension#installation) highlights `.aorg` syntax and checks your file as you type. Once you've added all five blocks, select the graph icon in the editor title bar to see how the desk fits together.
:::

## 1. Organizations and messages

The `org` header names and versions the whole file. Declarations follow it directly. `msg` describes the fields each sender must supply.

```aorg
org RefundDesk version "1.0.0"

msg RefundRequested(ticket_id: Id, amount_usd: Int)
msg RefundIssued(ticket_id: Id, amount_usd: Int)
```

Here `Id` identifies a ticket and `Int` represents whole dollars. See [types](/language/lexical-and-keywords#type-system) for other choices.

## 2. Tools and roles

Declare the payment operation and who can approve it. `FinanceLead` has four hours to respond before the request expires.

```aorg
irreversible tool PaymentsApi {
  refund(ticket_id: Id, amount_usd: Int) -> Str
  cost_usd: 0.02
}

role FinanceLead sla 4h timeout expire

approval ApproveRefund(ticket_id: Id, amount_usd: Int) {
  prompt "Approve this refund over $1,000?"
  optional reason: Str = ""
}
```

`irreversible` means the runtime queues the payment for delivery after it saves the ticket. The approval response includes an `approved` flag.

## 3. Pure decisions

```aorg
decision RefundTier(usd: Int) first {
  usd > 1000 => NeedsApproval
  else => AutoPay
}
```

`first` picks the first matching row. Exactly $1,000 falls through to `AutoPay`. One dollar more selects `NeedsApproval`. The [decision table](/language/cognition-and-actors#decisions-decision) only chooses a route. It can't issue a payment.

## 4. Actors, handlers and actions

```aorg
actor RefundGate[ticket_id: Id] {
  state {
    closed = false
    pending_usd = 0
  }

  action pay(usd: Int) {
    closed = true
    call PaymentsApi.refund(ticket_id, usd)
    emit RefundIssued(ticket_id, usd) -> External
  }

  on RefundRequested { amount_usd: amount } from Customer {
    require !closed && pending_usd == 0 && amount > 0
    match RefundTier(amount) {
      AutoPay => do pay(amount)
      NeedsApproval => {
        pending_usd = amount
        assign ApproveRefund(ticket_id, amount) -> FinanceLead for PaymentsApi.refund(ticket_id, amount)
      }
    }
  }

  on reply: ApproveRefund from FinanceLead {
    require !closed && pending_usd > 0
    if reply.approved {
      do pay(pending_usd)
    } else {
      closed = true
    }
    pending_usd = 0
  }
}
```

`RefundGate` keeps separate state for each `ticket_id`. The first `on` handler accepts requests from `Customer`. Its `require` stops a second request from replacing a pending amount or reopening a closed ticket.

Both routes use `do pay(...)` to close the ticket and issue the refund. The larger refund has to wait: `assign ... for` asks `FinanceLead` to approve that exact ticket and amount. The second handler closes the ticket without paying if the answer is no.

## 5. Verify what gets paid

```aorg
verify RefundSafety {
  bounds {
    Id: {"T-1"}
    amount_usd: {0, 1000, 1001}
    max_mailboxes: 2
  }
  input Customer: RefundRequested -> RefundGate

  for RefundGate {
    invariant NonNegativePending: pending_usd >= 0
  }

  effect PaymentsApi.refund from RefundGate {
    invariant LargeRefundApproved: amount_usd > 1000 implies approved_by(FinanceLead)
    at_most_once OneRefundPerTicket by ticket_id
  }
}
```

The actor invariant checks each ticket's state. The effect invariant checks the **actual call arguments**, not merely what the actor recorded. The last rule forbids a second committed instruction for the same ticket. The payment adapter still needs to deduplicate delivery retries.

Save `refund.aorg`. Open a terminal in the same folder and run:

```bash
aorg verify refund.aorg
```

Look for `RefundSafety: PASS` and `[OK]`. The verifier checked both routes within the declared bounds. A warning about limited inputs describes those bounds.

## 6. Run the desk in Mission Control

```bash
aorg viz refund.aorg --mock-tools --port 5180
```

Leave the terminal running. Open [Mission Control](http://127.0.0.1:5180/mission/) in your browser. `--mock-tools` records calls without contacting a payment service.

1. On **Map**, select **Dispatch message**. Keep **Custom message** and enter `T-1` for `ticket_id` and `1000` for `amount_usd`. Select **Review message**, then **Send message**.
2. Open **Flights**. Look for `Tool:PaymentsApi.refund`. The gate paid without asking for approval.
3. Return to **Map** and dispatch another message with `ticket_id` set to `T-2` and `amount_usd` set to `1001`. Use a new ticket because the first one is closed.
4. Open **Inbox**. Check that `ApproveRefund` shows `T-2` and `1001`. Select **Approve**, then confirm with **Approve**.
5. Open **Flights**. For `T-2`, find `ROLE_TASK_RESPONDED` before `Tool:PaymentsApi.refund`. This time the gate waited for you.

Press `Ctrl+C` in the terminal to stop the host. Keep `refund.aorg` for the [Verification Walkthrough](/verification-walkthrough), where you'll change one line and see the verifier catch a missing approval.

To see how an agent can propose a refund without getting permission to pay, see [SimpleSupportDesk](https://github.com/danielgerlag/auto-org/blob/main/examples/SimpleSupportDesk/desk.aorg).
