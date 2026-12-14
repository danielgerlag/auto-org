---
title: OpenRouter provider
description: Run auto-org model, judge, and embedding calls on OpenRouter across .NET (MAF / aorg-server) and Python (LangGraph / Deep Agents) with no Azure or AWS credentials.
---

# OpenRouter provider

`provider = "openrouter"` routes model, judge, and embedding calls through [OpenRouter's OpenAI-compatible API](https://openrouter.ai/docs/api-reference/overview) (`https://openrouter.ai/api/v1`). The same sealed `OrgBundle` and `bindings/aorg.<env>.toml` run on `aorg`, `aorg-server`, custom `.NET 10` MAF hosts (`AutoOrg.Runtime.OpenRouter`), and `autoorg-langgraph` (including Deep Agents) with zero `.aorg` edits.

You can run an entire org on OpenRouter with no `[foundry]` or `[bedrock]` section, or mix providers tier-by-tier in the same org (for example, `Decision-1.1` on Foundry for judges and `anthropic/claude-sonnet-4.5` on OpenRouter for an agent).

## Bindings

```toml
[openrouter]
api_key = "${OPENROUTER_API_KEY}"          # optional; falls back to OPENROUTER_API_KEY env var
# endpoint = "https://openrouter.ai/api/v1" # optional; falls back to OPENROUTER_BASE_URL
# site_url = "https://example.com"          # optional -> HTTP-Referer attribution header
# app_name = "MyAutoOrg"                    # optional -> X-Title attribution header (default: "auto-org")

[models.tiers."support-llm"]
provider = "openrouter"
protocol = "chat_completions"              # default when provider is openrouter
deployment = "anthropic/claude-sonnet-4.5" # any OpenRouter model slug

[judges.decision_tiers."fast-judge"]
provider = "openrouter"
deployment = "openai/gpt-4.1-nano"
mode = "calibrated_logprobs"               # default; or "constrained_token"
```

## Judges

`OpenRouterJudgeDriver` supports two modes:

- **`calibrated_logprobs` (default):** Requests `max_tokens = 1`, `temperature = 0`, `logprobs = true`, `top_logprobs >= 5` and computes calibrated probabilities for `noul`, `choice`, and `score` questions. If the routed upstream model does not return `logprobs` (for example, Anthropic Claude models on OpenRouter), the driver falls back cleanly to reading the emitted single digit (`0`..`9`) rather than failing.
- **`constrained_token`:** Skips requesting `logprobs` and reads the single-digit response directly (useful when targeting upstream models that reject `logprobs` parameters).

Content-filter / moderation stops fail closed (`noul = 1.0`, last `choice`, highest `score`). Network or HTTP errors return `status = "Uncertain"` with well-typed `choice`/`score` dictionaries and log the error to `[autoorg.openrouter]`.

## Embeddings

OpenRouter exposes an OpenAI-compatible `/api/v1/embeddings` endpoint, so semantic memory backends (`backend = "foundry_embeddings"` or `postgres_vector`) can resolve embeddings from OpenRouter when no Foundry client is configured:

```toml
[memories.KnowledgeBase]
backend = "foundry_embeddings"
deployment = "openai/text-embedding-3-small"
path = "./data/kb.vectors.json"
```

## Deep Agents (Python)

```toml
[models.tiers.builder]
provider = "deepagents"
backend_provider = "openrouter"
deployment = "anthropic/claude-sonnet-4.5"
```

`backend_provider = "openrouter"` constructs a `ChatOpenAI` model pointing at `[openrouter].endpoint` with `OPENROUTER_API_KEY` and your attribution headers (`HTTP-Referer`, `X-Title`).

## Custom .NET hosts

`aorg` and `aorg-server` register `AutoOrg.Runtime.OpenRouter` automatically. In a custom `.NET` host project, reference `AutoOrg.Runtime.OpenRouter` (auto-discovered via `[assembly: OrgModelDriverFactory]`, or call `OpenRouterModelDriver.Register()` explicitly).
