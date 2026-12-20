---
title: GitHub Copilot
description: Configure GitHub Copilot models for .NET and Python agents.
---

# GitHub Copilot models

Use `provider = "github_copilot"` to run agents on models available through your
Copilot account, including Claude and GPT models. Your .NET or Python runtime
continues to manage the agent's tools and conversation.

To run agents with the Copilot SDK instead, see the
[Copilot SDK configuration](/maf-guide#use-the-github-copilot-sdk-provider-copilot-sdk).

## Install the provider

For Python, install `autoorg-langgraph`:

```bash
pip install --pre autoorg-langgraph
```

For .NET, add the provider package:

```bash
dotnet add package AutoOrg.Runtime.GitHubCopilot --prerelease
```

Register the provider before you create the host:

```csharp
using AutoOrg.Runtime.GitHubCopilot;

GitHubCopilotModelDriver.Register();
```

If you use the CLI or server, skip registration. Both include the provider.

## Configure credentials and a model

Set `GITHUB_COPILOT_TOKEN` to a GitHub token authorized for Copilot requests.
For a custom GitHub App, grant the Copilot Requests permission and approve the
installation. Keep the token in an environment variable or your secret store,
not in a checked-in file.

Add these settings to your bindings file. Replace `coding-frontier` with the
model tier declared by your `.aorg` agent:

```toml
[github_copilot]
api_key = "${GITHUB_COPILOT_TOKEN}"

[models.tiers."coding-frontier"]
provider = "github_copilot"
deployment = "claude-haiku-5.5"
protocol = "chat_completions"
```

Run your org with this bindings file using your usual CLI or application entry
point. You do not need a Foundry endpoint.

The provider reads the supplied token. It does not sign you in through the
Copilot CLI or refresh expired credentials.

If your account requires a different API host, set `[github_copilot].endpoint`.
The default is `https://api.githubcopilot.com`, without a `/v1` suffix.
If your token requires a different integration ID, set
`[github_copilot].integration_id`. The default is `copilot-developer-cli`.

## Choose a model

Set `deployment` to a model available to your Copilot account. Use
`protocol = "chat_completions"` for Claude models and `gpt-4.1`.

For models that use Responses, such as `gpt-5.3-codex` or `gpt-5.4-nano`, change
the tier to:

```toml
[models.tiers."coding-frontier"]
provider = "github_copilot"
deployment = "gpt-5.3-codex"
protocol = "responses"
reasoning_effort = "medium"
```

Set `reasoning_effort` only when the model supports it. In .NET, use `none`,
`minimal`, `low`, `medium`, or `high`. Responses also accepts `xhigh` and `max`.

Use another provider for judge decision tiers and embeddings.

## Use Copilot models with Python Deep Agents

Install `autoorg-langgraph[deepagents]`, then select Copilot as the model backend:

```toml
[models.tiers."coding-frontier"]
provider = "deepagents"
backend_provider = "github_copilot"
deployment = "claude-haiku-5.5"
protocol = "chat_completions"
```

Keep the same `[github_copilot]` credentials.

## Using in GitHub Codespaces

The default repo-scoped `GITHUB_TOKEN` injected into a GitHub Codespace does **not** carry the Copilot inference scope. To run demos with GitHub Copilot inside a Codespace without configuring Azure, AWS, or GCP:

- **For `provider = "github_copilot"` (or `MicroSaaSCompany/demo.sh --provider github`):** Set a `GITHUB_COPILOT_TOKEN` with Copilot Requests permission as a **Codespaces Secret** (prompted automatically by `.devcontainer/devcontainer.json`).
- **For `provider = "copilot_sdk"` (e.g. `SecurityScanner` with `bindings/aorg.copilot-hosted.toml`):** Run `gh auth login` once in the Codespace terminal so `use_logged_in_user = true` uses your signed-in Copilot account. `provider = "copilot_sdk"` also supports `judge` decision tiers with `mode = "constrained_token"` (single-digit `noul`, `choice`, and `score` verdicts via a zero-tool Copilot session), so specs with judges can run 100% on Copilot SDK without Foundry.

