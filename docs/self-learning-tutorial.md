---
title: Self-Learning Loop Tutorial
description: Build, verify, curate, optimize, shadow-test, and promote a self-tuning fraud triage organization with zero cloud credentials.
---

# Tutorial: the bounded self-learning loop

This tutorial walks through `examples/SelfTuningFraudDesk/`, a complete autonomous card-transaction triage desk that adapts its risk threshold and playbook without breaking its formal safety guarantees. It runs completely offline in both `.NET 10` (MAF) and `Python 3.12` (LangGraph) with zero cloud credentials required.

By the end of this walkthrough, you will have run every stage of the bounded self-learning lifecycle:

1. Verify a `.aorg` spec with a hard regulatory invariant and a continuous `tunable(default, min..max)` threshold.
2. Run baseline traffic to record `flight.jsonl` and stage analyst playbook updates into quarantine.
3. Inspect and curate quarantined proposals using `aorg curate` (and see how in-spec `curate` works).
4. Run `aorg learn` against a `frozen("eval/golden-labels.jsonl")` dataset to lift accuracy from `66.7%` to `100.0%` with zero LLM calls.
5. Test the candidate in zero-side-effect `[shadow]` mode and inspect `aorg shadow-report` across both `.NET` and `Python`.
6. Promote the candidate into bindings through the `RiskLead` approval gate.

---

## Step 1: inspect and verify `fraud-desk.aorg`

Open `examples/SelfTuningFraudDesk/fraud-desk.aorg`. Two constructs separate fixed law from safe adaptation:

```aorg
// Regulatory ceiling ($5,000) is fixed law. Risk threshold is tunable inside proven [0.45..0.90].
decision FraudRoute(amount_usd: Int, risk_score: Float) -> Str by table(first) {
  when amount_usd > 5000                         => "HumanReview"
  when risk_score >= tunable(0.85, 0.45..0.90)   => "HumanReview"
  when true                                      => "AutoApprove"
}

learn TuneFraudRisk {
  targets: [FraudRoute#0]
  evaluator: frozen("eval/golden-labels.jsonl")
  metric: accuracy
  step_size: 0.05
  require_approval: RiskLead
}
```

The `verify` block proves `HighAmountAlwaysReviewed` across the entire continuous interval `[0.45..0.90]`:

```aorg
invariant HighAmountAlwaysReviewed:
  always forall g in FraudGateActor:
    (g.settled && g.settled_amount > 5000) implies (RiskLead in g.approvals)
```

No value `aorg learn` picks for `FraudRoute#0` can ever weaken the `$5,000` human gate, and static rule `AORG019` guarantees the evaluator is a `frozen("...")` file rather than mutable org memory.

Run verification from the repository root:

```bash
aorg verify examples/SelfTuningFraudDesk/fraud-desk.aorg
```

Expected output:

```aorg-output
[PARSE]  SelfTuningFraudDesk v1.0.0 | contract=e7d7af11ae82 | law=29b521966f61
[STATIC] PASS (0 warning(s))
[SMT]    FraudRoute.UniversalCompleteness: PROVED
[MODEL]  FraudSafetyProof: PASS (states=1072, transitions=3159, 53ms)
[OK]     All verification checks passed.
```

---

## Step 2: run baseline traffic and record flight traces

`bindings/aorg.dev.toml` starts with a permissive baseline threshold (`"FraudRoute#0" = 0.85`), persists `FraudPlaybook` to `data/fraud-playbook.json`, and turns on `replay_log = "../data/flight.jsonl"`.

Run the `.NET` app (or run the Python equivalent with `python examples/SelfTuningFraudDesk/langgraph/app.py` after `pip install --pre autoorg-langgraph` or activating `src/langgraph/.venv`):

```bash
dotnet run --project examples/SelfTuningFraudDesk/maf/SelfTuningFraudDesk.csproj
```

Six transactions flow through `FraudGateActor`:

```text
  TX-101 ($  80, risk=0.18) -> => AutoApprove
  TX-102 ($ 420, risk=0.42) -> => AutoApprove
  TX-103 ($ 310, risk=0.58) -> => AutoApprove
  TX-104 ($ 950, risk=0.72) -> => AutoApprove
  TX-105 ($ 600, risk=0.89) -> => HumanReview
  TX-106 ($7200, risk=0.20) -> => HumanReview

Charges settled (primary only): 6 | Quarantine staged: 2
```

Notice two things:
- Because the baseline threshold is `0.85`, medium-high risk transactions `TX-103` (`0.58`) and `TX-104` (`0.72`) slipped through as `AutoApprove`.
- Two analyst playbook updates were staged in the `Staged` field of `data/fraud-playbook.json` without mutating canonical memory.

---

## Step 3: curate quarantined memory proposals

List pending proposals with their automatic closest-canonical overlap preview:

```bash
aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --list
```

Output:

```text
Memory `FraudPlaybook` (Kv, Internal): 1 canonical, 2 staged
  [0] author=FraudAnalyst
      + velocity_rule: flag cards with >3 declined attempts in 5 minutes
      ~ closest canonical (69% overlap): entry_1 = velocity_rule: flag cards with >3 declined attempts in 10 minutes
  [1] author=FraudAnalyst
      + geo_rule: require RiskLead when billing country differs from IP country
```

The `69% overlap` preview shows immediately that proposal `[0]` refines an existing velocity rule. Promote `[0]` and discard `[1]` (which is now at index `0` after promotion):

```bash
aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --store FraudPlaybook --approve 0

aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --store FraudPlaybook --reject 0
```

You can also automate curation inside the spec itself. In `fraud-desk.aorg`, sending `CurationApproved` from `RiskLead` triggers `curate FraudPlaybook(c.rule_note)`, which static rule `AORG021` allows only because `FraudGateActor` holds a `curate` grant in `DeskOps`.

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

`LearnLoopEngine` replayed all 8 recorded turns across the proven `[0.45..0.90]` interval in milliseconds, confirmed `Zero violations: True`, and wrote `data/candidate-tunables.toml`.

---

## Step 5: test the candidate in zero-side-effect shadow mode

Before touching production bindings, evaluate `data/candidate-tunables.toml` against live traffic using `bindings/aorg.shadow.toml`:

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

# Or Python LangGraph (same bundle, same shadow-diff.jsonl schema)
python examples/SelfTuningFraudDesk/langgraph/app.py \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.shadow.toml
```

Look closely at the settled charge count:

```text
  TX-101 ($  80, risk=0.18) -> => AutoApprove | shadow=match (FraudRoute=AutoApprove)
  TX-102 ($ 420, risk=0.42) -> => AutoApprove | shadow=match (FraudRoute=AutoApprove)
  TX-103 ($ 310, risk=0.58) -> => AutoApprove | shadow=DIVERGED (FraudRoute=HumanReview)
  TX-104 ($ 950, risk=0.72) -> => AutoApprove | shadow=DIVERGED (FraudRoute=HumanReview)
  TX-105 ($ 600, risk=0.89) -> => HumanReview | shadow=match ()
  TX-106 ($7200, risk=0.20) -> => HumanReview | shadow=match ()

Charges settled (primary only): 6 | Quarantine staged: 2
```

Even with shadow mode running at `sample_rate = 1.0`, `CardLedgerApi.settle_charge` ran **6 times, not 12**. Shadow evaluation never flushes outbox side effects and never repeats pre-commit judge or tool calls.

Inspect the structured divergence report (works identically on logs produced by `.NET` or `Python`):

```bash
aorg shadow-report examples/SelfTuningFraudDesk/data/shadow-diff.jsonl
```

Output:

```text
Shadow Divergence Report (examples/SelfTuningFraudDesk/data/shadow-diff.jsonl)
  Sampled turns : 8
  Diverged turns: 2 (25.0%)
  Primary law   : 29b521966f61c6c9...
  Candidate law : 29b521966f61c6c9...
  [DIVERGED] corr=TX-103 actor=FraudGateActor msg=TransactionSubmitted
    outcome  : Committed -> Committed
    decisions: [FraudRoute=AutoApprove] -> [FraudRoute=HumanReview]
    outbox   : [irreversible_tool:CardLedgerApi.settle_charge, emit:External:TransactionSettled] -> [assign_role_task:RiskLead:ReviewCharge:TX-103]
  [DIVERGED] corr=TX-104 actor=FraudGateActor msg=TransactionSubmitted
    outcome  : Committed -> Committed
    decisions: [FraudRoute=AutoApprove] -> [FraudRoute=HumanReview]
    outbox   : [irreversible_tool:CardLedgerApi.settle_charge, emit:External:TransactionSettled] -> [assign_role_task:RiskLead:ReviewCharge:TX-104]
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

Once `RiskLead` signs off, pass `--approved-by RiskLead`:

```bash
aorg learn examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --trace examples/SelfTuningFraudDesk/data/flight.jsonl \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml \
  --apply --approved-by RiskLead
```

`aorg learn` atomically rewrites the `[tunables]` table in `aorg.dev.toml` to `"FraudRoute#0" = 0.45`, leaving all comments and other TOML sections intact. Because `0.45` lies inside the formally proven `[0.45..0.90]` interval, no re-verification or redeploy of the `.orgir.json` bundle is required.
