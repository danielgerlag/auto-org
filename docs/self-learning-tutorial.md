---
title: Self-Learning Loop Tutorial
description: Build, verify, curate, optimize, shadow-test, and promote a self-tuning fraud triage organization with zero cloud credentials.
---

# Tutorial: the bounded self-learning loop

Run `examples/SelfTuningFraudDesk/` to tune a fraud triage threshold and curate its playbook while keeping the $5,000 approval rule fixed. The demo runs offline on .NET 10 (MAF) or Python 3.12 (LangGraph) without cloud credentials.

Run the commands from the repository root with `aorg` on your `PATH`. Use a fresh checkout of the example for the output shown below. The runners write local data and the promotion step changes `bindings/aorg.dev.toml`.

In this walkthrough, you will:

1. Verify a `.aorg` spec with a hard regulatory invariant and a continuous `tunable(default, min..max)` threshold.
2. Run baseline traffic to record `flight.jsonl` and stage analyst playbook updates into quarantine.
3. Inspect and curate quarantined proposals using `aorg curate` (and see how in-spec `curate` works).
4. Run `aorg learn` to improve accuracy on six frozen labels from `4/6` to `6/6` without an LLM call.
5. Use `aorg shadow-report` to see which decisions change without settling any extra charges.
6. Promote the candidate after `RiskLead` approval and rerun the demo with the new threshold.

---

## Step 1: inspect and verify `fraud-desk.aorg`

Open `examples/SelfTuningFraudDesk/fraud-desk.aorg`. Two constructs separate fixed law from safe adaptation:

```aorg
// Charges over $5,000 require review regardless of the risk threshold.
decision FraudRoute(amount_usd: Int, risk_score: Float) -> Str first {
  amount_usd > 5000 => "HumanReview"
  risk_score >= tunable(0.85, 0.45..0.90) => "HumanReview"
  else => "AutoApprove"
}

learn TuneFraudRisk {
  targets: [FraudRoute#0]
  evaluator: frozen("eval/golden-labels.jsonl")
  metric: accuracy
  step_size: 0.05
  require_approval: RiskLead
}
```

The `verify` block declares `HighAmountAlwaysReviewed`:

```aorg
invariant HighAmountAlwaysReviewed:
  forall g in FraudGateActor:
    (g.settled && g.settled_amount > 5000) implies (RiskLead in g.approvals)
```

The amount check comes first, regardless of the value of `FraudRoute#0`. Static rule `AORG019` requires the evaluator to use a `frozen("...")` file rather than mutable org memory.

Run the bounded check:

```bash
aorg verify examples/SelfTuningFraudDesk/fraud-desk.aorg
```

Key lines from the output:

```aorg-output
[STATIC] PASS (0 warning(s))
[SMT]    FraudRoute.UniversalCompleteness: PROVED
  [PROPERTY] FraudSafetyProof.HighAmountAlwaysReviewed (invariant, bfs, exhaustive finite): PROVED
  bounded-exhaustive      FraudSafetyProof.HighAmountAlwaysReviewed
```

Plain `aorg verify` checks the invariant within the model bounds. The SMT result above checks decision completeness, not the invariant. To prove the invariant without the model bounds, install Z3 and put it on your `PATH`, or set `AORG_SMT_SOLVER` to its executable. Then run:

```bash
aorg verify examples/SelfTuningFraudDesk/fraud-desk.aorg --backend induction
```

Look for the proof of `HighAmountAlwaysReviewed` in the assurance matrix:

```aorg-output
  unbounded (validated)   FraudSafetyProof.HighAmountAlwaysReviewed
```

---

## Step 2: run baseline traffic and record flight traces

`bindings/aorg.dev.toml` starts with a permissive baseline threshold (`"FraudRoute#0" = 0.85`), persists `FraudPlaybook` to `data/fraud-playbook.json`, and turns on `replay_log = "../data/flight.jsonl"`.

Run one of the following commands. For Python, first install `autoorg-langgraph` with `pip install --pre autoorg-langgraph` or activate the repository's `src/langgraph/.venv` if it is already set up.

```bash
# .NET MAF
dotnet run --project examples/SelfTuningFraudDesk/maf/SelfTuningFraudDesk.csproj

# Or Python LangGraph
python examples/SelfTuningFraudDesk/langgraph/app.py
```

The .NET runner prints the primary decision for each transaction:

```text
  TX-101 ($  80, risk=0.18) -> => AutoApprove
  TX-102 ($ 420, risk=0.42) -> => AutoApprove
  TX-103 ($ 310, risk=0.58) -> => AutoApprove
  TX-104 ($ 950, risk=0.72) -> => AutoApprove
  TX-105 ($ 600, risk=0.89) -> => HumanReview
  TX-106 ($7200, risk=0.20) -> => HumanReview

Charges settled (primary only): 6 | Quarantine staged: 2
```

The Python runner prints the transaction details without the primary decision and ends with the same charge and quarantine counts. Both runners simulate the `RiskLead` response and use a local ledger stub. The stub records each invocation but does not implement retry deduplication. No actual charges are made.

At `0.85`, `TX-103` and `TX-104` are auto-approved. The runners also stage two sample analyst proposals without promoting either to canonical memory.

---

## Step 3: curate quarantined memory proposals

List pending proposals with their automatic closest-canonical overlap preview:

```bash
aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --list
```

On a fresh run, expect the following. The generated entry ID may differ:

```text
Memory `FraudPlaybook` (Kv, Internal): 1 canonical, 2 staged
  [0] author=FraudAnalyst
      + velocity_rule: flag cards with >3 declined attempts in 5 minutes
      ~ closest canonical (69% overlap): entry_1 = velocity_rule: flag cards with >3 declined attempts in 10 minutes
  [1] author=FraudAnalyst
      + geo_rule: require RiskLead when billing country differs from IP country
```

The `69% overlap` preview shows that proposal `[0]` refines an existing velocity rule. Promote `[0]`, then reject the remaining proposal, now at index `0`:

```bash
aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --store FraudPlaybook --approve 0

aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --store FraudPlaybook --reject 0
```

Run `aorg curate` with `--list` again to confirm `2 canonical, 0 staged`. If you start either demo runner again with an empty quarantine, it stages the two sample proposals again.

The spec also supports in-spec curation. A `CurationApproved` message from `RiskLead` runs `curate FraudPlaybook(c.rule_note)`, which promotes a matching staged proposal without settling a charge. Static rule `AORG021` checks that `FraudGateActor` holds the `curate` grant in `DeskOps`.

---

## Step 4: run bounded counterfactual learning (`aorg learn`)

`eval/golden-labels.jsonl` is the immutable ground-truth label set: `TX-101` and `TX-102` should `AutoApprove`, while `TX-103` through `TX-106` should go to `HumanReview`.

Run `aorg learn` against the recorded `data/flight.jsonl`:

```bash
aorg learn examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --trace examples/SelfTuningFraudDesk/data/flight.jsonl \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml \
  --out examples/SelfTuningFraudDesk/data/candidate-tunables.toml
```

Output:

```text
Learn `TuneFraudRisk` on `SelfTuningFraudDesk` (8 trace turn(s), 6 frozen label(s))
  Baseline score : 66.7% (4/6)
  Candidate score: 100.0% (6/6)
  Zero violations: True
  Tunables:
    FraudRoute#0 = 0.45 (was 0.85)
  Counterfactual diffs (2):
    [TX-103] expected=HumanReview baseline=AutoApprove -> candidate=HumanReview
    [TX-104] expected=HumanReview baseline=AutoApprove -> candidate=HumanReview
Wrote candidate [tunables] TOML to examples/SelfTuningFraudDesk/data/candidate-tunables.toml
```

`aorg learn` tests candidates within `[0.45..0.90]` against the eight recorded turns. The `0.45` candidate matches all six frozen labels with no contract violations in that replay.

---

## Step 5: test the candidate in zero-side-effect shadow mode

Before updating the active threshold, run the sample batch again using `bindings/aorg.shadow.toml`. The primary still uses `0.85`. Shadow mode evaluates the `0.45` candidate from `data/candidate-tunables.toml`:

```toml
[tunables]
"FraudRoute#0" = 0.85

[shadow]
tunables_file = "../data/candidate-tunables.toml"
divergence_log = "../data/shadow-diff.jsonl"
sample_rate = 1.0
```

Run either the `.NET` or `Python` runtime with `--bindings`:

```bash
# .NET MAF
dotnet run --project examples/SelfTuningFraudDesk/maf/SelfTuningFraudDesk.csproj -- \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.shadow.toml

# Or Python LangGraph
python examples/SelfTuningFraudDesk/langgraph/app.py \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.shadow.toml
```

Both runners mark only `TX-103` and `TX-104` as `DIVERGED`. The .NET runner shows both the primary and shadow decisions:

```text
  TX-103 ($ 310, risk=0.58) -> => AutoApprove | shadow=DIVERGED (FraudRoute=HumanReview)
  TX-104 ($ 950, risk=0.72) -> => AutoApprove | shadow=DIVERGED (FraudRoute=HumanReview)
```

Check the settlement count on either runner. The ledger stub runs **six times, not twelve**. The shadow evaluator records what it would do without carrying out those actions.

Inspect the structured divergence report (works identically on logs produced by `.NET` or `Python`):

```bash
aorg shadow-report examples/SelfTuningFraudDesk/data/shadow-diff.jsonl
```

The report shows eight sampled turns, two divergences, and matching law hashes. The outcome label is `Committed` on .NET and `committed` on Python. These lines from the report show what changes:

```text
  Sampled turns : 8
  Diverged turns: 2 (25.0%)
  [DIVERGED] corr=TX-103 actor=FraudGateActor msg=TransactionSubmitted
    decisions: [FraudRoute=AutoApprove] -> [FraudRoute=HumanReview]
    outbox   : [irreversible_tool:CardLedgerApi.settle_charge, emit:External:TransactionSettled] -> [assign_role_task:RiskLead:ReviewFraudCharge:TX-103]
  [DIVERGED] corr=TX-104 actor=FraudGateActor msg=TransactionSubmitted
    decisions: [FraudRoute=AutoApprove] -> [FraudRoute=HumanReview]
    outbox   : [irreversible_tool:CardLedgerApi.settle_charge, emit:External:TransactionSettled] -> [assign_role_task:RiskLead:ReviewFraudCharge:TX-104]
```

---

## Step 6: promote through the `RiskLead` approval gate

Try applying the update without approval first:

```bash
aorg learn examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --trace examples/SelfTuningFraudDesk/data/flight.jsonl \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml \
  --apply
```

The CLI refuses with exit code `1`:

```text
Promotion requires human approval from role `RiskLead`. Pass --approved-by RiskLead after review.
```

Once `RiskLead` signs off, pass `--approved-by RiskLead`. The CLI checks the supplied role name. It does not authenticate the approver.

```bash
aorg learn examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --trace examples/SelfTuningFraudDesk/data/flight.jsonl \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml \
  --apply --approved-by RiskLead
```

`aorg learn` rewrites `[tunables]` in `aorg.dev.toml` with `"FraudRoute#0" = 0.45`. It removes the comment inside that table and leaves the other sections intact. The bundle does not change.

To check the promoted threshold on a fresh trace, move the baseline trace aside:

```bash
mv examples/SelfTuningFraudDesk/data/flight.jsonl \
  examples/SelfTuningFraudDesk/data/flight-baseline.jsonl
```

Repeat the baseline run from step 2 without `--bindings`. That command now uses the updated `aorg.dev.toml`. Run `aorg learn` again against the new trace, without applying an update:

```bash
aorg learn examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --trace examples/SelfTuningFraudDesk/data/flight.jsonl \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml
```

Expect `Baseline score : 100.0% (6/6)` and `FraudRoute#0 = 0.45 (unchanged)`. Both runners still settle six simulated charges, and the `$7,200` transaction still goes through `RiskLead` before settlement.
