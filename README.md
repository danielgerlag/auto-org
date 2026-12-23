# auto-org (`.aorg`)

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./assets/icons/auto-org-icon-dark.svg">
    <source media="(prefers-color-scheme: light)" srcset="./assets/icons/auto-org-icon-light.svg">
    <img src="./assets/icons/auto-org-icon-dark-256.png" alt="auto-org" width="128" height="128">
  </picture>
</p>

> **Prompting is advice. Topology is law.**

[![Docs](https://img.shields.io/badge/docs-danielgerlag.github.io%2Fauto--org-38bdf8)](https://danielgerlag.github.io/auto-org/)
[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/danielgerlag/auto-org)
[![NuGet](https://img.shields.io/badge/NuGet-AutoOrg.Cli-004880)](https://www.nuget.org/packages/AutoOrg.Cli)
[![PyPI](https://img.shields.io/badge/PyPI-autoorg--langgraph-3775A9)](https://pypi.org/project/autoorg-langgraph/)

**An AI agent can recommend a refund. It cannot issue one without the required approval.**

`auto-org` separates organizational rules (tool permissions, human approval gates, memory compartments, and state invariants) from prompts and application code. Write the rules in one `.aorg` file, verify them offline before spending an LLM token, and run the same compiled bundle (`*.orgir.json`) on `aorg-server`, `.NET 10` (MAF / Orleans), or `Python 3.12` (LangGraph / Deep Agents).

![SimpleSupportDesk flow: CustomerTicket through ScreenTicket judge, SupportAgent, RefundGateActor, Manager approval gate, and PaymentApi outbox](./docs/public/diagrams/support-desk-flow.svg)

## What `.aorg` looks like

![Syntax-highlighted desk.aorg snippet showing FinancialControls policy, RefundTier decision table, and SupportGuarantees verification block](./docs/public/diagrams/aorg-snippet.svg)

*Excerpt from [`examples/SimpleSupportDesk/desk.aorg`](./examples/SimpleSupportDesk/desk.aorg).*

**Updating an existing spec?** The source grammar has changed. The `org` or `lib` header now applies to the whole file. See the [migration checklist](./docs/language.md#updating-existing-specs) for declarations, handlers, and proofs. Use a CLI built from the same revision as your examples.

## Try it in your browser (no install)

**[Break an approval gate in the playground →](https://danielgerlag.github.io/auto-org/#try-it)** Send a scripted agent a $10,000 refund request and watch the gate hold it for approval. Then weaken the rule, inspect the verifier's counterexample, and repair it. Every result is recorded from real `aorg verify` and `aorg replay` runs of [`examples/RefundPlayground`](./examples/RefundPlayground/README.md).

## Quick start (offline, no API keys)

The examples on `main` use the newest grammar, which can be ahead of the latest release. Run them with a CLI built from the same clone (requires the [`.NET 10 SDK`](https://dotnet.microsoft.com/download)):

```bash
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org

# Verify a 45-line zero-LLM expense checker (static checks + SMT + BFS)
dotnet run --project src/core/AutoOrg.Cli -- verify examples/learning-curve/01-hello-actor.aorg

# Run an interactive human approval gate in the browser at http://127.0.0.1:5180
dotnet run --project src/core/AutoOrg.Cli -- viz examples/learning-curve/02-human-gate.aorg --mock-tools --port 5180
```

To get a standalone `aorg` that matches this clone, build it with `dotnet publish` ([Installing, Option A](https://danielgerlag.github.io/auto-org/installing#option-a-standalone-binary-built-from-your-clone)). With a released `aorg` (standalone binary from [GitHub Releases](https://github.com/danielgerlag/auto-org/releases) or `dotnet tool install -g AutoOrg.Cli --prerelease`; see [Installing](https://danielgerlag.github.io/auto-org/installing)), clone the examples from the matching release tag instead, for example `git clone --branch v0.1.0-preview.10 https://github.com/danielgerlag/auto-org.git` for `aorg` `0.1.0-preview.10`, and run the same commands with `aorg`.

Running pre-compiled bundles in Python requires no `.NET SDK`:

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

- **Start:** [Overview](https://danielgerlag.github.io/auto-org/overview) · [Installing](https://danielgerlag.github.io/auto-org/installing) · [Language Basics](https://danielgerlag.github.io/auto-org/language-tutorial) · [Verification Walkthrough](https://danielgerlag.github.io/auto-org/verification-walkthrough) · [Running with `aorg-server`](https://danielgerlag.github.io/auto-org/server-tutorial)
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
