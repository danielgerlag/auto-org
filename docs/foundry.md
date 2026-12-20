---
title: Microsoft Foundry provider
description: Run auto-org model, System-1 judge, and embedding calls on Microsoft Foundry across .NET (MAF / aorg-server / Copilot SDK BYOK) and Python (LangGraph / Deep Agents).
---

# Microsoft Foundry provider

`provider = "foundry"` (the default when `provider` is omitted) routes model, System-1 judge, and embedding calls through your [Microsoft Foundry](https://ai.azure.com/) resource (`<endpoint>/openai/v1`). The same sealed `OrgBundle` and `bindings/aorg.<env>.toml` run on `aorg`, `aorg-server`, custom `.NET 10` MAF hosts (`AutoOrg.Runtime.Foundry`), and `autoorg-langgraph` (including Deep Agents) with zero `.aorg` edits.

You can run an entire org on Foundry or mix Foundry with other providers tier-by-tier (for example, `Decision-1.1` on Foundry for fast System-1 judges alongside Bedrock, OpenRouter, Vertex AI, or GitHub Copilot for generative agents).

## Authentication

- **Entra ID (recommended):** Sign in locally with `az login` (or use Managed Identity on Azure Container Apps / AKS). Set only `FOUNDRY_ENDPOINT` in `.env` or your environment; both `.NET` (`DefaultAzureCredential`) and `Python` (`azure-identity`) acquire scoped tokens for `https://cognitiveservices.azure.com/.default` automatically.
- **Resource API key:** Set `FOUNDRY_API_KEY` and `FOUNDRY_ENDPOINT` together in the process environment. For trusted local binding files, `[foundry].api_key` takes precedence and is paired with `[foundry].endpoint`. The `.NET` control plane rejects `[foundry].api_key` and `FOUNDRY_API_KEY` references in uploaded org bindings—configure both as server environment variables instead.

## Bindings

```toml
[foundry]
endpoint = "${FOUNDRY_ENDPOINT}"
# api_key = "${FOUNDRY_API_KEY}"        # optional; omit when using Entra ID (`az login` / Managed Identity)

[models.tiers."builder-llm"]
provider = "foundry"
deployment = "gpt-6.2-sol"              # your Foundry deployment name
protocol = "responses"                  # "chat_completions" or "responses"

[models.tiers."reviewer-llm"]
provider = "foundry"
deployment = "DeepSeek-V4-Flash"        # e.g. DeepSeek-V4-Flash, Kimi-K3.1-Pro, gpt-5.4-mini
protocol = "chat_completions"

[judges.decision_tiers."fast-judge"]
provider = "foundry"
deployment = "Decision-1.1"
mode = "native_decisions"               # or "calibrated_logprobs"
```

## Protocols

- **`chat_completions`:** Standard OpenAI-compatible Chat Completions (`/openai/v1/chat/completions`), used by `gpt-5.4-mini`, `DeepSeek-V4-Flash`, `Kimi-K3.1-Pro`, and most Foundry catalog models.
- **`responses`:** OpenAI Responses API (`/openai/v1/responses`), supporting reasoning models (`reasoning_effort`) and server-side tool/response items.

## Judges

`FoundryJudgeDriver` supports two System-1 screening modes:

- **`native_decisions`:** Calls Foundry's native Decision API (`Decision-1.1`) for low-latency structured `noul`, `choice`, and `score` judgments without text generation.
- **`calibrated_logprobs`:** Requests `max_tokens = 1`, `temperature = 0`, `logprobs = true` on a small chat model (e.g. `gpt-4.1-nano`) and computes calibrated probabilities from token log-probabilities.

## Embeddings

Semantic memory stores (`backend = "foundry_embeddings"` or `postgres_vector`) resolve embeddings from your `[foundry]` endpoint using any deployed embedding model:

```toml
[memories.BrandGuidelines]
backend = "foundry_embeddings"
deployment = "text-embedding-3-small"
path = "./data/brand-guidelines.vectors.json"
```

## Harnesses (Copilot SDK BYOK & Deep Agents)

Both agent harnesses can run your Foundry deployments directly via `backend_provider = "foundry"` with Entra ID or API key auth:

```toml
# .NET MAF / aorg-server — GitHub Copilot SDK harness backed by Foundry
[models.tiers."kimi-scanner"]
provider = "copilot_sdk"
backend_provider = "foundry"
deployment = "Kimi-K3.1-Pro"
protocol = "chat_completions"

# Python LangGraph — LangChain Deep Agents harness backed by Foundry
[models.tiers."deepseek-scanner"]
provider = "deepagents"
backend_provider = "foundry"
deployment = "DeepSeek-V4-Flash"
protocol = "chat_completions"
```
