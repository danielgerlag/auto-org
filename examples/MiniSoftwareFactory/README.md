# MiniSoftwareFactory — Verified Multi-Model Coding & Release Pipeline

A dual-runtime (`.NET 10` MAF + `Python 3.12` LangGraph) software factory that enforces hash-pinned CI tests, cross-model adversarial code review, and human `TechLead` sign-off before any production deployment can fire.

## What it demonstrates

- **Pre-LLM triage (`ScreenIssue` + `TriageRoute`)**: Classifies incoming issues (`Feature`, `Bug`, `Spam`), drops prompt injections, and flags security-sensitive tasks as `High` risk.
- **Cross-model coding & review (`CoderAgent` + `AdversarialReviewerAgent`)**: Binds coding and review to separate model tiers in `bindings/aorg.dev.toml` (configurable to your Foundry deployments) and attenuates the reviewer to read-only workspace tools (`WorkspaceSandbox(read_code, compute_hash)`).
- **TOCTOU hash-pinning (`MergeGateActor`)**: Every new patch resets prior CI, review, and approval state so `ProdDeployer.deploy_prod` can only run when CI, review, and `TechLead` approval all match the exact same `diff_hash`.
- **Negative counterexample (`flawed-factory.aorg`)**: Includes an intentionally broken spec so you can watch `aorg verify` catch a missing hash-reset bug.

## Prerequisites

- **Verify offline (`aorg verify`):** `.NET 10 SDK` only (zero cloud credentials).
- **Run live (`dotnet run` or `python`):** `FOUNDRY_ENDPOINT` in `.env` + `az login`. Update deployment names in `examples/MiniSoftwareFactory/bindings/aorg.dev.toml` to match your Foundry deployments.
- **Python runtime:** `pip install --pre autoorg-langgraph` (or activate `src/langgraph/.venv`).

## Core invariants (`factory.aorg`)

```aorg
policy FactorySecurityPolicy {
  deny agent(*) -> tool(ProdDeployer)
  deny classification(Restricted) ~> external
}

verify FactoryFormalProofs {
  invariant HashIntegrityInProd:
    always forall g in MergeGateActor:
      g.merged implies (g.ci_ok && g.review_ok && g.merged_hash == g.ci_hash && g.merged_hash == g.reviewed_hash)

  invariant HighRiskRequiresTechLeadOnExactHash:
    always forall g in MergeGateActor:
      (g.merged && g.risk == High) implies ((TechLead in g.approvals) && g.approved_hash == g.merged_hash)

  temporal IssueTriaged:
    eventually forall i in IntakeActor: i.triaged
}
```

With one bounded task key and fair input delivery, `IssueTriaged` checks that the issue reaches triage. It does **not** prove that every initialized task eventually merges or escalates. That needs a per-key response property triggered by initialization. Checking `eventually` on `!g.initialized || g.merged || g.escalated` would pass immediately on the idle gate.

## Run it

```bash
# Offline verification (pass on factory.aorg; watch it catch the bug on flawed-factory.aorg)
aorg verify examples/MiniSoftwareFactory/factory.aorg --fail-on-vacuity
aorg verify examples/MiniSoftwareFactory/flawed-factory.aorg

# MAF (.NET 10) live Foundry run
dotnet run --project examples/MiniSoftwareFactory/maf

# LangGraph (Python 3.12) live Foundry run using the same verified bundle
python examples/MiniSoftwareFactory/langgraph/app.py

# Interactive browser visualizer (`--mock-tools` stubs sandbox/CI/deploy; agents/judges call Foundry)
aorg viz examples/MiniSoftwareFactory/factory.aorg \
  --bindings examples/MiniSoftwareFactory/bindings/aorg.dev.toml --mock-tools --port 5180
```
