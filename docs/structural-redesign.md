---
title: Structural Redesign
description: Approval-gated structural changes (routes, delegates, reviewers, escalations) proposed from measured performance with aorg redesign.
---

# Structural redesign (`aorg redesign`)

`aorg learn` tunes numbers inside proven `tunable(...)` intervals. `aorg redesign` goes one step further: it proposes
**structural** changes — which route a decision row takes, which actor a message is delegated to, which role reviews a task,
who an escalation goes to — from the org's recorded history, and only promotes one after a human signs off on the exact change.

Nothing is generated freely. A human-authored **redesign space** opens specific sites, and every replacement is taken from the
original spec: an existing decision result, a declared actor or a declared role.

## The workflow

```bash
aorg redesign propose org.aorg --space redesign-space.json --trace flight.jsonl --labels eval.jsonl -o proposal.json
aorg redesign show proposal.json
aorg keygen -o keys/finance                         # once, held by the approver
aorg redesign approve proposal.json --key keys/finance.key.pem --approver dana@example.com --role FinanceController -o approval.json
aorg redesign promote org.aorg --proposal proposal.json --approval approval.json --trust FinanceController=keys/finance.pub.pem
```

`propose` searches every combination the space permits (bounded by `maxCandidates`) and keeps the best candidate that passes
every gate, in this order:

1. **Exact structural edit.** The candidate is produced by editing the original source at the slot's span, re-parsed, and must
   have exactly the IR of the baseline plus the permitted change. The **protected surface** — contract, messages, roles, approvals,
   policies, memory, `verify` blocks, assurance and `learn` blocks — must hash identically.
2. **Conclusive replay.** The same [counterfactual engine](/observability#counterfactual-replay-in-mission-control-what-if) used in Mission Control replays the history:
   external inputs are re-delivered, internal routing follows the candidate, and human responses are reused only for matching
   requests (including role, actor key, content and approval binding). If the candidate would need an effect result or a human answer
   that was never recorded, the candidate is **inconclusive** and rejected. Runtime law monitors still apply during replay.
   Use the complete recorded history, including actor deliveries and role responses, not just external requests. Malformed or
   truncated traces (more than 50,000 turns) are rejected.
3. **Measured improvement.** The candidate's score against the **frozen objective** (labels pinned by hash; the `learn` block's
   `evaluator: frozen(...)` when declared) must exceed the baseline by more than `minImprovement`, and by default no previously
   correct label may regress. A frozen `learn` evaluator scores the last decision per correlation, falling back to the first
   external output if there was no decision. Without a `learn` evaluator, explicit `--labels` score the last external output,
   falling back to the last decision. Outputs use `status` if present, otherwise the message type.
4. **Adversarial verification.** The candidate is checked against the *baseline's* `verify` blocks with `ProofCertifier`
   (decision proofs, exhaustive bounded model checking, vacuity) and must prove everything the baseline proves at the same tier,
   then pass spec mutation testing with a score no lower than the baseline's. These are bounded results: exhaustive only within
   each `verify` block's declared bounds.

The baseline itself must verify, replay conclusively and complete mutation testing, or nothing is proposed. Exit code `2` means
the search ran but no candidate passed every gate.

## Redesign space

```json
{
  "schema": "autoorg.redesign.space/v1",
  "approvalRole": "FinanceController",
  "minImprovement": 0.0,
  "allowRegressions": false,
  "maxCandidates": 64,
  "slots": [
    { "id": "chargeback-route", "kind": "route", "decision": "RefundRoute", "row": 3, "alternatives": ["Specialist"] },
    { "id": "specialist-delegate", "kind": "delegate", "actor": "IntakeActor", "handler": "RefundRequested",
      "message": "RefundCase", "occurrence": 2, "alternatives": ["ManagerActor"] },
    { "id": "large-refund-reviewer", "kind": "reviewer", "actor": "ManagerActor", "handler": "RefundCase",
      "task": "ApproveLargeRefund", "alternatives": ["SupportManager"] },
    { "id": "specialist-escalation", "kind": "escalation", "actor": "SpecialistActor", "handler": "RefundCase",
      "alternatives": ["SupportManager"] }
  ]
}
```

| Kind | Site | Alternatives must be |
| :--- | :--- | :--- |
| `route` | `decision` + 1-based `row` | a result another row of the same decision already returns (tunable results are left to `aorg learn`) |
| `delegate` | `emit <message> -> Actor` in `actor`'s `on <handler>` | a declared actor with a handler for that message from the sender |
| `reviewer` | `assign <task>(...) -> Role` in `actor`'s `on <handler>` | a declared role; the task's response handler's `from` is updated with it |
| `escalation` | `escalate Role` in `actor`'s `on <handler>` | a declared role |

Use `occurrence` (1-based, source order) when a handler contains several matching statements. Ambiguous or unknown sites,
sites in imported libraries, and alternatives outside the existing structure are errors.

## Approval and promotion

A proposal pins the SHA-256 of the spec, space, trace, objective and bindings, plus the resolved baseline and candidate IR, and carries the full candidate source. Its
canonical digest is what the approver signs: `approve` produces a DSSE envelope (ECDSA P-256, the same signing used for proof
certificates) naming the approver, the role, the proposal, candidate and baseline digests, and an expiry (default 72h, at most 30 days).

`promote` fails closed unless:

- the approval verifies against a key passed with `--trust <Role>=<pub.pem>` for the space's `approvalRole` — keys never come
  from the proposal or the space;
- the approval is unexpired, not future-dated, and the approver is not the proposer;
- the spec still has the approved baseline digest (otherwise the proposal is **stale**);
- a fresh search over the pinned inputs reproduces the identical proposal digest (tampered proposals, traces, objectives or
  spaces are rejected).

Use fresh output paths for proposals and approvals. Keep the role's private key with the approver and supply the trusted public
key independently of the proposed change. Identity strings are labels, not authentication; the key is what authorizes promotion.
The CLI never requests or grants its own approval.

Promotion writes the candidate atomically (in place by default, or to a new file with `--out`) and re-checks the written digest.
Relative imports must still resolve to the same IR at the destination. Promotion never deploys:
rebuild and roll out the promoted spec through your normal release process.

See [`examples/RefundDeskRedesign`](https://github.com/danielgerlag/auto-org/tree/main/examples/RefundDeskRedesign) for a
runnable end-to-end example.
