# Refund playground

The spec behind the interactive playground on the [docs home page](https://danielgerlag.github.io/auto-org/#try-it).

`RefundAgent` is an AI agent that reads a customer's message and proposes a refund. It can be wrong or prompt-injected, so it cannot call `PaymentsApi`; the deterministic `RefundGate` actor pays refunds up to $1,000 and sends larger ones to `FinanceLead` for approval. `LargeRefundApprovedByFinance` states the guarantee: a refund over $1,000 is never issued without FinanceLead's approval.

| File | Purpose |
| --- | --- |
| `refund-desk.aorg` | The passing spec. |
| `playground.json` | Playground scenario: customer requests, the outcomes to look for, and the rule edits a visitor can apply. |
| `playground.trace.json` | Generated. Verdicts, counterexamples and runtime replay logs for each edit and request. |

## Try the edits yourself

```sh
aorg verify examples/RefundPlayground/refund-desk.aorg   # [OK]: the guarantee holds
```

Then change `if p.amount_usd <= 1000 {` to `if p.amount_usd <= 10000 {` in a copy and verify it again. The checker finds a $1,001 proposal that would take the automatic path without approval. `aorg verify <copy.aorg> --emit-test <dir>` writes that counterexample as a replay scenario. Run `aorg replay <dir>/RefundDesk_RefundSafety.replay.json` to reproduce it with a scripted agent. The runtime's invariant guard rolls the turn back **before** the payment instruction can leave the outbox.

## How the playground trace is made

The browser does not run the verifier. `python scripts/build_verification_playground.py` applies each edit from `playground.json` to `refund-desk.aorg` in a temporary directory and records:

- `aorg verify --trace-json --show-domains --emit-test` for the original rule and each edit, plus `aorg replay` of every counterexample;
- for each request, which path the actor takes for the scripted proposal. It substitutes a probe invariant (for example `!(pending_usd == 10000)`) for the actor invariant, records the checker's shortest trace to that state, and replays it on the runtime. The customer text illustrates why an agent might make that proposal; no model reads it. A probe fires on the proposed state, not an actual payout.

The generator fails unless the original passes and every edit violates `LargeRefundApprovedByFinance`. CI runs `python scripts/build_verification_playground.py --check` and fails when the committed trace differs from what the current CLI produces. Regenerate it after changing the spec, the scenario or the verifier:

```sh
dotnet build src/core/AutoOrg.Cli/AutoOrg.Cli.csproj -c Release
python scripts/build_verification_playground.py
```

Only the passing spec is committed, so the repository-wide example checks treat it as a normal positive example.
