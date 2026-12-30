---
title: Google Vertex AI provider
description: Run auto-org model, judge, and embedding calls on Gemini in Vertex AI with Application Default Credentials or a Vertex AI API key.
---

# Google Vertex AI provider

`provider = "vertex"` sends model, judge, and embedding calls to Gemini on [Vertex AI](https://cloud.google.com/vertex-ai/generative-ai/docs/overview) through the Google Gen AI SDK. The same `OrgBundle` and `bindings/aorg.<env>.toml` work on `aorg-server` (.NET 10, Microsoft Agent Framework) and on `autoorg-langgraph` (Python 3.12, LangGraph and Deep Agents).

The protocol is Gemini `generateContent`. It covers text, function calling (including several calls in one turn), and streaming on the .NET `IChatClient`. Gemini returns a thought signature with each function call and rejects the next turn if that signature is missing; both runtimes send it back on the tool-call round trips within an agent activation. On LangGraph, the thread history saved between activations keeps the conversation as plain text, without thought signatures or tool-call records.

Authentication uses Google Application Default Credentials, so a deployment on Cloud Run, GKE, or Compute Engine calls Vertex AI as its attached service account. A Vertex AI API key is also supported for hosts that have no Google identity.

## Bindings

```toml
[vertex]
project = "my-gcp-project"    # or "${GOOGLE_CLOUD_PROJECT}". Falls back to GOOGLE_CLOUD_PROJECT, then GCLOUD_PROJECT.
location = "global"           # default. Or a region such as "us-central1". Falls back to GOOGLE_CLOUD_LOCATION.
# endpoint = "https://my-psc-endpoint.p.googleapis.com/"   # optional Private Service Connect or proxy URL. Or set VERTEX_ENDPOINT.
# api_key = "${MY_VERTEX_KEY}"  # optional Vertex AI API key. Or set VERTEX_API_KEY. Replaces project and location. See Credentials.

[models.tiers.writer]
provider = "vertex"
protocol = "generate_content" # default when provider is vertex
deployment = "gemini-3.5-flash"

[judges.decision_tiers.risk]
provider = "vertex"
deployment = "gemini-3.5-flash-lite"
mode = "constrained_token"    # default when provider is vertex
```

`deployment` is the Vertex AI model id. Good starting points:

| Use | Model id |
| :--- | :--- |
| Agents | `gemini-3.5-flash` |
| Agents that need deeper reasoning | `gemini-3.1-pro-preview` |
| Judges and high-volume agents | `gemini-3.5-flash-lite`, `gemini-3.1-flash-lite` |
| Semantic memory embeddings | `gemini-embedding-2` |

Model availability differs by project and location, and older Gemini versions are not offered to new projects. Use `location = "global"` unless you need regional data residency, and check [Model Garden](https://console.cloud.google.com/vertex-ai/model-garden) for the ids your project can call. A model id that is not available returns HTTP 404 `NOT_FOUND` with the publisher model path in the message.

The provider serves Google's Gemini models. Partner models in Model Garden, such as Anthropic Claude, use different APIs and are not available through `provider = "vertex"`. Use [Amazon Bedrock](/bedrock) or [OpenRouter](/openrouter) for Claude.

Per-call output on the LangGraph loop is capped at 8192 tokens unless the harness passes a smaller remainder. Gemini counts thinking tokens against the output budget, and both runtimes count them toward the `.aorg` `tokens` budget.

### Judges

`constrained_token` asks the model for one digit (`temperature = 0`, `maxOutputTokens = 16`, thinking budget `0`) and reads that digit:

| Question | Result |
| :--- | :--- |
| `noul` | `1.0` or `0.0` |
| `choice` | the indexed option, `confidence = 1.0` |
| `score` | the level index, `confidence = 1.0` |

Gemini models on Vertex AI do not return token logprobs, so this is a hard assignment inside the domain the proof checker already explores (noul in `[0, 1]`, one declared choice, one score index). Foundry `calibrated_logprobs` and `native_decisions` are rejected when `provider = "vertex"`.

The judge turns thinking off so the digit fits the small output budget. A model that rejects a zero thinking budget is retried once with its default thinking and a 1024-token budget.

A safety or policy stop fails closed: noul `1.0`, the last choice, or the highest score index. That covers the finish reasons `SAFETY`, `PROHIBITED_CONTENT`, `BLOCKLIST`, `SPII`, `RECITATION`, and `MODEL_ARMOR`, and a prompt blocked before generation. An unparseable answer returns `status = "Uncertain"`.

A judge call that fails (unknown model id, missing IAM role, quota) returns `status = "Uncertain"` with each question's normal shape. The driver logs the error to stderr (`[autoorg.vertex]`) and to the `autoorg.vertex` logger, and the HTTP status is included in the judge flight summary.

Choice options and score levels must fit a single digit (at most 10).

### Agents

On the LangGraph loop, an agent turn that ends on a safety or policy stop escalates to the agent's `escalates` role, the same way a Bedrock guardrail stop does.

### Semantic memory

`backend = "foundry_embeddings"` embeds with the model named in `deployment`. On a host with no `[foundry].endpoint` and no OpenRouter key, that call goes to Vertex AI:

```toml
[memories.FaqLessons]
backend = "foundry_embeddings"
deployment = "gemini-embedding-2"
path = "./data/faq.vectors.json"
```

### Deep Agents

```toml
[models.tiers.builder]
provider = "deepagents"
backend_provider = "vertex"
deployment = "gemini-3.5-flash"
```

```bash
pip install 'autoorg-langgraph[vertex,deepagents]'
```

`backend_provider = "vertex"` builds a LangChain `ChatGoogleGenerativeAI` model in Vertex AI mode with the same `[vertex]` project, location, and endpoint.

## Credentials

Vertex AI calls authenticate in this order. The first one found is used:

1. `[vertex].api_key`, a Vertex AI API key
2. `VERTEX_API_KEY`
3. Google Application Default Credentials, with `[vertex].project` (or `GOOGLE_CLOUD_PROJECT`) and `[vertex].location`

With an API key, the client runs in Vertex AI express mode: requests go to the global endpoint `https://aiplatform.googleapis.com/` with the key in the `x-goog-api-key` header, and `[vertex].project` and `[vertex].location` are not used. Application Default Credentials are not read. Both runtimes behave the same way, including Deep Agents tiers with `backend_provider = "vertex"` and Vertex AI embeddings.

auto-org reads `VERTEX_API_KEY` rather than `GOOGLE_API_KEY` or `GEMINI_API_KEY`. Those variables usually hold a Gemini Developer API key, which Vertex AI does not accept, so a host that has one set for another tool keeps using Application Default Credentials.

### API keys

```bash
export VERTEX_API_KEY="<your key>"
```

Or reference any environment variable from the bindings file. Values expand `${VAR}` from the environment and from a `.env` file next to the bindings file:

```toml
[vertex]
api_key = "${MY_VERTEX_KEY}"
```

An unset variable leaves `api_key` empty, and auto-org falls back to Application Default Credentials.

Create a key in one of these ways:

- **Express mode sign-up.** A Google Cloud express mode account comes with an API key for Vertex AI.
- **Key bound to a service account.** In a regular project, Vertex AI accepts an API key only when it is bound to a service account. Calls then run as that service account, in its project. Enable the API Keys API, then create a key restricted to Vertex AI:

  ```bash
  gcloud services enable apikeys.googleapis.com
  gcloud services api-keys create --display-name=auto-org \
    --api-target=service=aiplatform.googleapis.com \
    --service-account=vertex-caller@my-gcp-project.iam.gserviceaccount.com
  ```

  Give that service account only `roles/aiplatform.user`. The org policy `iam.managed.disableServiceAccountApiKeyCreation` blocks bound keys when it is enforced.

Security notes:

- Treat the key like a password. Pass it through an environment variable or a secret store, and do not commit it to a bindings file.
- Restrict the key to `aiplatform.googleapis.com`, and add application restrictions such as allowed IP addresses where you can.
- auto-org does not log the key. Settings and deploy plans show it as `***`.
- Prefer an attached service account where you have one. Cloud Run, GKE, and Compute Engine need no key.
- A rejected key fails the call with `401 UNAUTHENTICATED`. Google reports an invalid key and an unbound key with the same message, `API keys are not supported by this API`, so check both. Agent turns escalate with that error, and judges return `Uncertain` with the same message in the flight summary. A model that the key's project cannot use returns `404 NOT_FOUND` instead.
- Google keeps a deleted key restorable for 30 days. Deleting a key that was used in the last 7 days needs `gcloud services api-keys delete <key> --no-check-existing-usage`.

### Application Default Credentials

Without an API key, the Google Application Default Credentials chain is used:

1. `GOOGLE_APPLICATION_CREDENTIALS`, pointing at a service account key file or a workload identity federation config
2. the user credentials from `gcloud auth application-default login` (local development)
3. the attached service account on Cloud Run, GKE (Workload Identity), Compute Engine, or Cloud Functions, through the metadata server

On Cloud Run or GKE, attach a service account to the service and set the project. Do not mount key files.

| Variable | When |
| :--- | :--- |
| `VERTEX_API_KEY` | Vertex AI API key, if `[vertex].api_key` is omitted |
| `GOOGLE_CLOUD_PROJECT` or `GCLOUD_PROJECT` | Project, if `[vertex].project` is omitted |
| `GOOGLE_CLOUD_LOCATION` | Location, if `[vertex].location` is omitted. Defaults to `global` |
| `VERTEX_ENDPOINT` | Private Service Connect or proxy URL, if `[vertex].endpoint` is omitted |
| `GOOGLE_APPLICATION_CREDENTIALS` | Only when you are not using an attached service account or `gcloud` user credentials |

`[foundry].endpoint` and `az login` are not required when every model tier and judge tier is `vertex`.

### Deployed servers

`aorg deploy` stores a key in the target cloud's secret store and sets `VERTEX_API_KEY` on the server:

| Target | Flag | Stored as |
| :--- | :--- | :--- |
| Google Cloud | `--vertex-api-key <key>` | Secret Manager `<stack>-vertex-api-key` (Terraform variable `vertex_api_key`) |
| Kubernetes | `--vertex-api-key <key>` | The chart Secret, or your own Secret through `secrets.envFromSecrets` |

Deploys never read the key from your shell environment. See [Google Cloud](./deploy-gcp.md) and [Kubernetes](./deploy-kubernetes.md).

## IAM and APIs

Enable the Vertex AI API in the project once:

```bash
gcloud services enable aiplatform.googleapis.com --project my-gcp-project
```

Grant the calling service account **Vertex AI User** (`roles/aiplatform.user`) on the project. It includes `aiplatform.endpoints.predict`, which covers `generateContent`, `streamGenerateContent`, and embeddings:

```bash
gcloud projects add-iam-policy-binding my-gcp-project \
  --member "serviceAccount:aorg-runtime@my-gcp-project.iam.gserviceaccount.com" \
  --role "roles/aiplatform.user"
```

For a narrower grant, create a custom role with `aiplatform.endpoints.predict` only.

## Proof policy

Provider, model id, project, and location live in the bindings file. They are not part of `contract_sha256` or `law_sha256`. A sealed bundle stays valid under `ProofPolicy.DevBfs` and `ProofPolicy.StrictFormal` when you switch a tier to Vertex AI. The checker treats the agent as adversarial (demonic nondeterminism) within its `emits` schema and the judge as any value in its declared domain, so a hard 0/1 noul is inside the proof. Re-seal only when the `.aorg` source changes.

## Packages

The .NET driver is the `AutoOrg.Runtime.Vertex` package (`Google.GenAI`). It does not reference `AutoOrg.Runtime.Foundry`, `AutoOrg.Runtime.Bedrock`, or `AutoOrg.Runtime.OpenRouter`. Chat goes through the SDK's `IChatClient` adapter, wrapped by the same `OrgHarnessEnforcingChatClient` as every other provider. `aorg` and `aorg-server` call `VertexModelDriver.Register()`; a host that registers nothing discovers the driver when `AutoOrg.Runtime.Vertex.dll` sits next to the app.

On Python, `VertexModelDriver` in `autoorg.vertex_drivers` implements the [`ModelDriver`](/sdk/python-extensibility#_4-custom-model-providers) protocol: settings, the `generate_content` turn, the judge, embeddings, and the Deep Agents model. It does not import the other provider modules, and `google-genai` is imported only when a tier or judge uses Vertex AI.

```bash
pip install 'autoorg-langgraph[vertex]'
```

## Try the examples on Vertex AI

With `GOOGLE_CLOUD_PROJECT` + `gcloud auth application-default login` (or `VERTEX_API_KEY` for express mode) set in your shell:

```bash
# PulseMetrics MicroSaaS interactive portal (rehearsal -> live Vertex AI)
./examples/MicroSaaSCompany/demo.sh --provider vertex --guides

# SimpleSupportDesk (.NET MAF or Python LangGraph)
dotnet run --project examples/SimpleSupportDesk/maf -- --bindings examples/SimpleSupportDesk/bindings/aorg.vertex.toml
python examples/SimpleSupportDesk/langgraph/app.py --bindings examples/SimpleSupportDesk/bindings/aorg.vertex.toml

# SecurityScanner (dry-run preview on any GitHub repo)
dotnet run --project examples/SecurityScanner/maf -- --repo owner/repo --dry-run \
  --bindings examples/SecurityScanner/bindings/aorg.vertex.toml

# GitHubSoftwareFactory
dotnet run --project examples/GitHubSoftwareFactory/maf -- --repo owner/repo --issue 1 \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.vertex.toml
```

