---
title: Amazon Bedrock provider
description: Run auto-org model and judge calls on Amazon Bedrock with the standard AWS credential chain and no Azure identity.
---

# Amazon Bedrock provider

`provider = "bedrock"` sends model and judge calls to the [Amazon Bedrock Converse API](https://docs.aws.amazon.com/bedrock/latest/userguide/conversation-inference.html). The same `OrgBundle` and `bindings/aorg.<env>.toml` work on `aorg-server` (.NET 10, Microsoft Agent Framework) and on `autoorg-langgraph` (Python 3.12, LangGraph and Deep Agents).

Converse is the only Bedrock protocol. It covers Anthropic Claude, Amazon Nova, Meta Llama, and the other Bedrock chat models with the same request shape, including tool use. Streaming is implemented on the .NET `IChatClient` (`GetStreamingResponseAsync` / ConverseStream) and on the Python client (`complete_stream`). The LangGraph tool loop and `aorg-server` agent turns call the unary Converse API, the same way Foundry turns call a non-streaming chat or responses request.

Foundry embeddings (`backend = "foundry_embeddings"`) are unchanged and still need a Foundry endpoint. A Bedrock-only host should bind semantic memory to another backend.

## Bindings

```toml
[bedrock]
region = "us-east-1"          # or "${AWS_REGION}". Falls back to AWS_REGION, AWS_DEFAULT_REGION, BEDROCK_REGION.
# profile = "dev"             # optional shared-credentials profile. Omit on ECS so the task role is used.
# endpoint_url = "https://vpce-....amazonaws.com"  # optional interface endpoint. Or set BEDROCK_ENDPOINT_URL.

[models.tiers.writer]
provider = "bedrock"
protocol = "converse"         # default when provider is bedrock
deployment = "us.amazon.nova-lite-v1:0"   # model id or inference profile id

[judges.decision_tiers.risk]
provider = "bedrock"
deployment = "us.amazon.nova-lite-v1:0"
mode = "constrained_token"    # default when provider is bedrock
```

`deployment` is the same key Foundry uses for a deployment name. For Bedrock it is the model id or the inference profile id (including cross-region profiles such as `us.amazon.nova-lite-v1:0` and application inference profiles).

Amazon Nova (`amazon.nova-lite-v1:0`, `amazon.nova-micro-v1:0`, `amazon.nova-pro-v1:0`, and the `us.` / `eu.` inference profiles) can be invoked as soon as the model is enabled. Anthropic Claude requires the one-time use-case form in the Bedrock console before `InvokeModel` succeeds. Dated Claude ids such as `anthropic.claude-sonnet-4-5-20250929-v1:0` are rejected as Legacy; pick a current inference profile from the console instead of copying an old id.

A judge call that fails (legacy model id, missing IAM permission, use-case form not submitted) returns `status = "Uncertain"` with each question's normal shape (`choice` / `score` dictionaries, not a bare `0.5`). The driver logs the Bedrock exception to stderr (`[autoorg.bedrock]`) and to the `autoorg.bedrock` logger, and the same text is included in the judge flight summary.

Per-call output is capped at 4096 tokens unless the harness passes a smaller `max_tokens` remainder. That cap is the Converse `maxTokens` field Claude requires. The `.aorg` `max_tokens` budget is still enforced across the whole turn.

### Judges

`constrained_token` asks the model for one digit (`temperature = 0`, `maxTokens = 16`) and reads that digit:

| Question | Result |
| :--- | :--- |
| `noul` | `1.0` or `0.0` |
| `choice` | the indexed option, `confidence = 1.0` |
| `score` | the level index, `confidence = 1.0` |

Converse does not return a logprob distribution for every model, so this is a hard assignment inside the domain the proof checker already explores (noul in `[0, 1]`, one declared choice, one score index). It is not Foundry `calibrated_logprobs` (a probability mass) and not `native_decisions` (Microsoft Decision 1.1). Those modes are rejected when `provider = "bedrock"`.

A guardrail or content-filter stop fails closed: noul `1.0`, the last choice, or the highest score index. An unparseable token returns `status = "Uncertain"`.

Choice options and score levels must fit a single digit (at most 10).

### Deep Agents

```toml
[models.tiers.builder]
provider = "deepagents"
backend_provider = "bedrock"
deployment = "us.amazon.nova-pro-v1:0"
```

```bash
pip install 'autoorg-langgraph[bedrock,deepagents]'
```

`backend_provider = "bedrock"` builds a LangChain `ChatBedrockConverse` model. The standard LangGraph loop only needs the `bedrock` extra's `boto3`; Deep Agents also needs `langchain-aws`, which that extra installs.

## Credentials

auto-org does not read an API key. The AWS SDK default chain is used:

1. `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, and optional `AWS_SESSION_TOKEN`
2. the shared credentials file (`~/.aws/credentials`), optionally selected with `[bedrock].profile` or, when profile is omitted, `AWS_PROFILE`
3. the ECS task role (`AWS_CONTAINER_CREDENTIALS_RELATIVE_URI` / `AWS_CONTAINER_CREDENTIALS_FULL_URI`, injected by ECS)
4. the EC2 instance profile (IMDS)

On ECS, set the task role and the region. Do not put access keys in the task definition.

| Variable | When |
| :--- | :--- |
| `AWS_REGION` or `AWS_DEFAULT_REGION` or `BEDROCK_REGION` | Region, if `[bedrock].region` is omitted |
| `AWS_PROFILE` | Named profile when `[bedrock].profile` is omitted. Leave unset on ECS |
| `BEDROCK_ENDPOINT_URL` | Custom or VPC endpoint, if `[bedrock].endpoint_url` is omitted |
| `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_SESSION_TOKEN` | Only when you are not using a role or profile |

`[foundry].endpoint` and `az login` are not required when every model tier and judge tier is `bedrock` and no memory uses `foundry_embeddings`.

## IAM

Attach this policy to the ECS task role (or the instance profile). Converse is authorized as `bedrock:InvokeModel`. ConverseStream is `bedrock:InvokeModelWithResponseStream`.

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Sid": "BedrockConverse",
      "Effect": "Allow",
      "Action": [
        "bedrock:InvokeModel",
        "bedrock:InvokeModelWithResponseStream"
      ],
      "Resource": [
        "arn:aws:bedrock:*::foundation-model/*",
        "arn:aws:bedrock:*:*:inference-profile/*",
        "arn:aws:bedrock:*:*:application-inference-profile/*"
      ]
    }
  ]
}
```

Narrow the resource ARNs to the model ids and inference profiles you actually call. Cross-region inference profiles need both the inference profile ARN and the underlying foundation-model ARNs, which the statements above allow.

Anthropic and other third-party models in a new account also need a one-time Marketplace subscription on the caller:

```json
{
  "Sid": "BedrockMarketplaceSubscription",
  "Effect": "Allow",
  "Action": [
    "aws-marketplace:ViewSubscriptions",
    "aws-marketplace:Subscribe"
  ],
  "Resource": "*"
}
```

Enable the model in the Bedrock console for the task's region before the first call. `bedrock:GetInferenceProfile` is not required to invoke a profile.

## Proof policy

Provider, model id, and region live in the bindings file. They are not part of `contract_sha256` or `law_sha256`. A sealed bundle stays valid under `ProofPolicy.DevBfs` and `ProofPolicy.StrictFormal` when you switch a tier from Foundry to Bedrock. The checker treats the agent as demonic within its `emits` schema and the judge as any value in its declared domain, so a hard 0/1 noul is inside the proof, not a new proof obligation. Re-seal only when the `.aorg` source changes.

## Packages

The .NET driver is the `AutoOrg.Runtime.Bedrock` package (`AWSSDK.BedrockRuntime`). It does not reference `AutoOrg.Runtime.Foundry`. Provider-neutral types (`OrgRuntimeConfig`, stores, ingress, tools) live in `AutoOrg.Runtime` under `namespace AutoOrg.Runtime`. The MAF host (`AutoOrg.Runtime.Maf`) only sees `IOrgModelDriver`. `aorg-server` calls `FoundryModelDriver.Register()` and `BedrockModelDriver.Register()`; a Bedrock-only host registers Bedrock alone. A host that registers nothing gets every driver whose `AutoOrg.Runtime.*` assembly sits next to the app, so the examples need no registration call. The engine fails at construction when a tier the bundle uses has no driver. `[foundry]` and `[bedrock]` are opaque provider sections on `OrgRuntimeConfig`.

On Python, `autoorg.agent_runner.LangGraphAgentRunner` owns the LangGraph loop and compaction routing. `foundry_drivers` and `bedrock_drivers` do not import each other. `resolve_model_provider` (in `autoorg-core`) decides which vendor serves a tier: omitted `provider` is Foundry, and `deepagents` uses `backend_provider`. boto3 is imported only when a tier or judge uses Bedrock.

```bash
pip install 'autoorg-langgraph[bedrock]'
```
