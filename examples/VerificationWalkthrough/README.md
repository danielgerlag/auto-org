# Verification Walkthrough

`.aorg` specs covering static firewall checks, SMT decision completeness, BFS counterexamples, exhaustive finite proofs, coverage metrics, and an unbounded cross-actor proof.

Run the commands below from `examples/VerificationWalkthrough/`, or load any file into Mission Control under **Deploy -> Verify candidate**.

## Summary

| Step | Spec | Checks | Result | States | Transitions | Coverage |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | `01-static-firewall-fail.aorg` | Policy firewall (`AORG001`) | **FAIL** | n/a | n/a | Stopped at `[STATIC]` |
| 2 | `02-decision-smt-pass.aorg` | Decision-table completeness | **PASS** | n/a | n/a | `[SMT]` proved (no `verify` block) |
| 3 | `03-invariant-fail.aorg` | BFS invariant counterexample | **FAIL** | 21 | 30 | `handlers=1/1` |
| 4 | `04-invariant-pass.aorg` | Exhaustive finite BFS proof | **PASS** | 8,600 | 22,290 | `handlers=2/2` |
| 5 | `05-approval-gate-pass.aorg` | Approval gate and coverage | **PASS** | 304 | 559 | `handlers=3/3 branches=2/2 decision_rows=2/2` |
| 6 | `06-outbox-return-fail.aorg` | Durable outbox (`AORG012`) | **FAIL** | n/a | n/a | Stopped at `[STATIC]` |
| 10 | `10-cross-actor-invariant.aorg` | Same-key cross-actor invariant (`aorg prove`) | **PROVED** | unbounded | unbounded | `[KEYREL]` for every order |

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
  Translation validation: agrees 51 kernel turn(s) (27 committed, 24 rolled back, 3 solver-generated), branches 2/2, 0 mismatch(es), seed 5782719369103945375
[MATRIX]   Assurance by declared property:
  unbounded (not counted) PayoutSafety.OnePayoutPerApprovedOrder
                          ↳ same-key relations have no bounded evidence and hold under reliable logical delivery. Fix: Same-key relations never count toward strict_formal; they hold under their stated delivery assumptions.
[OK]     1/1 obligation(s) proven unboundedly; 0 fuzz-validated; 0 property(ies) bounded-only (90 solver queries, 280ms).
```

The single-actor `forall p in PayoutDesk: p.payouts <= 1` passes BFS within its bounds but is not provable per actor, because `PayoutDesk` alone could receive any number of `ApprovePayout` messages. Use `aorg verify 10-cross-actor-invariant.aorg --backend induction` to run BFS and the proof together.
