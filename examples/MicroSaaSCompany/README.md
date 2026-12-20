# PulseMetrics: run a MicroSaaS company

Start with 20 subscribers and $2,000. Request a feature, approve a build, use the new capability and watch paid traffic hit the product. The customers, engineering work and money are simulated. The AutoOrg runtime, model-initiated tools, approvals, HTTP requests and downloaded CSV files are real.

From the repository root, with **.NET 10 SDK and Python 3.12+**, open the walkthrough gallery:

```sh
# macOS or Linux
./examples/MicroSaaSCompany/demo.sh --guides
```

```powershell
# Windows
.\examples\MicroSaaSCompany\demo.ps1 --guides
```

Both launchers run `demo.py` and forward the same flags. On macOS, use Terminal and a current Safari or Chrome. If `python3` is Apple's older interpreter, the launcher looks for a newer versioned Python. You can also set `PYTHON` to the full path of your interpreter. For a ZIP checkout without executable permissions, use `sh examples/MicroSaaSCompany/demo.sh --guides`.

The first build restores NuGet packages. Rehearse once before presenting, then use `--no-build` without network access. No Python packages, cloud account or vendor credentials are needed for the default **rehearsal** profile. Omit `--guides` to open the dashboard.

[![PulseMetrics waiting for TechLead sign-off with the real CI receipt visible](../../docs/public/demos/microsaas-portal.png)](../../docs/public/demos/microsaas-portal.webm)

[Watch the one-minute recording](../../docs/public/demos/microsaas-portal.webm) | [Open the walkthrough](https://danielgerlag.github.io/auto-org/micro-saas-company)

## Pick a perspective

Select [Walkthroughs](http://127.0.0.1:4321/#walkthroughs) in the sidebar. **Start with Growth lead** to buy an ad for an existing product and measure the result. No engineering work or release approval is needed for this story.

The six stories are independent, not consecutive chapters. **Your turn** names the person you're playing. When the company is working, just watch. **What happened so far** keeps the earlier steps visible, and the vendor screens and HTTP details are optional.

| Perspective | Audience prompt | What to inspect |
|---|---|---|
| Customer | When can I use the feature I requested? | Request CSV export, review the release, then download a real traffic report. |
| Tech lead | Does passing CI guarantee a safe release? | Compare the two revisions in Forge, arm a failing canary and see why no ads launch. |
| Support engineer | Did the fix work for the customer? | Reproduce the 10,001-row failure, follow the Signal incident, then retry the same download. |
| Founder | Who can move money? | Compare the $49 automatic refund with a $250 decision. Check the ledger after approving or declining. |
| Growth lead | Did the ad pay for itself? | Buy three days of ads. Compare new customers and first payments with a matching company that bought none. |
| Auditor | Is an HTTP 200 proof of payment? | Compare a screened-out request with an authorized refund declined during an outage. Read the receipt. |

**Walkthroughs use real actions, not prerecorded state.** Pause the market and resolve pending work first. A guide opens its own company for all tabs on this portal. Follow the highlighted action, inspect a vendor or open the flight ID in Mission Control. You can decline a decision; nothing approves on your behalf. The guide resumes from the actual outcome after a refresh or restart. **Finish walkthrough** or **Exit guide** restores the original company once work and approvals are clear. Tour scores stay out of run comparisons.

### Measure a campaign

[Watch the ad experiment and live company map (27 seconds)](../../docs/public/demos/microsaas-growth.webm)

In **Growth lead**, choose **Buy ads for $300**. BuildCloud confirms the dashboard is already live. Marketing proposes a headline and Finance prepays AdSphere once. Run each of the three days to watch the buyers arrive. Operations checks the payment balance with Ledgerly at each day's close.

The simulator copies the starting company **before** the purchase. The copy has the same seed, customers, product, prices and organic demand but receives no ads. It never calls a model, posts a real charge or creates an approval. No unrelated product launches run during the comparison. Each side counts only new customers who paid and their first charges. The difference measures extra sales in this simulation, not attribution from clicks alone.

In the default rehearsal, **8** new customers pay **$593** with ads, versus **4** paying **$397** without them. The four extra buyers cost **$75 each**. Their **$196** in first payments leave **$104** of the $300 uncovered. This is first-payment payback, not lifetime profit.

### Watch the company work

Choose **Live messages** or scroll to **Company map** below the story. The map uses the running specification and the appliance's packet stream. Click a message to inspect the sender and recipient. **Tools & checks** adds observed tool, memory and judge traffic. **Replay** highlights the latest request's recent packets locally; it does not send messages, buy another ad or repeat approvals. **Back to live** follows new traffic. The display is scoped to the current run and recent host activity, not a durable audit log.

## Present the launch

For the original release story, choose **Overview → Present** in the [portal](http://127.0.0.1:4321). The map is built in; [Mission Control](http://127.0.0.1:4322/mission) is optional. For this sequence leave the market paused on **Bootstrap**, seed **42**, **Balanced** strategy.

1. **Request CSV export.** The first patch fails the quoted-field test. Engineering reads the failure, revises the PR and submits a different hash. Point out that the customer still has no export and AdSphere has no campaign.
2. **Approve release.** The canary has to finish before Marketing can act. Open the latest vendor call: `FinanceTreasuryActor` prepaid $300 for a three-day campaign. Treasury now holds $1,700. Click a ticket ID to follow the same flight in Mission Control.
3. **Download CSV**, then **Export 10,001 rows**. The larger request exposes a seeded defect. Signal files a real ticket. Approve the fix, then **Retry 10,001 rows**. The repair should not purchase a second campaign.
4. Advance **+1 day**. Compare AdSphere clicks with PayFlow subscriptions and Ledgerly cash. **Request $250 refund** and hold the Founder decision open: no money moves until you approve. Decline to show the other outcome.
5. Exit Presenter view with **Esc**. Open any vendor's **API calls** for the caller, arguments, response, duration, correlation ID and replay marker. **Market simulator** can change demand, competition, pricing, costs, engineering speed and release risk. **Inject event** can force a failed canary, payment outage, API incident or traffic spike.

**Play** advances a day every 12 seconds at 1x. Operations reviews demand, acquisition cost and cash every seventh day. The clock pauses after each 30-day period, on insolvency or when delivery needs attention. Pausing the market doesn't stop in-flight calls or real approval deadlines. Use **New run** after resolving open approvals to compare strategies under the same seed. The seed fixes market draws, not model responses or human decisions.

## Choose a model profile

Add `--provider foundry`, `--provider github` or `--provider openrouter` to the launch command. Set credentials in the shell, never in the repo. Use `--model` and `--judge-model` to match deployments available to you.

| Profile | Configuration | Agent / screening defaults |
|---|---|---|
| `rehearsal` | None | Scripted chat and local screening rules inside the real MAF harness |
| `foundry` | `FOUNDRY_ENDPOINT` and `az login` or `FOUNDRY_API_KEY` | `gpt-5.4-mini` / `Decision-1.1` (native decisions) |
| `github` | `GITHUB_COPILOT_TOKEN` authorized for [Copilot requests](../../docs/copilot.md) | `gpt-4.1` / `gpt-4.1` via a demo-only binary chat classifier |
| `openrouter` | `OPENROUTER_API_KEY` | `openai/gpt-4.1-mini` / `openai/gpt-4.1-nano` (constrained token) |

Live profiles require tool-capable chat-completions models and can incur costs. Use fictional data. There is no silent fallback to rehearsal. The single brand guideline uses local memory, not a separate embedding service. The GitHub profile does not use the Copilot CLI login or require a second provider.

**Ctrl+C** stops both processes. State resumes paused in `.aorg/<profile>-<port>` under this example. `--data-dir` selects an isolated directory, `--port` and `--org-port` move the two loopback listeners, and `--no-open` suppresses the browser. Use one process pair per data directory.

## Where the work happens

- [company.live.aorg](company.live.aorg) defines the gates and messages. [live/](live/) starts the AutoOrg appliance with deferred human decisions. All profiles use the same [HTTP bindings](bindings/aorg.live.toml).
- [world/](world/) hosts Helpdesk, Forge, BuildCloud, Signal, AdSphere, PayFlow and Ledgerly. SQLite commits a vendor mutation, its idempotency receipt and any follow-up delivery together. The portal reads that state, not a reconstruction of the flight log.
- BuildCloud sends a `DeploymentResult` back through ingress. The release gate checks the hash and reads the vendor's actual status before emitting `FeatureShipped`. Marketing gets an ID, not the customer's text. Finance binds Founder approval to the exact payment or ad instruction. Vendors enforce cash limits again at settlement.

The startup checks are **bounded**, not a proof about arbitrary market or vendor behavior. Customer tickets and existing-product ad orders use distinct keys and verification scenarios. To check the blocks for non-vacuous triggers and exercise the full rehearsal from the repository root:

```sh
dotnet run --project src/core/AutoOrg.Cli -- verify examples/MicroSaaSCompany/company.live.aorg --fail-on-vacuity
dotnet build examples/MicroSaaSCompany/live
python -m unittest discover -s examples/MicroSaaSCompany -p test_live.py -v
```

For the optional browser check, install Playwright in a test environment, run `python3 -m playwright install webkit`, then `python3 examples/MicroSaaSCompany/check_walkthroughs.py`. It drives all six guides against a temporary company. On macOS and Linux it launches `demo.sh` from outside the checkout.

## Standalone console examples

The original short, in-process examples share [company.aorg](company.aorg) on **.NET 10 MAF** and **Python 3.12 LangGraph**. They use three fixed inputs and automatic approvals, not the live vendor portal.

### Departments and topology

- **Support & Product (`SupportAgent` + `SupportDeskActor`)**: Screens inbound messages with the System-1 `ScreenInbound` judge before waking any LLM. Holds read access to `Restricted` customer PII (`CustomerPiiStore`). Routes feature requests to Engineering and refund requests to Finance.
- **Engineering (`EngineerAgent` + `ReleaseGateActor`)**: Reads the roadmap, builds a release candidate, runs deterministic `CiRunner.run_tests`, and pauses for a hash-pinned `TechLead` approval before calling `DeployApi.deploy_release` via the post-commit Outbox.
- **Growth Marketing (`MarketingAgent` + `CampaignGateActor`)**: Only receives `FeatureShipped` after Engineering deploys. Has zero access to `CustomerPiiStore`. Screens launch copy with `ScreenLaunchCopy` and requests budget from Finance before launching ads.
- **Finance & Treasury (`FinanceTreasuryActor`)**: Single source of truth for cash balance and approval thresholds. Auto-approves refunds up to `$100` and ad campaigns up to `$500`; pauses for `Founder` approval above those caps and never exceeds available treasury balance.

### Visualizer demos

**Feature request → Engineering → `TechLead` hash-pinned sign-off → Marketing launch:**

![MicroSaaSCompany feature request to launch demo](../../docs/public/demos/microsaas-demo-1.gif)

**Enterprise $250 refund → `FinanceTreasuryActor` → `Founder` approval gate:**

![MicroSaaSCompany enterprise refund Founder gate demo](../../docs/public/demos/microsaas-demo-2.gif)

### Proved company laws

Verified offline via static taint analysis, Z3 SMT, built-in BFS, and external TLA+ TLC:

1. `deny agent(*) -> tool(DeployApi | PaymentApi | AdPlatformApi)`
2. `deny classification(Restricted) ~> external` (customer PII never leaks to Marketing or public channels)
3. `NoDeployWithoutTestsAndTechLead`
4. `MarketingOnlyLaunchesShippedFeatures`
5. `HighRefundRequiresFounder` (> $100)
6. `HighAdSpendRequiresFounder` (> $500)
7. `NeverExceedTreasuryBudget`

### Console commands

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
