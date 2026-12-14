---
title: GitHub Copilot
description: Use GitHub Copilot models inside the MAF and LangGraph harnesses.
---

# GitHub Copilot models

`provider = "github_copilot"` makes direct model requests to Copilot's inference
endpoint. **MAF or LangGraph remains the agent harness**: it supplies instructions,
executes scoped tools, enforces turn/token limits, and manages thread history.
No Copilot SDK session, CLI process, or additional autonomous agent is involved.

This is separate from the existing .NET `provider = "copilot_sdk"`, which runs
the **Copilot agent harness** and uses `[copilot]` settings. Those bindings are
unchanged. Neither provider is GitHub Models (`models.github.ai`).

## Installation

Python includes the direct provider in `autoorg-langgraph`; no extra is needed.

.NET applications reference `AutoOrg.Runtime.GitHubCopilot` and register it:

```csharp
using AutoOrg.Runtime.GitHubCopilot;

GitHubCopilotModelDriver.Register();
```

The CLI and server register it automatically.

## Bindings

```toml
[github_copilot]
api_key = "${GITHUB_COPILOT_TOKEN}"
# endpoint = "https://api.githubcopilot.com"
# integration_id = "copilot-developer-cli"

[models.tiers."coding-frontier"]
provider = "github_copilot"
deployment = "gpt-4.1"
protocol = "chat_completions"
```

Use the tier declared by your `.aorg` agent and a model available to your account.
For a model requiring the Responses API (including Codex models), set
`protocol = "responses"`. Optional `reasoning_effort` must be supported by that
model. Both protocols return native tool-call proposals to the runtime.
The .NET driver accepts `none`, `minimal`, `low`, `medium`, and `high`;
Responses also accepts `xhigh` and `max`.

Authentication requires an **explicit Copilot-authorized bearer token**, supplied
through `[github_copilot].api_key` or `GITHUB_COPILOT_TOKEN`. An arbitrary GitHub
PAT or GitHub Models credential is not sufficient. For a custom GitHub App,
the token must have Copilot Requests permission and the required installation
approval. The `integration_id` must match an integration accepted for that token.
No device-login flow or automatic CLI credential extraction is performed.
Keep tokens out of checked-in files.

The default endpoint has no `/v1` suffix. Set `endpoint` explicitly when your
account requires another Copilot inference host or you operate a compatible
gateway. Requests use bearer authorization and identify themselves as
agent-initiated (`X-Initiator: agent`); subscription policies and quotas apply.
This integration uses Copilot's inference surface, which can change independently
of the OpenAI SDK. HTTP/authentication errors propagate; there is no fallback to
another provider. An expired token must be replaced by its issuer; this provider
does not refresh tokens.

## Capabilities and limits

- Supports OpenAI-compatible Chat Completions and Responses model endpoints.
  Select a model supporting the configured wire protocol; Anthropic-native
  `/messages` and other provider-specific endpoints are not implemented.
- Summarizer tiers can use `github_copilot`, independently of the agent's provider.
- Python Deep Agents can use `provider = "deepagents"` with
  `backend_provider = "github_copilot"`; Deep Agents remains the harness.
- Judges and embeddings must use a separate supported provider.
- `allow_builtin_tools` and `system_message_mode` are not direct-model settings
  and are rejected for `provider = "github_copilot"`. Deep Agents retains its own
  `allow_builtin_tools` policy when using Copilot as its model backend.
- Token ceilings react to reported usage, not prepaid subscription billing caps.

Live inference has been verified against `api.githubcopilot.com` on both
runtimes: `gpt-4.1` with Chat Completions and `gpt-5.4-nano` with Responses.
Each runtime executed a local tool once, sent its result back to the model,
verified the final answer against that result, recorded token usage, and saved
thread/session state. Model access remains account-dependent. The API rejects
`gpt-4.1` on Responses; choose a model advertising the configured endpoint.
