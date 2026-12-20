---
title: MicroSaaS Company
description: Run an autonomous software company against seven local vendor APIs, a simulated market and interactive approval gates.
---

# MicroSaaS company

**PulseMetrics** is a live, interactive sandbox of a fictional SaaS company run by an `auto-org` organization (`company.live.aorg`). You start with 20 subscribers, $2,000 in cash, and a customer asking for CSV export — then you play the customer, **TechLead**, and **Founder** to watch AI agents and deterministic actor gates ship features, launch ads, handle incidents, and move money under formally verified rules.

[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/danielgerlag/auto-org?devcontainer_path=.devcontainer%2Fmicrosaas%2Fdevcontainer.json)

<video controls muted playsinline preload="none" poster="/demos/microsaas-portal.png" style="width: 100%; border-radius: 10px;">
  <source src="/demos/microsaas-portal.webm" type="video/webm" />
</video>

## What you're looking at

Launching the demo starts **two local processes** that talk over real HTTP:

- **The AutoOrg appliance (`http://127.0.0.1:4322/mission`)** runs `company.live.aorg` with real actor state machines, startup formal verification, static tool firewalls, post-commit idempotent outbox calls, and deferred human approvals. In the default **rehearsal** profile, only model replies and screening scores are scripted so it runs offline with zero keys; pass `--provider foundry`, `github`, or `openrouter` to swap in live LLMs.
- **The PulseMetrics portal (`http://127.0.0.1:4321`)** is your browser cockpit. It hosts a simulated customer market, a real downloadable CSV export feature, and **seven local SQLite-backed vendor APIs**: **Helpdesk** (tickets), **Forge** (issues & patches), **BuildCloud** (CI & deploys), **Signal** (incidents), **AdSphere** (ad campaigns), **PayFlow** (subscriptions & refunds), and **Ledgerly** (cash & books). Every agent or actor tool call hits these real local HTTP endpoints and appears in each vendor's **API calls** log.

Inside `company.live.aorg`, five departments collaborate under a hard static firewall (`policy CompanyControls`) that blocks every AI agent from calling `DeployApi`, `PaymentApi`, `AdPlatformApi`, or `StrategyApi` directly:

| Department | Agent & Actor | What it does & hard guardrails |
|---|---|---|
| **Support** | `SupportAgent` + `SupportDeskActor` | Screens inbound customer text with `ScreenInbound` before waking any LLM; routes feature requests to Engineering and refund requests to Finance. |
| **Engineering** | `EngineerAgent` + `ReleaseGateActor` | Prepares patches in Forge, runs CI in BuildCloud, and pauses for a hash-pinned **`TechLead`** approval before deploying. Confirms live status via `BuildStatus.is_live` before notifying Marketing. |
| **Growth Marketing** | `MarketingAgent` + `CampaignGateActor` | Proposes launch headlines only after a confirmed release (or explicit ad order), screens copy with `ScreenLaunchCopy`, and requests budget from Finance before launching ads. |
| **Finance & Treasury** | `FinanceTreasuryActor` | Single source of truth for cash limits: auto-approves refunds `<= $100` and ad spend `<= $500`, pauses for **`Founder`** approval above those caps, and checks Ledgerly balance before settlement. |
| **Operations** | `OperationsAgent` + `OperationsActor` | Tracks daily ad payback against Ledgerly (`AdDayClosed` → `PaybackChecked`) and runs weekly strategy reviews (`StrategyApi`). |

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
| `--provider bedrock` | `AWS_REGION` plus AWS credentials (`AWS_PROFILE`, IAM role, or `AWS_BEARER_TOKEN_BEDROCK`) | `us.amazon.nova-pro-v1:0` and `us.amazon.nova-lite-v1:0` (`constrained_token`) |
| `--provider vertex` | `VERTEX_API_KEY` or `GOOGLE_CLOUD_PROJECT` + Google ADC | `gemini-3.5-flash` and `gemini-3.5-flash-lite` (`constrained_token`) |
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
