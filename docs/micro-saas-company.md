---
title: MicroSaaS Company
description: Run an autonomous software company against seven local vendor APIs, a simulated market and interactive approval gates.
---

# MicroSaaS company

**PulseMetrics** starts with 20 subscribers, $2,000 and a customer asking for CSV export. You can hold a deployment, see a new button appear after release, break it with a large report and watch Engineering respond.

<video controls muted playsinline preload="none" poster="/demos/microsaas-portal.png" style="width: 100%; border-radius: 10px;">
  <source src="/demos/microsaas-portal.webm" type="video/webm" />
</video>

## Start the live portal

From the repository root with Python 3.12+ and the .NET 10 SDK, start in the walkthrough gallery:

```sh
# macOS (Terminal) or Linux
./examples/MicroSaaSCompany/demo.sh --guides
```

```powershell
# Windows
.\examples\MicroSaaSCompany\demo.ps1 --guides
```

On a Mac, use a current Safari or Chrome. If your checkout lost its executable bit, prefix the shell command with `sh`. You can also run `python3 examples/MicroSaaSCompany/demo.py --guides` directly. Omit `--guides` for the dashboard.

The launcher opens the [vendor portal](http://127.0.0.1:4321), including a live company map. The first build restores packages; `--no-build` reuses that build. The default **rehearsal** profile scripts only the model replies and screening decisions. The real MAF harness runs the tools and sends messages. No inference credentials are required.

## Guided walkthroughs

Choose **[Walkthroughs](http://127.0.0.1:4321/#walkthroughs)**. Start with **Growth lead**. The dashboard is already on sale. Buy one $300 ad campaign and run three simulated days, one at a time.

<video controls muted playsinline preload="metadata" aria-label="Ad campaign and live message map walkthrough" style="width: 100%; border-radius: 10px;">
  <source src="/demos/microsaas-growth.webm" type="video/webm" />
</video>

The simulator runs a second copy of the same market without ads. It counts new paying customers and their first payments in each market, excluding existing subscriptions and renewals. In the default rehearsal, eight customers pay $593 with ads. Four would have paid $397 without them. That means **four extra customers**, at **$75 each**. Their $196 in first payments leave the campaign **$104 short**. Later renewals could change the economics.

Choose **Live messages** below the instructions to follow the current request without opening a second window. On the **Company map**, dotted lines show possible routes and solid lines show observed traffic. Choose a message to highlight the sender and receiver, or enable **Tools & checks** to see the vendor calls too. At each day's close, look for `AdDayClosed`, Operations checking the balance with Ledgerly and `PaybackChecked`. **Replay** only replays recent observations; it never runs another purchase. [Mission Control](http://127.0.0.1:4322/mission) remains available for detailed inspection.

Each walkthrough is an independent story. **Your turn** names the person you're playing right now. Between turns, agents do the work and company rules determine whether to ask a human. Read **What happened so far** to catch up. The vendor screens and HTTP details are optional.

| Role | Try this | Watch for |
|---|---|---|
| Customer | Ask for CSV export | No download until the tested build is approved and confirmed live. |
| Tech lead | Arm a failing canary after the CI retry | The old product version stays live and no campaign is purchased. |
| Support engineer | Export 10,001 rows on a faulty release | Signal opens a ticket. Approve the fix and retry the same report. |
| Founder | Compare a $49 refund with a $250 one | Ledgerly changes only after settlement. Declining leaves the second amount untouched. |
| Growth lead | Buy three days of search ads | Compare extra customers and first payments with a matching no-ad market. |
| Auditor | Screen a suspicious request, then interrupt payments | A blocked request makes no tool call. A payment API can answer successfully without transferring money. |

Pause the market before starting. All tabs share the active walkthrough. Approve or decline open decisions before switching companies. **Exit guide** returns to your original tickets, balance and product version. Walkthroughs do not enter the comparison table.

## Try the one-minute launch

1. Choose **Present**, leave the clock paused and **Request CSV export**. In Forge, compare the two patch revisions. BuildCloud failed the first because a field containing a comma broke a row.
2. Approve the exact passing build as **TechLead**. Only after the deployment callback and a status check can Marketing advertise the feature. Open AdSphere's **API calls** to inspect the $300 campaign and its idempotency key.
3. **Download CSV** and then **Export 10,001 rows**. On the default Bootstrap seed (42), the second request times out. Signal opens a Helpdesk case. Approve the repair and retry the download.
4. Advance **+1 day** to see paid clicks, conversions and payments. Request a **$250 refund**. PayFlow and Ledgerly remain unchanged until the Founder approves. Click a correlation ID to see the workflow in Mission Control.

Try **Inject event → Fail next canary** before a deployment. The product stays on its previous version and the campaign never launches. Or run the clock at 6x: the market generates demand, bugs reduce conversion and increase churn, and Operations revisits the roadmap and advertising ceiling every week. **New run** saves the previous score for comparison. A seed fixes the simulated environment, not human or live model choices.

## Use live models

Keep the same company and vendor processes. Set the indicated variables in your shell and append one switch to the launch command:

| Switch | Credentials | Agents and screening |
|---|---|---|
| `--provider foundry` | `FOUNDRY_ENDPOINT` plus Azure sign-in or `FOUNDRY_API_KEY` | `gpt-5.4-mini` and native `Decision-1.1` |
| `--provider github` | [Copilot-authorized token](/copilot) in `GITHUB_COPILOT_TOKEN` | `gpt-4.1` for agents and a demo-specific binary chat classifier |
| `--provider openrouter` | [OpenRouter](/openrouter) `OPENROUTER_API_KEY` | `openai/gpt-4.1-mini` and `openai/gpt-4.1-nano` |

Override model IDs with `--model` and `--judge-model`. Live calls can incur costs and send customer text to the chosen provider. Use fictional inputs. GitHub's standard model driver does not itself support judge tiers; this example hosts the two screening questions separately using Copilot chat. Brand guidance is local for all profiles.

**Ctrl+C** stops both services. The portal resumes the last company with its market clock paused. Use `--data-dir` for a separate rehearsal, `--port` and `--org-port` for different ports, or `--no-open` for headless runs.

## Where the boundary is

The [live specification](https://github.com/danielgerlag/auto-org/blob/main/examples/MicroSaaSCompany/company.live.aorg) runs inside the AutoOrg appliance. The seven simulated vendors share a separate Python process and SQLite database. They receive real HTTP tool requests. The portal shows their own records and receipts, including failures and repeated calls. No real ads, payouts, commits or production deployments occur.

For example, after the outbox requests a deployment, a separate turn handles the vendor receipt:

```aorg
on d: DeploymentResult from BuildCloud {
  require requested && !finished && d.build_hash == build_hash
  let live = call BuildStatus.is_live(ticket_id, build_hash)
  finished = true
  if live {
    deployed = true
    if d.announce {
      emit FeatureShipped(ticket_id) -> CampaignGateActor
    }
  } else {
    emit CompanyOutcome(ticket_id, "Rolled back", "BuildCloud did not confirm this build. No campaign.") -> External
  }
}
```

The appliance checks the company's bounded laws at startup. These include at most one deployment per ticket, an exact Founder authorization for refunds over $100 or ads over $500, and confirmation before marketing. The checks cover the modeled inputs and effects, not the external world. The vendor rechecks cash at settlement even if two approvals saw the same balance.

```sh
dotnet run --project src/core/AutoOrg.Cli -- verify examples/MicroSaaSCompany/company.live.aorg --fail-on-vacuity
```

---

## Short console examples

The original `company.aorg` runners use in-process tools and three fixed inputs on MAF and LangGraph. `bindings/aorg.dev.toml` defaults to Foundry. These are separate from `company.live.aorg` and its portal.

### Departments and topology

- **Support and Product (`SupportAgent` + `SupportDeskActor`):** Screens inbound customer messages with the `ScreenInbound` judge before waking any LLM. Holds read access to `Restricted` customer PII (`CustomerPiiStore`), routes feature requests to Engineering, and routes refund requests to Finance.
- **Engineering (`EngineerAgent` + `ReleaseGateActor`):** Reads the product roadmap (`CodeWorkspace`), proposes a `ReleaseCandidate`, runs deterministic `CiRunner.run_tests`, and pauses for a hash-pinned `TechLead` approval before calling `DeployApi.deploy_release` through the post-commit outbox.
- **Growth Marketing (`MarketingAgent` + `CampaignGateActor`):** Only receives `FeatureShipped` after Engineering deploys. Has no access to `CustomerPiiStore`, screens launch headlines with `ScreenLaunchCopy`, and requests ad budget from Finance before calling `AdPlatformApi.launch_campaign`.
- **Finance and Treasury (`FinanceTreasuryActor`):** Single source of truth for cash balance and spend caps. Auto-approves refunds up to `$100` and ad campaigns up to `$500`, pauses for `Founder` approval above those limits, and rejects any spend that exceeds `TreasuryLookup.get_available_budget_usd()`.

---

### Static policies and proved company laws (`company.aorg`)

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
    max_mailboxes: 5
    max_agent_steps: 3
  }

  input Customer: CustomerInbound -> SupportDeskActor

  invariant NoDeployWithoutTestsAndTechLead:
    forall r in ReleaseGateActor:
      r.deployed implies (r.ci_passed && (TechLead in r.approvals))

  invariant MarketingOnlyLaunchesShippedFeatures:
    forall c in CampaignGateActor:
      c.launched implies c.feature_shipped

  invariant HighRefundRequiresFounder:
    forall f in FinanceTreasuryActor:
      (f.refund_paid && f.refund_usd > 100) implies (Founder in f.approvals)

  invariant HighAdSpendRequiresFounder:
    forall f in FinanceTreasuryActor:
      (f.ad_spend_authorized && f.ad_spend_usd > 500) implies (Founder in f.approvals)

  invariant NeverExceedTreasuryBudget:
    forall f in FinanceTreasuryActor:
      ((f.refund_paid implies f.refund_usd <= f.available_budget_usd)
        && (f.ad_spend_authorized implies f.ad_spend_usd <= f.available_budget_usd))
}
```

---

### Verify and run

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

### Visualizer demos

**Feature request → Engineering → `TechLead` hash-pinned sign-off → Marketing launch:**

![MicroSaaSCompany feature request to launch demo](/demos/microsaas-demo-1.gif)

**Enterprise `$250` refund → `FinanceTreasuryActor` → `Founder` approval gate:**

![MicroSaaSCompany enterprise refund Founder gate demo](/demos/microsaas-demo-2.gif)
