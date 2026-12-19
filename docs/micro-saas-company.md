---
title: MicroSaaS Company
description: A 5-department autonomous SaaS company in one formally verified .aorg spec with PII walls, CI + TechLead release gates, and Founder spend caps.
---

# MicroSaaS company

`examples/MicroSaaSCompany` models a 5-department SaaS company in a single verified specification (`company.aorg`) runnable on both MAF (`.NET 10`) and LangGraph (`Python 3.12`).

> **Prerequisites:** Verification (`aorg verify`) runs offline with no credentials. Running live agents and judges uses `examples/MicroSaaSCompany/bindings/aorg.dev.toml` (configured for Foundry by default; you can swap `[models.tiers."org-llm"]` and `[judges.decision_tiers."fast-judge"]` to [OpenRouter](/openrouter), [Amazon Bedrock](/bedrock), [Google Vertex AI](/vertex), or [GitHub Copilot](/copilot)).

---

## Departments and topology

- **Support and Product (`SupportAgent` + `SupportDeskActor`):** Screens inbound customer messages with the `ScreenInbound` judge before waking any LLM. Holds read access to `Restricted` customer PII (`CustomerPiiStore`), routes feature requests to Engineering, and routes refund requests to Finance.
- **Engineering (`EngineerAgent` + `ReleaseGateActor`):** Reads the product roadmap (`CodeWorkspace`), proposes a `ReleaseCandidate`, runs deterministic `CiRunner.run_tests`, and pauses for a hash-pinned `TechLead` approval before calling `DeployApi.deploy_release` through the post-commit outbox.
- **Growth Marketing (`MarketingAgent` + `CampaignGateActor`):** Only receives `FeatureShipped` after Engineering deploys. Has no access to `CustomerPiiStore`, screens launch headlines with `ScreenLaunchCopy`, and requests ad budget from Finance before calling `AdPlatformApi.launch_campaign`.
- **Finance and Treasury (`FinanceTreasuryActor`):** Single source of truth for cash balance and spend caps. Auto-approves refunds up to `$100` and ad campaigns up to `$500`, pauses for `Founder` approval above those limits, and rejects any spend that exceeds `TreasuryLookup.get_available_budget_usd()`.

---

## Static policies and proved company laws (`company.aorg`)

`company.aorg` enforces three static tool firewalls, a `Restricted` data taint wall, and five cross-department invariants:

```aorg
policy CompanyControls {
  deny agent(*) -> tool(DeployApi)
  deny agent(*) -> tool(PaymentApi)
  deny agent(*) -> tool(AdPlatformApi)
  deny classification(Restricted) ~> external
}

verify CompanyLaws {
  bounds {
    Id: {"T1"}
    requested_refund_usd: {0, 50, 250}
    amount_usd: {50, 250}
    ad_spend_usd: {300, 750}
    run_tests: {true, false}
    get_available_budget_usd: {100, 1000}
    MaxMailboxes: {5}
    MaxAgentSteps: {3}
  }

  world_emit Customer : CustomerInbound -> SupportDeskActor

  invariant NoDeployWithoutTestsAndTechLead:
    always forall r in ReleaseGateActor:
      r.deployed implies (r.ci_passed && (TechLead in r.approvals))

  invariant MarketingOnlyLaunchesShippedFeatures:
    always forall c in CampaignGateActor:
      c.launched implies c.feature_shipped

  invariant HighRefundRequiresFounder:
    always forall f in FinanceTreasuryActor:
      (f.refund_paid && f.refund_usd > 100) implies (Founder in f.approvals)

  invariant HighAdSpendRequiresFounder:
    always forall f in FinanceTreasuryActor:
      (f.ad_spend_authorized && f.ad_spend_usd > 500) implies (Founder in f.approvals)

  invariant NeverExceedTreasuryBudget:
    always forall f in FinanceTreasuryActor:
      ((f.refund_paid implies f.refund_usd <= f.available_budget_usd)
        && (f.ad_spend_authorized implies f.ad_spend_usd <= f.available_budget_usd))
}
```

---

## Verify and run

```bash
# 1. Verify offline (static taint, SMT, BFS; add `--backend tlc` for TLA+ TLC)
aorg verify examples/MicroSaaSCompany/company.aorg

# 2. Run on .NET 10 (MAF)
dotnet run --project examples/MicroSaaSCompany/maf

# 3. Run on Python 3.12 (LangGraph)
python examples/MicroSaaSCompany/langgraph/app.py

# 4. Inspect live in the browser visualizer
dotnet build examples/MicroSaaSCompany/maf/MicroSaaSCompany.csproj
aorg viz examples/MicroSaaSCompany/company.aorg \
  --bindings examples/MicroSaaSCompany/bindings/aorg.dev.toml \
  --tools-assembly examples/MicroSaaSCompany/maf/bin/Debug/net10.0/MicroSaaSCompany.dll
```

---

## Live demos

**Feature request → Engineering → `TechLead` hash-pinned sign-off → Marketing launch:**

![MicroSaaSCompany feature request to launch demo](/demos/microsaas-demo-1.gif)

**Enterprise `$250` refund → `FinanceTreasuryActor` → `Founder` approval gate:**

![MicroSaaSCompany enterprise refund Founder gate demo](/demos/microsaas-demo-2.gif)
