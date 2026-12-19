# RefundDeskRedesign

An offline, CLI-only example of [`aorg redesign`](../../docs/structural-redesign.md): the org proposes a **structural** change
from its own recorded history, the change is verified against unchanged law, and a human `FinanceController` must sign the
exact change before it is written.

- `refund-desk.aorg` — intake routes refunds to an auto-refund actor, a specialist queue, or a manager who needs a
  `FinanceController` approval. `RefundLaw` protects two guarantees: auto refunds stay at or below $1,000, and large refunds are
  only paid with `FinanceController` approval.
- `history/flight.jsonl` — six recorded refund requests (one with a recorded `FinanceController` approval).
- `eval/outcome-labels.jsonl` — the frozen objective: chargebacks should get specialist review; damaged goods, including a
  $1,200 one, should be refunded.
- `redesign-space.json` — the only changes the search may consider: two decision routes, a delegate, a reviewer and an escalation.

## Run it

From the repository root (or with an installed `aorg`):

```bash
cd examples/RefundDeskRedesign
aorg redesign propose refund-desk.aorg --space redesign-space.json \
  --trace history/flight.jsonl --labels eval/outcome-labels.jsonl -o out/proposal.json
```

The search evaluates 31 candidates and proposes one change, raising the objective from 50% to 83%:

```text
chargeback-route (route) decision RefundRoute row 3 [line 22]: "Auto" -> "Specialist"
```

Other candidates are rejected with a reason, for example:

- `large-refund-route: "Manager" -> "Auto"` would score higher (the $1,200 damaged refund becomes instant), but replay trips
  the `AutoRefundsStaySmall` law — the objective never overrides protected guarantees.
- `large-refund-reviewer: FinanceController -> SupportManager` is **inconclusive**: history only records `FinanceController`'s
  answer, so what a `SupportManager` would have decided is unknown.
- `specialist-delegate` requires an unrecorded approval and is inconclusive. Changing only `specialist-escalation` does not improve the objective.

Approve and promote (keys are generated locally; nothing is deployed):

```bash
aorg keygen -o out/finance
aorg redesign show out/proposal.json
aorg redesign approve out/proposal.json --key out/finance.key.pem \
  --approver dana@example.com --role FinanceController -o out/approval.json
aorg redesign promote refund-desk.aorg --proposal out/proposal.json --approval out/approval.json \
  --trust FinanceController=out/finance.pub.pem --out out/refund-desk.promoted.aorg
aorg diff refund-desk.aorg out/refund-desk.promoted.aorg --impact --trace history/flight.jsonl
```

The diff checks the original guarantees and separately reports **2 of 6 requests changed**. To inspect them, run
`aorg viz refund-desk.aorg --mock-tools --port 5180`, open [Mission Control → What if](http://127.0.0.1:5180/mission/#whatif),
upload `history/flight.jsonl`, select `R-102`, and paste the promoted source in **Edit the law**. The proposed rule routes
the chargeback to `SpecialistReview` instead of `Refunded`. This is replay evidence, not a new proof.

Try the negative paths: approve as `--approver aorg-redesign` (the proposer), trust a different key, edit `refund-desk.aorg`
or `history/flight.jsonl` after approving, or wait for the approval to expire — `promote` refuses each one.
