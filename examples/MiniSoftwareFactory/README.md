# MiniSoftwareFactory — Verified Multi-Model Coding & Release Pipeline

A dual-runtime (`.NET 10` MAF + `Python 3.12` LangGraph) software factory that enforces hash-pinned CI tests, cross-model adversarial code review, and human `TechLead` sign-off before any production deployment can fire.

## What it demonstrates

- **Pre-LLM triage (`ScreenIssue` + `TriageRoute`)**: Classifies incoming issues (`Feature`, `Bug`, `Spam`), drops prompt injections, and flags security-sensitive tasks as `High` risk.
- **Cross-model coding & review (`CoderAgent` + `AdversarialReviewerAgent`)**: Binds coding and review to separate model tiers in `bindings/aorg.dev.toml` (configurable to your Foundry deployments) and attenuates the reviewer to read-only workspace tools (`WorkspaceSandbox(read_code, compute_hash)`).
- **TOCTOU hash-pinning (`MergeGateActor`)**: Every new patch resets prior CI, review, and approval state so `ProdDeployer.deploy_prod` can only run when CI, review, and `TechLead` approval all match the exact same `diff_hash`.
- **Negative counterexample (`flawed-factory.aorg`)**: Includes an intentionally broken spec so you can watch `aorg verify` catch a missing hash-reset bug.

## Prerequisites

- **Verify offline (`aorg verify`):** `.NET 10 SDK` only (zero cloud credentials).
- **Run live (`dotnet run` or `python`):** Configure the provider credentials and deployment/model IDs in `examples/MiniSoftwareFactory/bindings/`. The default `aorg.dev.toml` uses Foundry; the MAF demo also includes Bedrock and Vertex AI binding examples.
- **Python runtime:** `pip install --pre autoorg-langgraph` (or activate `src/langgraph/.venv`).

## Core invariants (`factory.aorg`)

```aorg
policy FactorySecurityPolicy {
  deny agent(*) -> tool(ProdDeployer)
  deny classification(Restricted) ~> external
}

verify FactoryFormalProofs {
  invariant HashIntegrityInProd:
    forall g in MergeGateActor:
      g.merged implies (g.ci_ok && g.review_ok && g.merged_hash == g.ci_hash && g.merged_hash == g.reviewed_hash)

  invariant HighRiskRequiresTechLeadOnExactHash:
    forall g in MergeGateActor:
      (g.merged && g.risk == High) implies ((TechLead in g.approvals) && g.approved_hash == g.merged_hash)

  temporal IssueTriaged:
    eventually forall i in IntakeActor: i.triaged

  temporal NoTaskWedgedSilently:
    forall g in MergeGateActor:
      whenever g.initialized eventually g.merged || g.escalated
}
```

`IssueTriaged` checks that the issue reaches triage. `NoTaskWedgedSilently` starts a separate obligation when a gate initializes; an idle gate cannot satisfy it. The BFS check exercises one key (`T1`), with agent keys pinned, at most three agent steps and two emits per activation. Escalation means the model recorded an escalation for that key, including rejection or timeout. This is not a guarantee of deployment, human follow-through, or progress beyond these bounds.

**Reproduce a wedge:** add `Keys_MergeGateActor: {"T1", "T2"}` and `agent_key_pinning: false` inside `bounds` and rerun `aorg verify`. The gate initializes `T1` at step 3. The coder can then submit a patch for `T2`; its uninitialized gate blocks the patch at step 6. No work remains and `T1` has neither merged nor escalated. The regression test `Factory_UnpinnedPatchCanLeaveInitializedTaskWedged` runs this variant without changing the factory handlers.

## Run it

```bash
# Offline verification (pass on factory.aorg; watch it catch the bug on flawed-factory.aorg)
aorg verify examples/MiniSoftwareFactory/factory.aorg --fail-on-vacuity
aorg verify examples/MiniSoftwareFactory/flawed-factory.aorg

# MAF (.NET 10) live Foundry run
dotnet run --project examples/MiniSoftwareFactory/maf

# MAF run with provider-specific bindings
dotnet run --project examples/MiniSoftwareFactory/maf -- --bindings examples/MiniSoftwareFactory/bindings/aorg.bedrock.toml
dotnet run --project examples/MiniSoftwareFactory/maf -- --bindings examples/MiniSoftwareFactory/bindings/aorg.vertex.toml

# LangGraph (Python 3.12) live Foundry run using the same verified bundle
python examples/MiniSoftwareFactory/langgraph/app.py

# Interactive browser visualizer (`--mock-tools` stubs sandbox/CI/deploy; agents/judges call Foundry)
aorg viz examples/MiniSoftwareFactory/factory.aorg \
  --bindings examples/MiniSoftwareFactory/bindings/aorg.dev.toml --mock-tools --port 5180
```

Scenario D uses the same model and decision tiers loaded from the selected bindings file as every other scenario. Put provider-specific deployment IDs, protocols, and judge modes in TOML rather than overriding tiers in `Program.cs`.
