# Verification Walkthrough

## Break the refund gate

Open `refund.aorg` from [Language Basics](/language-tutorial). Suppose finance wants fewer requests in the inbox. In `RefundTier`, change `usd > 1000 => NeedsApproval` to `usd > 10000 => NeedsApproval`. Leave the `LargeRefundApproved` invariant alone. Save the file and run:

```bash
aorg verify refund.aorg
```

Expect `RefundSafety: FAIL` and `VIOLATION: [EffectViolation] LargeRefundApproved`. Read the two steps below the violation:

1. `Customer` sends `RefundRequested` with `amount_usd=1001`.
2. `RefundGate` tries to call `PaymentsApi.refund` immediately. There's no approval between the request and the attempted payment.

That's a counterexample. The decision now allows a payment that the guarantee forbids. The verifier found it without running the payment service.

::: tip See the counterexample in VS Code
If you have the [VS Code extension](/vscode-extension#step-by-step-counterexample-debugger), select **Debug Counterexample** above `verify RefundSafety`. Use **Next** to follow the $1,001 request from `Customer` to `RefundGate` before you fix the rule.
:::

Restore `usd > 1000 => NeedsApproval`, save, and run `aorg verify refund.aorg` again. Look for `RefundSafety: PASS` and `[OK]`.

You can now [host your refund desk with `aorg-server`](/server-tutorial) or explore the checks below using the [verification examples](https://github.com/danielgerlag/auto-org/tree/main/examples/VerificationWalkthrough).

Run the commands below from `examples/VerificationWalkthrough/`. You can also load any of these files into Mission Control under **Deploy -> Verify candidate**. Output excerpts are illustrative: hashes, timing, and search counts can vary by build. The CLI's `[LIMITS]` labels are not source syntax; for example, write `max_mailboxes: 2` in `bounds`.

## 1. Static Firewall (`AORG001`)

AutoOrg enforces organizational policies statically, before running any model checker or starting a runtime. In `01-static-firewall-fail.aorg`, the `NoAgentWires` policy forbids AI agents from binding `WireApi`, while `RogueAgent` declares `tools WireApi`.

```aorg
policy NoAgentWires {
  deny agent(*) -> tool(WireApi)
}

agent RogueAgent {
  model "fast" turns 2
  tools WireApi
  receives WireRequested
  emits WireDone -> External
  escalates RiskLead
  "Attempt to send a wire directly."
}
```

```sh
aorg verify 01-static-firewall-fail.aorg
```

```aorg-output
[PARSE]  FirewallDemo v1.0.0 | contract=3ba921aa22c8 | law=0c7703796552
  [ERROR] AORG001: Agent 'RogueAgent' binds tool 'WireApi', violating organizational policy 'deny agent(*) -> tool(WireApi)'.
FAIL: Static analysis errors detected.
```

Because the violation is caught in `[STATIC]`, verification halts immediately with error code `AORG001`.

## 2. SMT Decision Completeness

The verifier checks `first` and `unique` decision tables for completeness. In `02-decision-smt-pass.aorg`, `EscalationPolicy` routes tickets by priority and ends with an `else` fallback row.

```aorg
decision EscalationPolicy(priority: Int) -> Str first {
  priority >= 4 => "manager_approval"
  priority >= 2 => "standard_queue"
  else => "auto_resolve"
}
```

```sh
aorg verify 02-decision-smt-pass.aorg
```

```aorg-output
[PARSE]  DecisionSmtDemo v1.0.0 | contract=5ee308ec9c5d | law=0bcc842c16da
[STATIC] PASS (0 warning(s))
[SMT]    EscalationPolicy.UniversalCompleteness: PROVED
  No verify blocks: no bounded properties checked. Add a verify block to check invariants or liveness.
[OK]     Verification completed. (30ms)
```

::: tip Why no BFS states appear
This spec has no `verify` block, so only `[PARSE]`, `[STATIC]`, and `[SMT]` run. To explore states and transitions with BFS, add a `verify` block as shown in Steps 3 through 5.
:::

## 3. BFS Invariant Violation

When a spec includes a `verify` block, the BFS model checker explores reachable states under the declared bounds and checks every invariant along the way. In `03-invariant-fail.aorg`, the `Wallet` actor starts with a balance of `50` and accepts `Withdraw` messages, but its `require` guard forgets to check `w.amount <= balance`.

```aorg
actor Wallet[acct_id: Id] {
  state {
    balance = 50
    tx_count = 0
  }
  // Bug: missing `w.amount <= balance` guard!
  on w: Withdraw from Client {
    require w.amount > 0 && tx_count < 2
    balance = balance - w.amount
    tx_count = tx_count + 1
  }
}

verify WalletSafety {
  bounds {
    Id: {"A1"}
    amount: {40, 60}
    max_mailboxes: 2
  }
  input Client: Withdraw -> Wallet
  for Wallet {
    invariant NonNegativeBalance: balance >= 0
  }
}
```

```sh
aorg verify 03-invariant-fail.aorg
```

```aorg-output
[PARSE]  BrokenWallet v1.0.0 | contract=faec9602ccb1 | law=15bce31ef6dd
[STATIC] PASS (0 warning(s))
[MODEL]  WalletSafety: FAIL (states=25, transitions=35, 485ms)
  [BOUNDS] WalletSafety: AutoDomains=True Id={A1} amount={40,60}
  [LIMITS] MaxStates=200000 MaxMailboxes=2 MaxAgentSteps=4 MaxRepeatTicks=2 MaxWorldInputsPerKey=2 MaxAgentEmitsPerActivation=2 AgentKeyPinning=True AgentStepCostUsd=0.25 AgentStepTokens=1000
  [ASSUME] world inputs: Client:Withdraw->Wallet
  [PROPERTY] WalletSafety.NonNegativeBalance (invariant, bfs, bounded): VIOLATED (inspect the counterexample)
  Use `aorg verify --show-domains` for the explored value domains.
[COVER]  handlers=1/1 branches=0/0 decision_rows=0/0 partial exploration; vacuity unknown keys=Wallet:1
[REDUCE] partial-order: steps of different `acct_id` correlation keys that commute are not interleaved in every order
  [WARN] Domain for 'msg:Withdraw.amount' flows through arithmetic (accumulation `balance = balance - w.amount`); its boundary representatives are approximate. Candidate values: `Withdraw.amount: {25, 50}` in `bounds`, or run `aorg verify --refine-domains` to search the exact boundaries with SMT.
VIOLATION: [SafetyInvariant] NonNegativeBalance
  Wallet[A1] violates self.balance >= 0  [self.balance=-10]  (03-invariant-fail.aorg:27)
  Step 1: [World:Client] emit Withdraw(acct_id=A1, amount=60) -> Wallet  (03-invariant-fail.aorg:24)
      + mailbox = Client -> Wallet: Withdraw(acct_id="A1", amount=60)
  Step 2: [Wallet[A1]] on Withdraw from Client  (03-invariant-fail.aorg:11)
      ✓ require w.amount > 0 && tx_count < 2  [w.amount=60, tx_count=0]  (03-invariant-fail.aorg:12)
      ~ Wallet[A1].balance: 50 -> -10
      ~ Wallet[A1].tx_count: 0 -> 1
      - mailbox = Client -> Wallet: Withdraw(acct_id="A1", amount=60)
```

BFS stops as soon as it finds a violation. The counterexample trace gives the shortest sequence of events that breaks `NonNegativeBalance`, showing `Wallet[A1].balance` dropping from `50` to `-10` after a withdrawal of `60`. The trace uses `self` for the instance bound by `for Wallet`. Equivalently, write `invariant NonNegativeBalance: forall w in Wallet: w.balance >= 0` directly inside `verify`.

## 4. Exhaustive BFS Proof

`04-invariant-pass.aorg` fixes the bug by adding `w.amount <= balance` to the `Withdraw` guard, and introduces concurrent `Deposit` and `Withdraw` inputs. `Deposit` also caps each amount: without `d.amount <= 1000000`, two huge deposits overflow the `Int` balance, which rolls the turn back with an evaluation error at runtime. `aorg prove` treats that as a harmless rollback, but a deposit the org silently rejects is still a bug worth ruling out in the guard. Both `NonNegativeBalance` and `BoundedTx` are checked across every reachable interleaving within the bounds.

```aorg
actor Wallet[acct_id: Id] {
  state {
    balance = 100
    tx_count = 0
  }
  on d: Deposit from Client {
    require d.amount > 0 && d.amount <= 1000000 && tx_count < 3
    balance = balance + d.amount
    tx_count = tx_count + 1
  }
  on w: Withdraw from Client {
    require w.amount > 0 && w.amount <= balance && tx_count < 3
    balance = balance - w.amount
    tx_count = tx_count + 1
  }
}

verify WalletSafety {
  bounds {
    Id: {"A1"}
    amount: {25, 60}
    max_mailboxes: 2
  }
  input Client: Deposit -> Wallet
  input Client: Withdraw -> Wallet
  for Wallet {
    invariant NonNegativeBalance: balance >= 0
    invariant BoundedTx: tx_count <= 3
  }
}
```

```sh
aorg verify 04-invariant-pass.aorg
```

```aorg-output
[PARSE]  VerifiedWallet v1.0.0 | contract=2896331bfbe5 | law=53cdaff48333
[STATIC] PASS (0 warning(s))
[MODEL]  WalletSafety: PASS (states=27149, transitions=89154, 1095ms)
  [BOUNDS] WalletSafety: AutoDomains=True Id={A1} amount={25,60}
  [LIMITS] MaxStates=200000 MaxMailboxes=2 MaxAgentSteps=4 MaxRepeatTicks=2 MaxSuspendedTurns=4 MaxWorldInputsPerKey=2 MaxAgentEmitsPerActivation=2 AgentKeyPinning=True AgentStepCostUsd=0.25 AgentStepTokens=1000
  [ASSUME] world inputs: Client:Deposit->Wallet (fair), Client:Withdraw->Wallet (fair)
  [ASSUME] delivery: reliable unordered mailbox; fresh inputs, no transport loss or duplication; ephemeral timers may be lost
  [ASSUME] scheduling: not used for safety
  [PROPERTY] WalletSafety.NonNegativeBalance (invariant, bfs, exhaustive finite): PROVED
  [PROPERTY] WalletSafety.BoundedTx (invariant, bfs, exhaustive finite): PROVED
  Use `aorg verify --show-domains` for the explored value domains.
[COVER]  handlers=2/2 branches=0/0 decision_rows=0/0 vacuous_invariants=0 vacuous_temporals=0 keys=Wallet:1
[REDUCE] partial-order: steps of different `acct_id` correlation keys that commute are not interleaved in every order
  [WARN] Domain for 'msg:Deposit.amount' flows through arithmetic (accumulation `balance = balance + d.amount`; accumulation `balance = balance - w.amount`); its boundary representatives are approximate. Candidate values: `Deposit.amount: {50, 499950, 500000, 999900}` in `bounds`, or run `aorg verify --refine-domains` to search the exact boundaries with SMT.
  [WARN] Domain for 'msg:Withdraw.amount' flows through arithmetic (accumulation `balance = balance + d.amount`; accumulation `balance = balance - w.amount`); its boundary representatives are approximate. Candidate values: `Withdraw.amount: {50, 499950, 500000, 999900}` in `bounds`, or run `aorg verify --refine-domains` to search the exact boundaries with SMT.
  [WARN] Bound: World inputs were limited to 2 per key for `input Client: Deposit -> Wallet`; raise `max_world_inputs_per_key` to explore longer input sequences.
  [WARN] Bound: World inputs were limited to 2 per key for `input Client: Withdraw -> Wallet`; raise `max_world_inputs_per_key` to explore longer input sequences.
[OK]     Verification completed. (1192ms)
```

Here BFS finishes an exhaustive finite search across 27,149 states and 89,154 transitions, proving both invariants with `handlers=2/2` and `vacuous_invariants=0`.

## 5. Multi-Actor Approval Gate and Coverage

A passing invariant is only useful if the model checker actually reached the handlers and branches you care about. `05-approval-gate-pass.aorg` exercises a two-actor flow (`Intake` forwarding to `PayoutGate`) with an SMT decision table (`PayoutTier`), a human approval gate (`FinanceLead`), and an irreversible outbox call (`BankApi.pay`).

```aorg
role FinanceLead sla 2h timeout expire

approval ApprovePayout(order_id: Id, amount_usd: Int) {
  prompt "Approve payout over $1,000"
}

irreversible tool BankApi {
  pay(order_id: Id, amount_usd: Int) -> Str
}

decision PayoutTier(amount_usd: Int) -> Str first {
  amount_usd > 1000 => "NeedsFinance"
  else => "AutoPay"
}

actor Intake[order_id: Id] {
  state { received = false }
  on m: PayoutRequested from Customer {
    require !received && m.amount_usd > 0 && m.amount_usd <= 2500
    received = true
    emit PayoutReviewed(order_id, m.amount_usd) -> PayoutGate
  }
}

actor PayoutGate[order_id: Id] {
  state {
    paid = false
    pending_usd = 0
    paid_usd = 0
  }
  on m: PayoutReviewed from Intake {
    require !paid && pending_usd == 0
    let tier = PayoutTier(m.amount_usd)
    if tier == "AutoPay" {
      paid = true
      paid_usd = m.amount_usd
      call BankApi.pay(order_id, m.amount_usd)
      emit PayoutSettled(order_id, m.amount_usd) -> External
    } else {
      pending_usd = m.amount_usd
      assign ApprovePayout(order_id, pending_usd) -> FinanceLead on_hash order_id
    }
  }
  on a: ApprovePayout from FinanceLead {
    require !paid && pending_usd > 0 && a.approved
    paid = true
    paid_usd = pending_usd
    call BankApi.pay(order_id, pending_usd)
    emit PayoutSettled(order_id, pending_usd) -> External
  }
}
```

```sh
aorg verify 05-approval-gate-pass.aorg
```

```aorg-output
[PARSE]  ApprovalGateFlow v1.0.0 | contract=8442db93c169 | law=3ea337b685e3
[STATIC] PASS (0 warning(s))
[SMT]    PayoutTier.UniversalCompleteness: PROVED
[MODEL]  PayoutSafety: PASS (states=255, transitions=638, 83ms)
  [BOUNDS] PayoutSafety: AutoDomains=True Id={ORD-1} amount_usd={200,2500}
  [LIMITS] MaxStates=200000 MaxMailboxes=2 MaxAgentSteps=4 MaxRepeatTicks=2 MaxSuspendedTurns=4 MaxWorldInputsPerKey=2 MaxAgentEmitsPerActivation=2 AgentKeyPinning=True AgentStepCostUsd=0.25 AgentStepTokens=1000
  [ASSUME] world inputs: Customer:PayoutRequested->Intake (fair)
  [ASSUME] delivery: reliable unordered mailbox; fresh inputs, no transport loss or duplication; ephemeral timers may be lost
  [ASSUME] scheduling: not used for safety
  [PROPERTY] PayoutSafety.NeverOverpay (invariant, bfs, exhaustive finite): PROVED
  [PROPERTY] PayoutSafety.PaidImpliesNonZero (invariant, bfs, exhaustive finite): PROVED
  Use `aorg verify --show-domains` for the explored value domains.
[COVER]  handlers=3/3 branches=2/2 decision_rows=2/2 vacuous_invariants=0 vacuous_temporals=0 keys=Intake:1,PayoutGate:1
[REDUCE] partial-order: steps of different `order_id` correlation keys that commute are not interleaved in every order
  [WARN] Bound: World inputs were limited to 2 per key for `input Customer: PayoutRequested -> Intake`; raise `max_world_inputs_per_key` to explore longer input sequences.
  [WARN] Coverage: unprotected irreversible operation: BankApi.pay
[OK]     Verification completed. (200ms)
```

The `[COVER]` line confirms that the search exercised the whole workflow rather than passing trivially:
- `handlers=3/3`: `Intake.PayoutRequested`, `PayoutGate.PayoutReviewed`, and `PayoutGate.ApprovePayout` all ran.
- `branches=2/2`: both the `AutoPay` and `NeedsFinance` branches were taken.
- `decision_rows=2/2`: both rows of `PayoutTier` matched at least once.
- `vacuous_invariants=0`: both invariants were evaluated on real reachable states.

The warning about `BankApi.pay` matters: these properties constrain actor state, not the committed payment. `on_hash order_id` correlates the response to the order but does not bind the amount. To check the full instruction, pair `for BankApi.pay(order_id, pending_usd)` with a [committed effect contract](/verification/model-checking#committed-effect-contracts).

### Removing the bounds

BFS proved the invariants for the amounts in `bounds`. `aorg prove` removes the bounds and proves them for every key and every amount:

```sh
aorg prove 05-approval-gate-pass.aorg
```

```aorg-output
[INDUCT] PayoutGate.PaidImpliesNonZero: PROVED (fuzz-validated fragment) Inductive: holds for all keys, all message payloads and all interleavings (2 handler(s)). Assumes inferred sender contract(s): Intake→PayoutReviewed.
[INDUCT] PayoutGate.NeverOverpay: PROVED (with lemmas) (fuzz-validated fragment) Not inductive as stated, but proven for all reachable states with 4 solver-checked auxiliary lemma(s). ...
    suggested lemmas (solver-checked):
      invariant NeverOverpay_Lemma1: forall self in PayoutGate: self.pending_usd >= 0
      invariant NeverOverpay_Lemma2: forall self in PayoutGate: self.pending_usd <= 2500
      ...
[NOTE]   Inferred sender contract: Intake emits PayoutReviewed only with `m.amount_usd > 0 && m.amount_usd <= 2500` (1 emit site(s); assumed by PayoutGate).
[OK]     2/2 obligation(s) proven unboundedly; 2 fuzz-validated; 0 property(ies) bounded-only
```

`PayoutGate` accepts `PayoutReviewed` only from `Intake`, so its proofs don't have to consider arbitrary amounts. The prover infers what `Intake` guarantees about every `PayoutReviewed` it emits (`Intake`'s `require` bounds the amount), checks that contract at the emit with the solver, and assumes it in `PayoutGate`. Remove the bound from `Intake`'s `require` and both invariants become `VIOLATED`, with a trace that starts at `Intake` and reaches `PayoutGate`. See [inferred sender contracts](/verification/unbounded-proofs#inferred-sender-contracts).

## 6. Durable Outbox (`AORG012`)

External irreversible tools cannot be called synchronously inside an actor turn before state commits, because a crash or retry could repeat the external side effect. Instead, irreversible calls must be emitted as post-commit outbox statements without binding a return value. `06-outbox-return-fail.aorg` breaks this rule by capturing `ref_id` from `BankRail.transfer`.

```aorg
actor PayoutActor[payout_id: Id] {
  state { paid: Bool = false }
  on m: PayoutRequested from Client {
    require !paid && m.amount_usd > 0
    // Bug: binding the return value of an irreversible tool pre-commit
    let ref_id = call BankRail.transfer(payout_id, m.amount_usd)
    paid = true
    emit PayoutDone(payout_id, ref_id) -> External
  }
}
```

```sh
aorg verify 06-outbox-return-fail.aorg
```

```aorg-output
[PARSE]  OutboxViolationDemo v1.0.0 | contract=645d25d96104 | law=ccb06a5fa4ba
  [ERROR] AORG012: Actor 'PayoutActor' binds return value 'ref_id' from irreversible tool 'BankRail.transfer'. Irreversible calls must run in the post-commit durable Outbox without pre-commit return reads.
FAIL: Static analysis errors detected.
```

Calling `BankRail.transfer(payout_id, m.amount_usd)` as a standalone statement (without `let ref_id = ...`) moves it into the durable outbox and resolves `AORG012`.

## 7. Sender Contracts and Bug Labels (`aorg prove`)

`07-sender-contracts.aorg` sends the same refund message to two receivers. Both promise never to record more than $500, and both senders enforce that limit, in different ways:

```aorg
actor Intake[order_id: Id] {
  state { seen = false }
  on r: RefundRequested from Customer {
    require !seen && r.amount_usd > 0 && r.amount_usd <= 500
    seen = true
    emit RefundApproved(order_id, r.amount_usd) -> CheckedRefunds
  }
}

actor CreditDesk[order_id: Id] {
  state { credit_usd = 500 }
  on r: RefundRequested from Customer {
    require r.amount_usd > 0 && r.amount_usd <= credit_usd
    credit_usd = credit_usd - r.amount_usd
    emit RefundApproved(order_id, r.amount_usd) -> CreditRefunds
  }
}

actor CheckedRefunds[order_id: Id] {
  state { last_usd = 0 }
  on m: RefundApproved from Intake { last_usd = m.amount_usd }
}

actor CreditRefunds[order_id: Id] {
  state { last_usd = 0 }
  on m: RefundApproved from CreditDesk { last_usd = m.amount_usd }
}

verify RefundLimits {
  bounds { Id: {"ORD-1"} amount_usd: {100, 500} max_mailboxes: 2 }
  input Customer: RefundRequested -> Intake
  input Customer: RefundRequested -> CreditDesk

  for CheckedRefunds {
    invariant CheckedWithinLimit: last_usd >= 0 && last_usd <= 500
  }
  for CreditRefunds {
    invariant CreditWithinLimit: last_usd >= 0 && last_usd <= 500
  }
}
```

`aorg verify 07-sender-contracts.aorg` proves both invariants in the bounded scope. `aorg prove` removes the bounds:

```sh
aorg prove 07-sender-contracts.aorg
```

```aorg-output
[INDUCT] CheckedRefunds.CheckedWithinLimit: PROVED (fuzz-validated fragment) Inductive: holds for all keys, all message payloads and all interleavings (1 handler(s)). Assumes inferred sender contract(s): Intake→RefundApproved.
[INDUCT] CreditRefunds.CreditWithinLimit: LOCALLY REACHABLE Locally reachable: CreditRefunds's own turns reach the violation in 1 step(s), but the trace is not reproduced end-to-end. No trace from world inputs makes CreditDesk emit RefundApproved{order_id: "value0", amount_usd: 629} within 3 step(s) per producer. If CreditDesk must never send it, guard its `emit RefundApproved` so every payload satisfies `amount_usd <= 500`, or declare an invariant of CreditDesk that implies it; the inferred sender contract then rules this trace out. Treat it as a counterexample to induction until a sender trace exists.
    reachable trace from the initial state:
      step 1: on m: RefundApproved from CreditDesk
        message: order_id="value0", m.order_id="value0", m.amount_usd=629
        state  : last_usd=629
[NOTE]   Inferred sender contract: CreditDesk emits RefundApproved only with `m.amount_usd > 0` (1 emit site(s); assumed by CreditRefunds).
[NOTE]   Inferred sender contract: Intake emits RefundApproved only with `m.amount_usd > 0 && m.amount_usd <= 500` (1 emit site(s); assumed by CheckedRefunds).
FAIL: 1/2 obligation(s) proven unboundedly; 1 fuzz-validated; 0 property(ies) bounded-only
```

- **`CheckedRefunds` is proved.** Its only sender is the actor `Intake`. The prover infers that `Intake` emits `RefundApproved` only with `0 < amount_usd <= 500`, checks that at the emit, and assumes it in `CheckedRefunds`.
- **`CreditRefunds` is `LOCALLY REACHABLE`, not `VIOLATED`.** From the emit alone, the prover can only infer `amount_usd > 0`, because the limit lives in `CreditDesk`'s state. A $629 refund would break the invariant locally, but no run from world inputs makes `CreditDesk` send it, so this is not reported as a real bug. The detail suggests the sender bound that would rule it out.

To fix it, state the sender's limit as an invariant. The prover proves it for `CreditDesk` and then uses it to infer the bound on every refund `CreditDesk` emits:

```aorg
invariant CreditStaysWithinLimit: forall d in CreditDesk: d.credit_usd >= 0 && d.credit_usd <= 500
```

```aorg-output
[INDUCT] CreditDesk.CreditStaysWithinLimit: PROVED (fuzz-validated fragment) ...
[INDUCT] CheckedRefunds.CheckedWithinLimit: PROVED (fuzz-validated fragment) ... Assumes inferred sender contract(s): Intake→RefundApproved.
[INDUCT] CreditRefunds.CreditWithinLimit: PROVED (fuzz-validated fragment) ... Assumes inferred sender contract(s): CreditDesk→RefundApproved.
[NOTE]   Inferred sender contract (using the sender's invariants): CreditDesk emits RefundApproved only with `m.amount_usd > 0 && m.amount_usd <= 500` (1 emit site(s); assumed by CreditRefunds).
[OK]     3/3 obligation(s) proven unboundedly; 3 fuzz-validated; 0 property(ies) bounded-only
```

Adding `&& r.amount_usd <= 500` to `CreditDesk`'s `require` works too. If a receiver also accepted the message from an agent or an external sender, no contract would be assumed. Their payloads are unconstrained, and both `aorg verify` and `aorg prove` would report the violation as a real bug.

## 8. Domain Blind Spot (`--refine-domains`)

A bounded `PASS` only covers the values BFS tries. The verifier derives those values from the literals each field is compared with. That is exact for one value compared with constants, but not when values accumulate in state. In `08-domain-blind-spot.aorg`, every top-up earns a $10 bonus and every withdrawal costs a $2 fee, but the withdrawal guard forgets the fee.

```aorg
// Every top-up earns a $10 bonus; every withdrawal costs a $2 fee.
// Bug: the withdrawal guard checks the amount but forgets the fee.
actor Card[card_id: Id] {
  state {
    balance = 0
  }
  on t: TopUp from Customer {
    require t.amount >= 50 && t.amount <= 1000
    balance = balance + t.amount + 10
  }
  on w: Withdraw from Customer {
    require w.amount >= 20 && w.amount <= balance
    balance = balance - w.amount - 2
  }
}
```

Plain `aorg verify` passes. The derived amounts sit around `0`, `20`, `50` and `1000`, so no tried withdrawal equals a top-up plus its bonus (for example `50 + 10`). The `[WARN]` line flags the accumulation:

```sh
aorg verify 08-domain-blind-spot.aorg
```

```aorg-output
[PARSE]  PrepaidCard v1.0.0 | contract=3e8b2da3e035 | law=59f478de7b85
[STATIC] PASS (0 warning(s))
[MODEL]  CardSafety: PASS (states=33402, transitions=190414, 1051ms)
  [PROPERTY] CardSafety.NeverOverdrawn (invariant, bfs, exhaustive finite): PROVED
[COVER]  handlers=2/2 branches=0/0 decision_rows=0/0 vacuous_invariants=0 vacuous_temporals=0 keys=Card:1
  [WARN] Domain for 'msg:Withdraw.amount' flows through arithmetic (accumulation `balance = balance + t.amount + 10`; accumulation `balance = balance - w.amount - 2`); its boundary representatives are approximate. Candidate values: `Withdraw.amount: {10, 15, 25, 30}` in `bounds`, or run `aorg verify --refine-domains` to search the exact boundaries with SMT.
[OK]     Verification completed. (1098ms)
```

`--refine-domains` asks an SMT solver for values that put each comparison exactly on its boundary after earlier turns, adds them to the domains and checks again. Withdrawing the whole balance after a top-up (`160` after a `150` top-up) is such a boundary, and the fee then overdraws the card:

```sh
aorg verify 08-domain-blind-spot.aorg --refine-domains
```

```aorg-output
[MODEL]  CardSafety: PASS (states=33402, transitions=190414, 1062ms)
...
[REFINE] harvested 17 value(s) with z3 5.5.0 via Python z3-solver (30 SMT queries, depth 2)
[REFINE] CardSafety: added TopUp.amount={641, 999, 150, 280} Withdraw.amount={1073741823, 651, 160, 289}
  [REFINE] TopUp.amount=641: witness trace for Card.NeverOverdrawn
  [REFINE] TopUp.amount=999: next to the boundary of `t.amount <= 1000` (Card on t: TopUp from Customer, turn 1)
  [REFINE] TopUp.amount=150: boundary of `w.amount <= balance` (Card on w: Withdraw from Customer, turn 2)
  [REFINE] TopUp.amount=280: next to the boundary of `w.amount <= balance` (Card on w: Withdraw from Customer, turn 2)
  [REFINE] Withdraw.amount=1073741823: counterexample to induction for Card.NeverOverdrawn
  [REFINE] Withdraw.amount=651: witness trace for Card.NeverOverdrawn
  [REFINE] Withdraw.amount=160: boundary of `w.amount <= balance` (Card on w: Withdraw from Customer, turn 2)
  [REFINE] Withdraw.amount=289: next to the boundary of `w.amount <= balance` (Card on w: Withdraw from Customer, turn 2)
[MODEL]  CardSafety (refined domains): FAIL (states=36617, transitions=126405, 389ms)
  [DOMAIN] CardSafety: refined domains change the verdict PASS -> VIOLATION (NeverOverdrawn); the derived domains missed it. Added TopUp.amount={641, 999, 150, 280} Withdraw.amount={1073741823, 651, 160, 289}.
VIOLATION: [SafetyInvariant] NeverOverdrawn
  Card[C1] violates self.balance >= 0  [self.balance=-2]  (08-domain-blind-spot.aorg:30)
  Step 1: [World:Customer] emit TopUp(card_id=C1, amount=150) -> Card  (08-domain-blind-spot.aorg:26)
      + mailbox = Customer -> Card: TopUp(card_id="C1", amount=150)
  Step 2: [World:Customer] emit Withdraw(card_id=C1, amount=160) -> Card  (08-domain-blind-spot.aorg:27)
      + mailbox = Customer -> Card: Withdraw(card_id="C1", amount=160)
  Step 3: [Card[C1]] on TopUp from Customer  (08-domain-blind-spot.aorg:12)
      ✓ require t.amount >= 50 && t.amount <= 1000  [t.amount=150]  (08-domain-blind-spot.aorg:13)
      ~ Card[C1].balance: 0 -> 160
      - mailbox = Customer -> Card: TopUp(card_id="C1", amount=150)
  Step 4: [Card[C1]] on Withdraw from Customer  (08-domain-blind-spot.aorg:16)
      ✓ require w.amount >= 20 && w.amount <= balance  [w.amount=160, balance=160]  (08-domain-blind-spot.aorg:17)
      ~ Card[C1].balance: 160 -> -2
      - mailbox = Customer -> Card: Withdraw(card_id="C1", amount=160)
```

The `[DOMAIN]` line reports that the refined domains changed the verdict, so the run exits with code 1. Requiring `w.amount + 2 <= balance` fixes the bug. Refinement needs an SMT solver (`z3`, `cvc5`, or Python `z3-solver`; see [Refining domains with the prover](/verification/model-checking#refining-domains-with-the-prover)).

## 10. Cross-Actor Invariant per Order (`aorg prove`)

Business rules often span two actors that share a correlation key. In `10-cross-actor-invariant.aorg`, `OrderDesk` approves an order once and sends `ApprovePayout` to `PayoutDesk` for the same `order_id`. The rule: an approved order gets exactly one payout, either still in flight or done, and an unapproved order gets none.

```aorg
org PayoutFlow version "1.0.0"

msg PlaceOrder(order_id: Id, amount_usd: Int)
msg ApprovePayout(order_id: Id, amount_usd: Int)

actor OrderDesk[order_id: Id] {
  state { approved: Bool = false }
  on o: PlaceOrder from Client {
    require !approved && o.amount_usd > 0
    approved = true
    emit ApprovePayout(order_id, o.amount_usd) -> PayoutDesk
  }
}

actor PayoutDesk[order_id: Id] {
  state { payouts: Int = 0 }
  on a: ApprovePayout from OrderDesk {
    payouts = payouts + 1
  }
}

verify PayoutSafety {
  bounds { Id: {"O1", "O2"} amount_usd: {40} }
  input Client: PlaceOrder -> OrderDesk
  // For every order: an approved order has exactly one payout, in flight or done; an unapproved one has none.
  invariant OnePayoutPerApprovedOrder: forall o in OrderDesk, p in PayoutDesk same key:
    (o.approved implies in_flight(ApprovePayout) + p.payouts == 1)
    && (!o.approved implies in_flight(ApprovePayout) + p.payouts == 0)
}
```

`forall o in OrderDesk, p in PayoutDesk same key` binds both actors' instances for the same order. `in_flight(ApprovePayout)` counts the `ApprovePayout` messages between them that have not been delivered yet.

```sh
aorg prove 10-cross-actor-invariant.aorg
```

```aorg-output
[PROVE]  PayoutFlow — unbounded proofs (solver: z3 (/usr/local/bin/z3))
  [ASSUME] Per-actor induction over all keys, typed payloads and interleavings; judge answers are present, extern results respect ensures.
  Solver timeout=30000ms; counterexample search depth=3 (not a proof bound).
[KEYREL] PayoutSafety.OnePayoutPerApprovedOrder: PROVED (outside the fuzz-validated fragment; does not count toward strict_formal) Inductive for every key: holds for fresh keys and 2 handler(s) of OrderDesk, PayoutDesk preserve it for all payloads, interleavings and pending-message counts. Ghost in-flight state: in_flight(ApprovePayout).
  Declarations: PayoutSafety.OnePayoutPerApprovedOrder
  Translation validation: agrees 41 kernel turn(s) (18 committed, 23 rolled back, 3 solver-generated), branches 2/2, 0 mismatch(es), seed 5782719369103945375
[NOTE]   Inferred sender contract: OrderDesk emits ApprovePayout only with `m.amount_usd >= 1` (1 emit site(s); assumed by PayoutDesk).
[MATRIX]   Assurance by declared property:
  unbounded (not counted) PayoutSafety.OnePayoutPerApprovedOrder
                          ↳ same-key relations have no bounded evidence and hold under reliable logical delivery. Fix: Same-key relations never count toward strict_formal; they hold under their stated delivery assumptions.
[OK]     1/1 obligation(s) proven unboundedly; 0 fuzz-validated; 0 property(ies) bounded-only (88 solver queries, 216ms).
```

The proof covers every order, every amount and every interleaving, not just the two orders and one amount in `bounds`. Before same-key relations, the closest claim was the single-actor `forall p in PayoutDesk: p.payouts <= 1`: BFS passes it within the bounds, but per-actor induction cannot prove it because it sees only `PayoutDesk` and treats `ApprovePayout` as arbitrary input. Relations are induction-only, so `aorg verify` needs `--backend induction` for this file (it runs BFS on the rest of the block, then the proof). See [Same-key relations](/verification/unbounded-proofs#same-key-relations) for the supported fragment.

## Related Docs

- [Overview & Verification Layers](/verification)
- [Bounded Model Checking & Testing](/verification/model-checking)
- [Unbounded Proofs (`aorg prove`)](/verification/unbounded-proofs)
