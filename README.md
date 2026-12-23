# auto-org (`.aorg`)

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./assets/icons/auto-org-icon-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="./assets/icons/auto-org-icon-light.svg">
    <img src="./assets/icons/auto-org-icon-dark-256.png" alt="auto-org" width="128" height="128">
  </picture>
</p>

> **Program an autonomous organization.**

[![Docs](https://img.shields.io/badge/docs-danielgerlag.github.io%2Fauto--org-38bdf8)](https://danielgerlag.github.io/auto-org/)
[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/danielgerlag/auto-org)
[![NuGet](https://img.shields.io/badge/NuGet-AutoOrg.Cli-004880)](https://www.nuget.org/packages/AutoOrg.Cli)
[![PyPI](https://img.shields.io/badge/PyPI-autoorg--langgraph-3775A9)](https://pypi.org/project/autoorg-langgraph/)

Define how AI agents, stateful actors, and people work together in `.aorg`. Give them tools and memory, verify their behavior offline, and follow each request in Mission Control.

**[Get started](https://danielgerlag.github.io/auto-org/overview)** · [Explore a working software company](https://danielgerlag.github.io/auto-org/micro-saas-company)

In [PulseMetrics](./examples/MicroSaaSCompany/README.md), a customer asks for CSV export. Support briefs Engineering, an agent prepares a patch, and a tech lead reviews the tested build. Once the feature goes live, Marketing can ask Finance to fund a campaign.

[![PulseMetrics activity replay showing messages across Support, Engineering, Growth Marketing, Finance, and Operations](./docs/public/demos/whole-company.gif)](https://danielgerlag.github.io/auto-org/micro-saas-company)

## What `.aorg` looks like

When Support sends a ticket summary, the release actor opens a work order for the engineering agent:

```aorg
on t: TicketBrief from SupportDeskActor {
  require revision == 0
  brief = t.summary
  revision = 1
  emit WorkOrder(ticket_id, brief, revision) -> EngineerAgent
}
```

See the [full organization](./examples/MicroSaaSCompany/company.live.aorg). The same compiled bundle (`*.orgir.json`) runs on `aorg-server`, .NET, or Python.

## Try it in your browser (no install)

**[Break an approval gate in the playground →](https://danielgerlag.github.io/auto-org/#try-it)** Send a scripted agent a $10,000 refund request and watch the gate hold it for approval. Then weaken the rule, inspect the verifier's counterexample, and repair it. Every result is recorded from real `aorg verify` and `aorg replay` runs of [`examples/RefundPlayground`](./examples/RefundPlayground/README.md).

## Quick start (offline, no API keys)

[Install the CLI](https://danielgerlag.github.io/auto-org/installing#aorg-cli), then follow [Language Basics](https://danielgerlag.github.io/auto-org/language-tutorial) to build `refund.aorg` one block at a time. Verify it and run it with mock payments:

```bash
aorg verify refund.aorg
aorg viz refund.aorg --mock-tools --port 5180
```

Open [Mission Control](http://127.0.0.1:5180/mission/) to approve a refund. Then [break the rule and inspect the counterexample](https://danielgerlag.github.io/auto-org/verification-walkthrough).

## Run other examples from a clone

```bash
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org
```

Examples on `main` can use commands or `.aorg` syntax newer than the latest release. With a released `aorg` CLI, check out the matching release tag before running examples from the repository. For unreleased examples, install the CLI from `main` instead.

Running a pre-compiled bundle in Python requires no .NET SDK:

```bash
pip install --pre autoorg-langgraph
python examples/ExternContractGate/langgraph/app.py
```

## Put one workflow under review

| Goal | Start here |
| --- | --- |
| Give an existing agent access to the expense workflow, not the payout tool | [Expose a verified input over MCP](https://danielgerlag.github.io/auto-org/server#_9-verified-workflows-as-mcp-tools-mcp-server) |
| Approve a release, see the product change and trace the first ad purchase across seven simulated vendors | [Run PulseMetrics locally, no model key required](./examples/MicroSaaSCompany/README.md) |
| Find out what a pull request allows that the old rules forbade | [`aorg diff --impact`](https://danielgerlag.github.io/auto-org/cli#behavioral-policy-diffs) |
| Try a different rule on recorded traffic without making new tool or model calls | [Mission Control → What if](https://danielgerlag.github.io/auto-org/observability#counterfactual-replay-in-mission-control-what-if) |
| Propose a better route, preserve the original guarantees and require signed approval | [Offline redesign example](./examples/RefundDeskRedesign/README.md) |

## Runtimes and providers

- **Hosts:** No-code [`aorg-server`](https://danielgerlag.github.io/auto-org/server) with Mission Control UI, [`.NET 10` (MAF & Orleans)](https://danielgerlag.github.io/auto-org/maf-guide), and [`Python 3.12` (LangGraph & Deep Agents)](https://danielgerlag.github.io/auto-org/langgraph-guide).
- **Model providers:** [Microsoft Foundry](https://danielgerlag.github.io/auto-org/foundry), [OpenRouter](https://danielgerlag.github.io/auto-org/openrouter), [Amazon Bedrock](https://danielgerlag.github.io/auto-org/bedrock), [Google Vertex AI](https://danielgerlag.github.io/auto-org/vertex), and [GitHub Copilot](https://danielgerlag.github.io/auto-org/copilot), configured in `bindings/aorg.<env>.toml` with no `.aorg` changes.
- **Sandboxes:** [Local directory, Docker, Kubernetes (`agent-sandbox`), and Azure Container Apps](https://danielgerlag.github.io/auto-org/sandboxes) with zero-secret egress credential injection.
- **Coding-agent skills:** Install `auto-org-author` and `auto-org-implement` with `aorg skill install` (offline, version-matched) or `npx skills add danielgerlag/auto-org` ([Installing](https://danielgerlag.github.io/auto-org/installing#install-coding-agent-skills)).

## Documentation

Full documentation lives at **[danielgerlag.github.io/auto-org](https://danielgerlag.github.io/auto-org/)**:

- **Start:** [Overview](https://danielgerlag.github.io/auto-org/overview) · [Core concepts](https://danielgerlag.github.io/auto-org/core-concepts) · [Installing](https://danielgerlag.github.io/auto-org/installing) · [Language Basics](https://danielgerlag.github.io/auto-org/language-tutorial) · [Verification Walkthrough](https://danielgerlag.github.io/auto-org/verification-walkthrough) · [Running with `aorg-server`](https://danielgerlag.github.io/auto-org/server-tutorial)
- **Examples:** [All Examples](https://danielgerlag.github.io/auto-org/examples) · [6-Level Learning Curve](https://danielgerlag.github.io/auto-org/learning-curve) · [Live Treasury Bank](https://danielgerlag.github.io/auto-org/live-treasury-bank) · [MicroSaaS Company](https://danielgerlag.github.io/auto-org/micro-saas-company) · [Memory Compartments](https://danielgerlag.github.io/auto-org/memory-compartments) · [SLA Reminder Desk](https://danielgerlag.github.io/auto-org/sla-reminder-desk) · [GitHub Software Factory](https://danielgerlag.github.io/auto-org/github-factory-tutorial) · [Self-Learning Loop](https://danielgerlag.github.io/auto-org/self-learning-tutorial)
- **Reference:** [Language Reference](https://danielgerlag.github.io/auto-org/language) · [Tool Libraries & MCP](https://danielgerlag.github.io/auto-org/tool-libraries) · [Formal Verification](https://danielgerlag.github.io/auto-org/verification) · [Runtimes](https://danielgerlag.github.io/auto-org/runtimes) · [CLI](https://danielgerlag.github.io/auto-org/cli) · [VS Code Extension](https://danielgerlag.github.io/auto-org/vscode-extension)
- **Deployment:** [AWS](https://danielgerlag.github.io/auto-org/deploy-aws) · [Azure](https://danielgerlag.github.io/auto-org/deploy-azure) · [Google Cloud](https://danielgerlag.github.io/auto-org/deploy-gcp) · [Kubernetes](https://danielgerlag.github.io/auto-org/deploy-kubernetes) · [Custom SDK Apps](https://danielgerlag.github.io/auto-org/deploy-sdk)

## Development

```bash
# .NET 10 test suite (run `mise install` once for local TLA+ TLC tests)
dotnet test AutoOrg.slnx

# Python 3.12 test suite
cd src/langgraph && python3.12 -m venv .venv && .venv/bin/pip install -e ".[dev,deepagents]" && .venv/bin/pytest -v

# Local docs preview
cd docs && npm install && npm run docs:dev
```
