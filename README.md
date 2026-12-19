# auto-org (`.aorg`)

> **Prompting is advice. Topology is law.**

[![Docs](https://img.shields.io/badge/docs-danielgerlag.github.io%2Fauto--org-38bdf8)](https://danielgerlag.github.io/auto-org/)
[![NuGet](https://img.shields.io/badge/NuGet-AutoOrg.Cli-004880)](https://www.nuget.org/packages/AutoOrg.Cli)
[![PyPI](https://img.shields.io/badge/PyPI-autoorg--langgraph-3775A9)](https://pypi.org/project/autoorg-langgraph/)

**An AI agent can recommend a refund. It cannot issue one without the required approval.**

`auto-org` separates organizational rules (tool permissions, human approval gates, memory compartments, and state invariants) from prompts and application code. Write the rules in one `.aorg` file, verify them offline before spending an LLM token, and run the same compiled bundle (`*.orgir.json`) on `aorg-server`, `.NET 10` (MAF / Orleans), or `Python 3.12` (LangGraph / Deep Agents).

## What `.aorg` looks like

```aorg
// Statically blocks every AI agent from calling PaymentApi directly
policy FinancialControls {
  deny agent(*) -> tool(PaymentApi)
}

// Pure deterministic routing table (completeness proved by SMT)
decision RefundTier(usd: Int) -> Str by table(first) {
  when usd <= 0   => "ReplyOnly"
  when usd <= 100 => "AutoPay"
  when true       => "NeedsManager"
}

// Checked offline assuming SupportAgent can emit any valid message (even if prompt-injected)
verify SupportGuarantees {
  bounds { Id: {"T1"} refund_usd: {0, 40, 250} MaxMailboxes: {4} MaxAgentSteps: {2} }
  world_emit Customer : CustomerTicket -> RefundGateActor
  effect RefundRequiresApproval:
    always on PaymentApi.issue_refund(ticket_id, amount_usd) from RefundGateActor:
      amount_usd > 100 implies approved_by(Manager, ticket_id, amount_usd)
  effect OneRefundPerTicket:
    at_most_once on PaymentApi.issue_refund(ticket_id, amount_usd) from RefundGateActor by ticket_id
}
```

## Quick start (offline, no API keys)

Install the `aorg` CLI (standalone binary from [GitHub Releases](https://github.com/danielgerlag/auto-org/releases) or `dotnet tool install -g AutoOrg.Cli --prerelease`; see [Installing](https://danielgerlag.github.io/auto-org/installing)), then verify and run a zero-LLM example:

```bash
git clone https://github.com/danielgerlag/auto-org.git
cd auto-org

# Verify a 45-line zero-LLM expense checker (static checks + SMT + BFS)
aorg verify examples/learning-curve/01-hello-actor.aorg

# Run an interactive human approval gate in the browser at http://127.0.0.1:5180
aorg viz examples/learning-curve/02-human-gate.aorg --mock-tools --port 5180
```

Running pre-compiled bundles in Python requires no `.NET SDK`:

```bash
pip install --pre autoorg-langgraph
python examples/ExternContractGate/langgraph/app.py
```

## Runtimes and providers

- **Hosts:** No-code [`aorg-server`](https://danielgerlag.github.io/auto-org/server) with Mission Control UI, [`.NET 10` (MAF & Orleans)](https://danielgerlag.github.io/auto-org/maf-guide), and [`Python 3.12` (LangGraph & Deep Agents)](https://danielgerlag.github.io/auto-org/langgraph-guide).
- **Model providers:** [OpenRouter](https://danielgerlag.github.io/auto-org/openrouter), [Amazon Bedrock](https://danielgerlag.github.io/auto-org/bedrock), [Google Vertex AI](https://danielgerlag.github.io/auto-org/vertex), [GitHub Copilot](https://danielgerlag.github.io/auto-org/copilot), and Microsoft Foundry, configured in `bindings/aorg.<env>.toml` with no `.aorg` changes.
- **Sandboxes:** [Local directory, Docker, Kubernetes (`agent-sandbox`), and Azure Container Apps](https://danielgerlag.github.io/auto-org/sandboxes) with zero-secret egress credential injection.

## Documentation

Full documentation lives at **[danielgerlag.github.io/auto-org](https://danielgerlag.github.io/auto-org/)**:

- **Start:** [Overview](https://danielgerlag.github.io/auto-org/overview) · [Installing](https://danielgerlag.github.io/auto-org/installing) · [Language Basics](https://danielgerlag.github.io/auto-org/language-tutorial) · [Verification Walkthrough](https://danielgerlag.github.io/auto-org/verification-walkthrough) · [Running with `aorg-server`](https://danielgerlag.github.io/auto-org/server-tutorial)
- **Examples:** [All Examples](https://danielgerlag.github.io/auto-org/examples) · [6-Level Learning Curve](https://danielgerlag.github.io/auto-org/learning-curve) · [Live Treasury Bank](https://danielgerlag.github.io/auto-org/live-treasury-bank) · [MicroSaaS Company](https://danielgerlag.github.io/auto-org/micro-saas-company) · [Memory Compartments](https://danielgerlag.github.io/auto-org/memory-compartments) · [GitHub Software Factory](https://danielgerlag.github.io/auto-org/github-factory-tutorial) · [Self-Learning Loop](https://danielgerlag.github.io/auto-org/self-learning-tutorial)
- **Reference:** [Language Reference](https://danielgerlag.github.io/auto-org/language) · [Formal Verification](https://danielgerlag.github.io/auto-org/verification) · [Runtimes](https://danielgerlag.github.io/auto-org/runtimes) · [CLI](https://danielgerlag.github.io/auto-org/cli) · [VS Code Extension](https://danielgerlag.github.io/auto-org/vscode-extension)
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
