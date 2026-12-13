# MicroSaaSCompany

A 5-department autonomous SaaS company in a single formally verified `.aorg` specification (`company.aorg`), runnable on both **.NET 10 MAF** and **Python 3.12 LangGraph**.

## Departments and topology

- **Support & Product (`SupportAgent` + `SupportDeskActor`)**: Screens inbound messages with the System-1 `ScreenInbound` judge before waking any LLM. Holds read access to `Restricted` customer PII (`CustomerPiiStore`). Routes feature requests to Engineering and refund requests to Finance.
- **Engineering (`EngineerAgent` + `ReleaseGateActor`)**: Reads the roadmap, builds a release candidate, runs deterministic `CiRunner.run_tests`, and pauses for a hash-pinned `TechLead` approval before calling `DeployApi.deploy_release` via the post-commit Outbox.
- **Growth Marketing (`MarketingAgent` + `CampaignGateActor`)**: Only receives `FeatureShipped` after Engineering deploys. Has zero access to `CustomerPiiStore`. Screens launch copy with `ScreenLaunchCopy` and requests budget from Finance before launching ads.
- **Finance & Treasury (`FinanceTreasuryActor`)**: Single source of truth for cash balance and approval thresholds. Auto-approves refunds up to `$100` and ad campaigns up to `$500`; pauses for `Founder` approval above those caps and never exceeds available treasury balance.

## Live demos

**Feature request → Engineering → `TechLead` hash-pinned sign-off → Marketing launch:**

![MicroSaaSCompany feature request to launch demo](../../docs/public/demos/microsaas-demo-1.gif)

**Enterprise $250 refund → `FinanceTreasuryActor` → `Founder` approval gate:**

![MicroSaaSCompany enterprise refund Founder gate demo](../../docs/public/demos/microsaas-demo-2.gif)

## Proved company laws

Verified offline via static taint analysis, Z3 SMT, built-in BFS, and external TLA+ TLC:

1. `deny agent(*) -> tool(DeployApi | PaymentApi | AdPlatformApi)`
2. `deny classification(Restricted) ~> external` (customer PII never leaks to Marketing or public channels)
3. `NoDeployWithoutTestsAndTechLead`
4. `MarketingOnlyLaunchesShippedFeatures`
5. `HighRefundRequiresFounder` (> $100)
6. `HighAdSpendRequiresFounder` (> $500)
7. `NeverExceedTreasuryBudget`

## Commands

```bash
# 1. Verify offline with Static Taint + Z3 SMT + BFS + TLA+ TLC
aorg verify examples/MicroSaaSCompany/company.aorg --backend tlc

# 2. Run on .NET 10 Microsoft Agent Framework
dotnet run --project examples/MicroSaaSCompany/maf

# 3. Run on Python 3.12 LangGraph (same verified company.orgir.json + bindings/aorg.dev.toml)
python examples/MicroSaaSCompany/langgraph/app.py

# 4. Inspect live in the interactive SVG visualizer
aorg viz examples/MicroSaaSCompany/company.aorg \
  --bindings examples/MicroSaaSCompany/bindings/aorg.dev.toml \
  --tools-assembly examples/MicroSaaSCompany/maf/bin/Debug/net10.0/MicroSaaSCompany.dll
```
