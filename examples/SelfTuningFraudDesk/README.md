# SelfTuningFraudDesk

A self-contained, offline-runnable example of the Phase 2 (v1.2) self-learning loop:

1. **Formal invariant + bounded tunable.** `FraudRoute` keeps `amount_usd > 5000` fixed as hard law while exposing `risk_score >= tunable(0.85, 0.45..0.90)` for safe optimization.
2. **Quarantine curation.** Analyst proposals land in `data/fraud-playbook.json.staged.json` and are reviewed with `aorg curate` or promoted in-spec via `curate FraudPlaybook(c.rule_note)`.
3. **Bounded `learn` loop.** `aorg learn` replays `data/flight.jsonl` against `frozen("eval/golden-labels.jsonl")` and finds a threshold strictly inside `[0.45..0.90]` with zero LLM calls and zero contract violations.
4. **Canary and shadow evaluation.** `bindings/aorg.shadow.toml` evaluates `data/candidate-tunables.toml` alongside live traffic with zero shadow charges, then summarizes diffs with `aorg shadow-report`.

## Quickstart

Run from the repository root:

```bash
# 1. Verify spec + interval proofs
aorg verify examples/SelfTuningFraudDesk/fraud-desk.aorg

# 2. Run baseline traffic (records data/flight.jsonl and stages 2 playbook proposals)
dotnet run --project examples/SelfTuningFraudDesk/maf/SelfTuningFraudDesk.csproj

# 3. Inspect and curate quarantined memory proposals
aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --list
aorg curate examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml --store FraudPlaybook --approve 0

# 4. Run bounded counterfactual learning against the frozen evaluator
aorg learn examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --trace examples/SelfTuningFraudDesk/data/flight.jsonl \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml \
  --out examples/SelfTuningFraudDesk/data/candidate-tunables.toml

# 5. Evaluate the candidate in zero-side-effect shadow mode and inspect the report
dotnet run --project examples/SelfTuningFraudDesk/maf/SelfTuningFraudDesk.csproj -- \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.shadow.toml
aorg shadow-report examples/SelfTuningFraudDesk/data/shadow-diff.jsonl

# 6. Promote with RiskLead approval (omit --approved-by to see the gate block!)
aorg learn examples/SelfTuningFraudDesk/fraud-desk.aorg \
  --trace examples/SelfTuningFraudDesk/data/flight.jsonl \
  --bindings examples/SelfTuningFraudDesk/bindings/aorg.dev.toml \
  --apply --approved-by RiskLead
```

See the full walkthrough in [`docs/self-learning-tutorial.md`](../../docs/self-learning-tutorial.md).
