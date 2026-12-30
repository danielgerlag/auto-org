---
title: Amazon Bedrock provider
description: Run auto-org model and judge calls on Amazon Bedrock with an Amazon Bedrock API key or the standard AWS credential chain, and no Azure identity.
---

# Amazon Bedrock provider

`provider = "bedrock"` sends model and judge calls to the [Amazon Bedrock Converse API](https://docs.aws.amazon.com/bedrock/latest/userguide/conversation-inference.html). The same `OrgBundle` and `bindings/aorg.<env>.toml` work on `aorg-server` (.NET 10, Microsoft Agent Framework) and on `autoorg-langgraph` (Python 3.12, LangGraph and Deep Agents).

Converse is the only Bedrock protocol. It covers Anthropic Claude, Amazon Nova, Meta Llama, and the other Bedrock chat models with the same request shape, including tool use. Streaming is implemented on the .NET `IChatClient` (`GetStreamingResponseAsync` / ConverseStream) and on the Python client (`complete_stream`). The LangGraph tool loop and `aorg-server` agent turns call the unary Converse API, the same way Foundry turns call a non-streaming chat or responses request.

Foundry embeddings (`backend = "foundry_embeddings"`) are unchanged and still need a Foundry endpoint. A Bedrock-only host should bind semantic memory to another backend.

## Bindings

```toml
[bedrock]
region = "us-east-1"          # or "${AWS_REGION}". Falls back to AWS_REGION, AWS_DEFAULT_REGION, BEDROCK_REGION.
# api_key = "${BEDROCK_KEY}"  # optional Amazon Bedrock API key. Or set AWS_BEARER_TOKEN_BEDROCK. See Credentials.
# profile = "dev"             # optional shared-credentials profile. Omit on ECS so the task role is used.
# endpoint_url = "https://vpce-....amazonaws.com"  # optional interface endpoint. Or set BEDROCK_ENDPOINT_URL.
# retry_mode = "adaptive"     # or "standard". See Retries.
# max_retries = 5             # retries after the first attempt. 0 turns them off.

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

Per-call output is capped at 4096 tokens unless the harness passes a smaller `tokens` remainder. That cap is the Converse `maxTokens` field Claude requires. The `.aorg` `tokens` budget is still enforced across the whole turn.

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

### Retries

Both runtimes read the same settings, defaults, and environment variables:

| Setting | Default | Meaning |
| :--- | :--- | :--- |
| `retry_mode` | `AWS_RETRY_MODE`, then `adaptive` | `adaptive` also slows down requests after Bedrock throttles them. `standard` does not |
| `max_retries` | `AWS_MAX_ATTEMPTS` minus one, then `5` | Retries of one call after throttling, a server error, or a lost connection |

Any other value in the bindings file fails validation. An environment variable with another value is ignored.

What differs is who retries:

| Call | .NET | Python |
| :--- | :--- | :--- |
| Agent turns and thread summaries | AWS SDK | The agent runner. It waits `Retry-After`, or 2, 4, 8... seconds up to 60, and records each retry as `MODEL_RATE_LIMIT_RETRY` in the flight log. boto3 does not retry these calls, so retries never multiply |
| Judges | AWS SDK | boto3 |
| Deep Agents | Not available | boto3 |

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

Bedrock calls authenticate in this order. The first one found is used:

1. `[bedrock].api_key`, an Amazon Bedrock API key
2. `AWS_BEARER_TOKEN_BEDROCK`, the standard environment variable for an Amazon Bedrock API key
3. AWS Signature Version 4 with `[bedrock].profile`, or the AWS SDK default chain when no profile is set

When an API key is found, the key is sent as a bearer token and `[bedrock].profile` and the credential chain are not read, even if they are set. Both runtimes behave the same way, and Deep Agents tiers with `backend_provider = "bedrock"` use the same key.

### API keys

An Amazon Bedrock API key authenticates only to Bedrock, so it is a simple way to call Bedrock from a host that has no AWS identity, such as a laptop, a CI job, or a server running in another cloud.

```bash
export AWS_BEARER_TOKEN_BEDROCK="<your key>"
export AWS_REGION=us-west-2
```

Or reference any environment variable from the bindings file. Values in the bindings file expand `${VAR}` from the environment and from a `.env` file next to it, so the key itself never has to be written into the file:

```toml
[bedrock]
region = "us-west-2"
api_key = "${BEDROCK_KEY}"
```

An unset variable leaves `api_key` empty, and auto-org falls back to the next source in the list above.

Create a key in one of these ways:

- **Short-term key (recommended).** In the Bedrock console, open **API keys** and generate a short-term key, or generate one in code from your current AWS credentials with the `aws-bedrock-token-generator` package (Python, Java, and JavaScript). A short-term key lasts up to 12 hours, or less if the credentials that signed it expire sooner, and it carries the permissions of the identity that created it. That identity needs `bedrock:CallWithBearerToken` in addition to the Bedrock actions under IAM.
- **Long-term key.** In the Bedrock console, generate a long-term key, or create one for an IAM user with `aws iam create-service-specific-credential --user-name <user> --service-name bedrock.amazonaws.com`. The key carries that user's permissions. Give the user only the Bedrock policy under IAM, set an expiry, and rotate the key.

Security notes:

- Treat the key like a password. Pass it through an environment variable or a secret store, and do not commit it to a bindings file.
- auto-org does not log the key. Settings and deploy plans show it as `***`.
- The key is only sent over HTTPS. A key with an `http://` `[bedrock].endpoint_url` fails validation.
- Prefer roles where you have them. On ECS, EC2, and EKS, the task or instance role needs no key at all.
- A rejected key fails the call with Bedrock's `AccessDeniedException` (for example, `Authentication failed: Please make sure your API Key is valid.`). Agent turns escalate with that error, and judges return `Uncertain` with the same message in the flight summary.

### AWS credential chain

Without an API key, the AWS SDK default chain is used:

1. `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, and optional `AWS_SESSION_TOKEN`
2. the shared credentials file (`~/.aws/credentials`), optionally selected with `[bedrock].profile` or, when profile is omitted, `AWS_PROFILE`
3. the ECS task role (`AWS_CONTAINER_CREDENTIALS_RELATIVE_URI` / `AWS_CONTAINER_CREDENTIALS_FULL_URI`, injected by ECS)
4. the EC2 instance profile (IMDS)

On ECS, set the task role and the region. Do not put access keys in the task definition.

| Variable | When |
| :--- | :--- |
| `AWS_BEARER_TOKEN_BEDROCK` | Amazon Bedrock API key, if `[bedrock].api_key` is omitted |
| `AWS_REGION` or `AWS_DEFAULT_REGION` or `BEDROCK_REGION` | Region, if `[bedrock].region` is omitted |
| `AWS_PROFILE` | Named profile when `[bedrock].profile` is omitted. Leave unset on ECS |
| `BEDROCK_ENDPOINT_URL` | Custom or VPC endpoint, if `[bedrock].endpoint_url` is omitted |
| `AWS_RETRY_MODE` | `adaptive` or `standard`, if `[bedrock].retry_mode` is omitted. See [Retries](#retries) |
| `AWS_MAX_ATTEMPTS` | Total attempts including the first, if `[bedrock].max_retries` is omitted. See [Retries](#retries) |
| `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_SESSION_TOKEN` | Only when you are not using a role or profile |

`[foundry].endpoint` and `az login` are not required when every model tier and judge tier is `bedrock` and no memory uses `foundry_embeddings`.

### Deployed servers

`aorg deploy` stores a key in the target cloud's secret store and sets `AWS_BEARER_TOKEN_BEDROCK` on the server:

| Target | Flag | Stored as |
| :--- | :--- | :--- |
| AWS (ECS or EC2) | `--bedrock-api-key <key>` | Secrets Manager `<stack>/bedrock-api-key` (CloudFormation parameter `BedrockApiKey`). An update without the flag keeps the previous key. Passing a different key restarts the ECS tasks, or recreates the EC2 container, so the new key takes effect (see [rotating the key](./deploy-aws.md#quick-start-with-aorg-deploy-aws)) |
| Google Cloud | `--bedrock-api-key <key>` | Secret Manager `<stack>-bedrock-api-key` (Terraform variable `bedrock_api_key`) |
| Kubernetes | `--bedrock-api-key <key>` | The chart Secret, or your own Secret through `secrets.envFromSecrets` |

Deploys never read the key from your shell environment, so a short-term key you use locally is not shipped by accident. Use a long-term key for a long-running server, or prefer the task or instance role on AWS. See [AWS](./deploy-aws.md), [Google Cloud](./deploy-gcp.md), and [Kubernetes](./deploy-kubernetes.md).

## IAM

Attach this policy to the ECS task role (or the instance profile), or to the IAM identity behind an API key. Converse is authorized as `bedrock:InvokeModel`. ConverseStream is `bedrock:InvokeModelWithResponseStream`.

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

Provider, model id, and region live in the bindings file. They are not part of `contract_sha256` or `law_sha256`. A sealed bundle stays valid under `ProofPolicy.DevBfs` and `ProofPolicy.StrictFormal` when you switch a tier from Foundry to Bedrock. The checker treats the agent as adversarial (demonic nondeterminism) within its `emits` schema and the judge as any value in its declared domain, so a hard 0/1 noul is inside the proof, not a new proof obligation. Re-seal only when the `.aorg` source changes.

## Packages

The .NET driver is the `AutoOrg.Runtime.Bedrock` package (`AWSSDK.BedrockRuntime`). It does not reference `AutoOrg.Runtime.Foundry`. Provider-neutral types (`OrgRuntimeConfig`, stores, ingress, tools) live in `AutoOrg.Runtime` under `namespace AutoOrg.Runtime`. The MAF host (`AutoOrg.Runtime.Maf`) only sees `IOrgModelDriver`. `aorg-server` calls `FoundryModelDriver.Register()` and `BedrockModelDriver.Register()`; a Bedrock-only host registers Bedrock alone. A host that registers nothing gets every driver whose `AutoOrg.Runtime.*` assembly sits next to the app, so the examples need no registration call. The engine fails at construction when a tier the bundle uses has no driver. `[foundry]` and `[bedrock]` are opaque provider sections on `OrgRuntimeConfig`.

On Python, `BedrockModelDriver` in `autoorg.bedrock_drivers` implements the [`ModelDriver`](/sdk/python-extensibility#_4-custom-model-providers) protocol, the counterpart of `IOrgModelDriver`. `LangGraphAgentRunner` and the engine only see that protocol. `resolve_model_provider` (in `autoorg-core`) decides which vendor serves a tier: omitted `provider` is Foundry, and `deepagents` uses `backend_provider`. boto3 is imported only when a tier or judge uses Bedrock.

```bash
pip install 'autoorg-langgraph[bedrock]'
```

## Try the examples on Bedrock

With `AWS_REGION` (e.g. `us-east-1`) and standard AWS credentials (`AWS_PROFILE`, IAM role, or `AWS_BEARER_TOKEN_BEDROCK`) set in your shell:

```bash
# PulseMetrics MicroSaaS interactive portal (rehearsal -> live Bedrock)
./examples/MicroSaaSCompany/demo.sh --provider bedrock --guides

# SimpleSupportDesk (.NET MAF or Python LangGraph)
dotnet run --project examples/SimpleSupportDesk/maf -- --bindings examples/SimpleSupportDesk/bindings/aorg.bedrock.toml
python examples/SimpleSupportDesk/langgraph/app.py --bindings examples/SimpleSupportDesk/bindings/aorg.bedrock.toml

# SecurityScanner (dry-run preview on any GitHub repo)
dotnet run --project examples/SecurityScanner/maf -- --repo owner/repo --dry-run \
  --bindings examples/SecurityScanner/bindings/aorg.bedrock.toml

# GitHubSoftwareFactory
dotnet run --project examples/GitHubSoftwareFactory/maf -- --repo owner/repo --issue 1 \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.bedrock.toml
```

