# Verification Walkthrough

Six `.aorg` specs covering static firewall checks, SMT decision completeness, BFS counterexamples, exhaustive finite proofs, and coverage metrics.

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

`aorg prove 05-approval-gate-pass.aorg` proves both invariants of step 5 for every amount and key: it infers that `Intake` only emits `PayoutReviewed` with `0 < amount_usd <= 2500` and assumes that sender contract in `PayoutGate`.

See [`docs/verification-walkthrough.md`](../../docs/verification-walkthrough.md) (or `/verification-walkthrough` in the docs site) for the full walkthrough with `.aorg` snippets and `aorg verify` outputs.
