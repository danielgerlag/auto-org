# Mission Control Showcase (Multi-Org, Multi-Domain Traffic Generator)

Deploys three multi-domain organizations to the AutoOrg Control Plane and drives concurrent traffic across actors, AI agents, judges, decisions, tools, memories, and human approval gates.

## Organizations

| Org ID | Domains | Highlights |
| --- | --- | --- |
| `commerce-platform` | `Intake`, `RiskAndCompliance`, `Fulfillment`, `SupportAndBilling` | 10 actors, 4 agents, 2 judges, 2 decisions, 4 tools, 3 roles, 3 memories |
| `incident-response` | `Triage`, `Remediation`, `Postmortem` | 6 actors, 3 agents, 1 judge, 1 decision, 3 tools, 2 roles, 2 memories |
| `treasury-ops` | `Origination`, `Screening`, `Settlement` | 5 actors, 1 agent, 1 judge, 1 decision, 3 tools, 2 roles, 2 memories |

## Quickstart

1. Start the Control Plane server with mock tools and Mission Control enabled:

```sh
dotnet run --project src/maf/AutoOrg.Server -- \
  --mode api \
  --registry-dir /tmp/aorg-showcase-registry \
  --mock-tools \
  --ui \
  --port 8080
```

2. Deploy all three orgs and start generating traffic:

```sh
node examples/MissionControlShowcase/traffic.mjs --rate 40 --concurrency 24
```

For heavier load:

```sh
node examples/MissionControlShowcase/traffic.mjs --rate 250 --concurrency 64 --duration 30
```

3. Open **Mission Control** at `http://127.0.0.1:8080/mission` and explore:
   - **Overview**: switch across `commerce-platform`, `incident-response`, and `treasury-ops`.
   - **Live Map**: toggle **Type** vs **Domain** grouping, switch overlays (**Traffic**, **Latency**, **Cost**), click any actor to inspect **Keyed instances** and **Recent executions**.
   - **Recorded flights**: sort by **Slowest first** or **Most failures**, then replay on the map or export video.
   - **Flight recorder**: inspect the span / model / execution / queue-wait breakdown and per-step waterfall.
   - **Inbox**: approve or reject live pending gates across roles (`FinanceDirector`, `ComplianceOfficer`, `SupportLead`, `OnCallLead`, `SreDirector`, `TreasuryApprover`, `RiskCommittee`).
