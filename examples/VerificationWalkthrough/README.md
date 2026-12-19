# Verification Walkthrough

Small `.aorg` specs covering static firewall checks, SMT decision completeness, BFS counterexamples, exhaustive finite proofs, coverage metrics, unbounded proofs with inferred sender contracts, prover-refined value domains, and an unbounded cross-actor proof.

Run the commands below from `examples/VerificationWalkthrough/`, or load any file into Mission Control under **Deploy -> Verify candidate**.

## Summary

| Step | Spec | Checks | Result | States | Transitions | Coverage |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | `01-static-firewall-fail.aorg` | Policy firewall (`AORG001`) | **FAIL** | n/a | n/a | Stopped at `[STATIC]` |
| 2 | `02-decision-smt-pass.aorg` | Decision-table completeness | **PASS** | n/a | n/a | `[SMT]` proved (no `verify` block) |
| 3 | `03-invariant-fail.aorg` | BFS invariant counterexample | **FAIL** | 21 | 30 | `handlers=1/1` |
| 4 | `04-invariant-pass.aorg` | Exhaustive finite BFS proof | **PASS** | 27,149 | 89,154 | `handlers=2/2` |
| 5 | `05-approval-gate-pass.aorg` | Approval gate and coverage | **PASS** | 255 | 638 | `handlers=3/3 branches=2/2 decision_rows=2/2` |
| 6 | `06-outbox-return-fail.aorg` | Durable outbox (`AORG012`) | **FAIL** | n/a | n/a | Stopped at `[STATIC]` |
| 7 | `07-sender-contracts.aorg` | Inferred sender contracts and bug labels (`aorg prove`) | **PASS** (`verify`) | 9,220 | 28,462 | `aorg prove`: 1 proved, 1 `LOCALLY REACHABLE` |
| 8 | `08-domain-blind-spot.aorg` | Accumulation the derived domains miss | **PASS**; **FAIL** with `--refine-domains` | 33,402; 36,617 refined | 190,414; 126,405 refined | `handlers=2/2` |
| 10 | `10-cross-actor-invariant.aorg` | Same-key cross-actor invariant (`aorg prove`) | **PROVED** | unbounded | unbounded | `[KEYREL]` for every order |

## Unbounded proofs (steps 5 and 7)

`aorg prove 05-approval-gate-pass.aorg` proves both invariants of step 5 for every amount and key: it infers that `Intake` only emits `PayoutReviewed` with `0 < amount_usd <= 2500` and assumes that sender contract in `PayoutGate`.

`aorg prove 07-sender-contracts.aorg` proves `CheckedRefunds.CheckedWithinLimit` from `Intake`'s inferred contract (`0 < amount_usd <= 500`). It reports `CreditRefunds.CreditWithinLimit` as `LOCALLY REACHABLE` with the suggested bound, because `CreditDesk` keeps its limit in state. Declaring `invariant CreditStaysWithinLimit: always forall d in CreditDesk: d.credit_usd >= 0 && d.credit_usd <= 500` proves it too.

## Domain blind spot (step 8)

`08-domain-blind-spot.aorg` is a prepaid card whose withdrawal guard forgets a $2 fee. Plain verification passes because the derived amounts never equal a top-up plus its $10 bonus. With an SMT solver available (`z3`, `cvc5`, or Python `z3-solver`), refinement finds the overdraft:

```sh
aorg verify 08-domain-blind-spot.aorg                   # [OK] (exit 0)
aorg verify 08-domain-blind-spot.aorg --refine-domains  # exit 1
```

```aorg-output
[MODEL]  CardSafety (refined domains): FAIL (states=36617, transitions=126405, 389ms)
  [DOMAIN] CardSafety: refined domains change the verdict PASS -> VIOLATION (NeverOverdrawn); the derived domains missed it. Added TopUp.amount={641, 999, 150, 280} Withdraw.amount={1073741823, 651, 160, 289}.
VIOLATION: [SafetyInvariant] NeverOverdrawn
  Card[C1] violates c.balance >= 0  [c.balance=-2]  (08-domain-blind-spot.aorg:28)
```

See [`docs/verification-walkthrough.md`](../../docs/verification-walkthrough.md) (or `/verification-walkthrough` in the docs site) for the full walkthrough with `.aorg` snippets and `aorg verify` outputs.

## 10. Cross-actor invariant per order

`OrderDesk` and `PayoutDesk` are both keyed by `order_id`. The claim spans both actors and the messages between them, for every order:

```aorg
invariant OnePayoutPerApprovedOrder: always forall o in OrderDesk, p in PayoutDesk same key:
  (o.approved implies in_flight(ApprovePayout) + p.payouts == 1)
  && (!o.approved implies in_flight(ApprovePayout) + p.payouts == 0)
```

```sh
aorg prove 10-cross-actor-invariant.aorg
```

```text
[KEYREL] PayoutSafety.OnePayoutPerApprovedOrder: PROVED (outside the fuzz-validated fragment; does not count toward strict_formal) Inductive for every key: holds for fresh keys and 2 handler(s) of OrderDesk, PayoutDesk preserve it for all payloads, interleavings and pending-message counts. Ghost in-flight state: in_flight(ApprovePayout).
  Declarations: PayoutSafety.OnePayoutPerApprovedOrder
  Translation validation: agrees 41 kernel turn(s) (18 committed, 23 rolled back, 3 solver-generated), branches 2/2, 0 mismatch(es), seed 5782719369103945375
[NOTE]   Inferred sender contract: OrderDesk emits ApprovePayout only with `m.amount_usd >= 1` (1 emit site(s); assumed by PayoutDesk).
[MATRIX]   Assurance by declared property:
  unbounded (not counted) PayoutSafety.OnePayoutPerApprovedOrder
                          ↳ same-key relations have no bounded evidence and hold under reliable logical delivery. Fix: Same-key relations never count toward strict_formal; they hold under their stated delivery assumptions.
[OK]     1/1 obligation(s) proven unboundedly; 0 fuzz-validated; 0 property(ies) bounded-only (88 solver queries, 216ms).
```

The single-actor `forall p in PayoutDesk: p.payouts <= 1` passes BFS within its bounds but is not provable per actor, because `PayoutDesk` alone could receive any number of `ApprovePayout` messages. Use `aorg verify 10-cross-actor-invariant.aorg --backend induction` to run BFS and the proof together.
