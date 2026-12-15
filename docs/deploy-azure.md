---
title: Deploying to Azure
description: One-click Deploy to Azure templates, aorg deploy azure CLI, hosting aorg-server on Azure Container Apps / VM / AKS, Managed Identity to Microsoft Foundry, and custom MAF/LangGraph hosting.
---

# Deploying `auto-org` to Azure

Because `auto-org` separates verified law (`.aorg` compiled to `OrgBundle`), environment bindings (`bindings/aorg.prod.toml`), and leaf adapters, moving from local dev (`az login` and local disk files) to production Azure requires zero changes to your `.aorg` spec.

Reference ARM templates and scripts for hosting the turnkey **`aorg-server`** binary (`ghcr.io/danielgerlag/aorg-server:latest`) live under `infra/azure/aca/` (Azure Container Apps + Azure Database for PostgreSQL Flexible Server 16 + Log Analytics + Managed Identity) and `infra/azure/vm/` (one Ubuntu 24.04 VM + Docker Compose). The AWS and Google Cloud equivalents live in [Deploying to AWS](./deploy-aws.md) and [Deploying to Google Cloud](./deploy-gcp.md).

## Deploy to Azure

Both ARM templates deploy directly from the Azure Portal with no local Docker build required. They pull the public `ghcr.io/danielgerlag/aorg-server:latest` image published by `.github/workflows/publish-aorg-server-image.yml`.

**Azure Container Apps + PostgreSQL 16 + Managed Identity**

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fdanielgerlag%2Fauto-org%2Fmain%2Finfra%2Fazure%2Faca%2Fazuredeploy.json)

**Single Ubuntu VM + Docker Compose**

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fdanielgerlag%2Fauto-org%2Fmain%2Finfra%2Fazure%2Fvm%2Fazuredeploy.json)

| Parameter | Default | What it does |
| :--- | :--- | :--- |
| `imageUri` | `ghcr.io/danielgerlag/aorg-server:latest` | `linux/amd64` server image from `src/maf/AutoOrg.Server/Dockerfile`. |
| `orgSourceUrl` | empty | Optional HTTPS URL (including SAS URLs uploaded by `aorg deploy azure`) of a `.aorg` spec or sealed `.orgir.json` bundle. Leave empty to run the multi-org control plane (`api` mode) backed by PostgreSQL (`AORG_REGISTRY_POSTGRES`), where orgs are deployed dynamically via `/v1/orgs/*` or `/ui`. When set, boots in single-org `appliance` mode and infers `.orgir.json` vs `.aorg` from the URL path. |
| `proofPolicy` | empty | Optional `AORG_PROOF_POLICY` override (`dev` or `strict_formal`). Leave empty for server defaults (`strict_formal` for `.orgir.json` bundles; `dev` for `.aorg` specs and `api` mode). |
| `mockTools` | `false` | Set `true` to enable `AORG_MOCK_TOOLS=true` for testing specs that declare tools without live bindings. |
| `modelProvider` | `none` | `foundry` writes `[foundry]` bindings using the Container App / VM SystemAssigned Managed Identity; `openrouter` writes `[openrouter]` and stores `openRouterApiKey` as a Container App secret. |
| `modelId` / `judgeModelId` | empty | Foundry deployment names (e.g. `gpt-5.4-mini` + `Decision-1.1` with `judgeMode = "native_decisions"`) or OpenRouter slugs (e.g. `anthropic/claude-sonnet-4.5` + `openai/gpt-4.1-nano`). Tier sections are only emitted when non-empty. |
| `allowedCidr` | required | IPv4 CIDR allowed to reach ACA HTTPS ingress or VM port `8080`. There is no `0.0.0.0/0` default because `adminApiKey` does not authenticate `POST /v1/ingress`. |
| `adminApiKey` | required (`>= 16` chars) | Stored as an ACA secret (`admin-api-key`) for `/v1/state`, `/v1/flights`, `/openapi.json`, `/docs`, and `/ui` browser login. Note: the VM template serves plaintext HTTP on port `8080` (dev/sandbox behind `allowedCidr`, or terminate TLS with a reverse proxy). |
| `postgresAdminPassword` | required (`>= 12` chars) | ACA only. Stored inside the `postgres-conn` ACA secret (`SSL Mode=Require`). |

- **Single replica by design.** The ACA template fixes `minReplicas: 1` and `maxReplicas: 1` because it does not configure a cluster mode (`rendezvous` or Orleans); running more than one non-clustered replica causes actor state divergence (split brain). For multi-replica scaling, use the clustered AKS layout in [Horizontal scaling](#6-horizontal-scaling-and-production-hosting-on-aks).

- **Private PostgreSQL.** On ACA the PostgreSQL Flexible Server uses private access: it is injected into a delegated `postgres` subnet (`10.40.2.0/24`) of the same VNet as the Container Apps environment, public network access is disabled, and there is no firewall rule. A private DNS zone `<server>.private.postgres.database.azure.com` linked to the VNet resolves the server's FQDN to its private address, so the Container App reaches it over the VNet. The server is not reachable from the internet or from other Azure tenants; connect for administration from inside the VNet (for example a jump box or a peered network). A Flexible Server cannot switch from public to private access in place, so a resource group deployed with an earlier version of this template must be redeployed into a new resource group (or the old server deleted first).
- **Native HTTPS & interactive UI/docs.** Azure Container Apps terminates TLS automatically (`allowInsecure: false`), deploys into a VNet-injected `/23` delegated subnet (`10.40.0.0/23`, compliant with enterprise `ACA-VNetInjection-V1` policies), and exposes `uiUrl` (`https://<fqdn>/ui`, `/ui/login` `HttpOnly` cookie session), `docsUrl` (`https://<fqdn>/docs`), and `openApiUrl` (`https://<fqdn>/openapi.json`).
- **Zero-build init container.** On ACA, an `alpine:3.21` init container downloads the org into an `EmptyDir` volume and writes `/config/aorg.toml`, then `aorg-server` boots with `GET /healthz` readiness and liveness probes.
- **Synchronous ingress below the ingress timeout.** The durable ingress inbox is on by default, and a synchronous `POST /v1/ingress/...` waits until its entry completes (`sync_wait_sec = 0`). Container Apps' Envoy ingress ends requests after 240 seconds, and clients and proxies in front of it often give up sooner, so the ACA template writes `[ingress] sync_wait_sec = 25`: a request still running after 25 seconds gets `202` with a receipt (`Location: /v1/inbox/{receiptId}`) to poll, while the work continues. The VM template serves the container directly, with no load balancer, and keeps the default. See [Durable ingress inbox](./server.md#durable-ingress-inbox-ingress-inbox).
- **Managed Identity RBAC for Microsoft Foundry.** Both templates enable a SystemAssigned Managed Identity and output `managedIdentityPrincipalId`. Grant that principal `Cognitive Services User` on your Foundry resource (or pass `--foundry-resource-id` to `aorg deploy azure` to automate it). Note: Managed Identity tokens work out of the box against `/openai/v1/*` deployments (`gpt-5.4-mini`, `gpt-4.1-nano` `calibrated_logprobs`); `/providers/microsoft/v1/systemone` (`Microsoft-Decision-1.1`) may require API-key or user-delegated auth depending on Foundry tenant policy.
- **Maintainers.** Make the GHCR package `ghcr.io/danielgerlag/aorg-server` public (or pass `--image <your-acr>.azurecr.io/aorg-server:<tag>`) so Deploy to Azure buttons can pull `imageUri` without registry credentials.

## Deploy with the CLI (`aorg deploy azure`)

`aorg deploy azure` deploys the embedded `infra/azure/aca/azuredeploy.json` template using `Azure.Identity.DefaultAzureCredential` (`az login`, Managed Identity, or service principal env vars) over ARM REST — no local Docker build and no `az` CLI shell-out required.

```bash
# Preview resource changes with ARM What-If (no mutations, secrets printed as ***)
aorg deploy azure --location westus --dry-run

# Deploy a local .aorg spec (verifies, seals to .orgir.json, uploads to Storage, deploys ACA + Postgres 16)
aorg deploy azure examples/learning-curve/01-hello-actor.aorg --location westus

# Deploy with Microsoft Foundry (Managed Identity + automatic RBAC assignment) and Decision-1.1
aorg deploy azure examples/SimpleSupportDesk/desk.aorg \
  --location westus \
  --model-provider foundry \
  --foundry-endpoint "$FOUNDRY_ENDPOINT" \
  --foundry-resource-id "/subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.CognitiveServices/accounts/<name>" \
  --model-id gpt-5.4-mini \
  --judge-model-id Decision-1.1 \
  --judge-mode native_decisions

# Deploy the multi-org control plane (default when no spec/bundle is passed) backed by Azure PostgreSQL 16
aorg deploy azure --location westus --resource-group auto-org-cp-rg

# Tear down the resource group
aorg undeploy azure --resource-group auto-org-rg
```

- **Local specs & bundles.** Passing a `.aorg` file runs `aorg build` locally, uploads a content-addressed `org-<sha256>.orgir.json` blob into a private `orgs` container in Azure Storage (no public container access), and passes a read-only SAS URL to the ACA init container.
- **IP restriction.** When `--allowed-cidr` is omitted, the CLI detects this machine's public IPv4 `/32`. Behind a VPN, proxy, or rotating NAT, pass `--allowed-cidr` explicitly.
- **Secrets.** `--admin-api-key`, `--postgres-password`, and `--openrouter-api-key` are always printed as `***`. When omitted, strong alphanumeric values are generated automatically.
- **Shell scripts.** Prefer `az` CLI directly? Run `infra/azure/aca/deploy.sh` / `teardown.sh` (Container Apps) or `infra/azure/vm/deploy.sh` / `teardown.sh` (Ubuntu VM).

---

## Hosting `aorg-server` on Azure (Appliance, Control Plane, and AKS)

`aorg-server` (`ghcr.io/danielgerlag/aorg-server:latest`) is the recommended way to run `.aorg` organizations on Azure without writing custom host boilerplate:

| Topology | Azure host | Backing services | When to use |
| :--- | :--- | :--- | :--- |
| **Single-org Appliance** (`--mode appliance`) | Azure Container Apps (`infra/azure/aca`) | Azure Database for PostgreSQL 16 + Managed Identity to Foundry | Fastest production path for one verified org with native HTTPS, `/ui`, `/docs`, and deferred approvals |
| **Multi-org Control Plane** (`--mode api`) | Azure Container Apps (`--mode api`) or AKS | PostgreSQL 16 (`AORG_REGISTRY_POSTGRES`, `LISTEN/NOTIFY` convergence) | Host and hot-upgrade multiple tenant orgs dynamically over `/v1/orgs/*` |
| **Clustered Rendezvous / Microsoft Orleans** | AKS (`--cluster rendezvous` or `--cluster orleans`) | Postgres 16 (Rendezvous) or Azure Table Storage (`ORLEANS_TABLE_URI` + Managed Identity) | High-throughput actor sharding, split public (`:8080`) / admin (`:8081`) ports, and Kubernetes `NetworkPolicy` |
| **Single-VM Quick Start** | Azure VM (`infra/azure/vm`) | Local Docker Compose Postgres 16 | Low-cost dev/sandbox evaluation |

See [No-Code Server (`aorg-server`)](./server.md) for the full HTTP API, OpenAPI 3.1.0 (`/openapi.json`, `/docs`), declarative HTTP/MCP/CLI/WASM bindings, and AKS `NetworkPolicy` manifests.

---

## 1. Azure reference architecture

```text
                       ┌─────────────────────────────────────────────┐
  External World       │            Azure Ingress / Egress           │
  (Customers, GitHub,  │  Azure API Management / Service Bus / HTTP  │
   Monitoring, Slack)  └──────────────────────┬──────────────────────┘
                                              │
                       ┌──────────────────────▼──────────────────────┐
                       │     Azure Container Apps (or AKS)           │
                       │  Option A: .NET 10 MAF + Orleans Silo Mesh  │
                       │  Option B: Python 3.12 LangGraph + FastAPI  │
                       │  (Runs verified Plane 1 OrgBundle)          │
                       └───────┬──────────────────┬──────────────────┘
                               │ Managed Identity │ (Zero API Keys!)
                ┌──────────────▼───────┐   ┌──────▼──────────────────────────┐
                │  Microsoft Foundry   │   │      Azure State & Memory       │
                │  • gpt-6.2-sol       │   │  • Checkpoints/Orleans: Cosmos  │
                │    (/responses)      │   │    DB or Azure Postgres         │
                │  • gpt-5.4-mini      │   │  • kv: Cosmos DB                │
                │  • DeepSeek-V4-Flash │   │  • semantic: Foundry IQ /       │
                │  • Decision-1.1 /    │   │    Azure AI Search              │
                │    gpt-4.1-nano      │   │  • artifact: Azure Blob Storage │
                │  • text-embedding-3  │   │  • log: Confidential Ledger /   │
                └──────────────────────┘   │    Immutable Append Blob        │
                                           └─────────────────────────────────┘
```

---

## 2. Passwordless auth with Managed Identity

By default, both `AutoOrg.Runtime.Foundry` (`.NET`) and `autoorg-langgraph` (`Python`) authenticate to Microsoft Foundry through `DefaultAzureCredential` scoped to `https://cognitiveservices.azure.com/.default`. For direct runtime configuration with a resource key, see [Runtimes](./runtimes.md).
- **Locally.** Picks up your `az login` session automatically.
- **In Azure.** Picks up the Container App or AKS Managed Identity automatically, with no API keys in environment variables or Key Vault.

Grant your Container App's Managed Identity access to your Microsoft Foundry resource:

```bash
# Assign "Cognitive Services OpenAI User" to your Container App's managed identity
PRINCIPAL_ID=$(az containerapp identity show -g my-rg -n auto-org-app --query principalId -o tsv)
FOUNDRY_ID=$(az cognitiveservices account show -g my-rg -n my-foundry --query id -o tsv)

az role assignment create \
  --assignee-object-id "$PRINCIPAL_ID" \
  --assignee-principal-type ServicePrincipal \
  --role "Cognitive Services OpenAI User" \
  --scope "$FOUNDRY_ID"
```

---

## 3. Environment promotion via `bindings/aorg.prod.toml`

Keep your `.aorg` file identical across `dev`, `staging`, and `prod`. Swap endpoints, model deployments, tighter `tunable` thresholds (checked against proven `.aorg` bounds at startup), and production storage URIs in `bindings/aorg.prod.toml`:

```toml
[foundry]
endpoint = "https://my-prod-foundry.cognitiveservices.azure.com"

[models.tiers."support-llm"]
provider = "foundry"
deployment = "gpt-5.4-mini"
protocol = "chat_completions"

[models.tiers."coding-frontier"]
provider = "foundry"
deployment = "gpt-6.2-sol"
protocol = "responses"

[judges.decision_tiers."fast-judge"]
provider = "foundry"
deployment = "Microsoft-Decision-1.1"
mode = "native_decisions"

# Guaranteed by startup validation to stay inside proven [0.50..0.85] bounds!
[tunables]
"ScreenRoute#0" = 0.60
```

### Map `.aorg` memory types to Azure services

| `.aorg` memory type | Local dev (`aorg.dev.toml`) | Azure production target |
| :--- | :--- | :--- |
| `kv` (shared and `private_memory`) | `json_kv` | Azure Cosmos DB (partitioned by `storeName` / `agentName`) or Azure Postgres |
| `semantic` (shared and `propose` staging) | `foundry_embeddings` (`*.vectors.json`) | Foundry IQ / Azure AI Search (canonical index plus a separate `staging` index for quarantine) |
| `artifact` (content-addressed blobs) | `artifact_dir` | Azure Blob Storage (immutable SHA-256 blob keys) |
| `log` (append-only audit) | `jsonl_hash_log` | Azure Confidential Ledger or WORM Immutable Append Blob |
| `thread_by` (agent conversations) | `json_dir` | Cosmos DB or Azure Postgres with TTL retention |

> **Current v1 status.** Local disk and live Foundry `text-embedding-3-small` backends ship out of the box. Cosmos DB, AI Search, and Postgres backends implement the single `IMemoryStoreBackend` (`.NET`) or `MemoryBackendBase` (`Python`) interface. See [Roadmap, Phase 1](./roadmap.md).

---

## 4. Option A: Deploy MAF (`.NET 10`) and Orleans on Azure Container Apps

### Dockerfile (MAF web app)

Use the shipped RememberingChatBot web app, not the SimpleSupportDesk console runner. Build from the repository root with `examples/RememberingChatBot/maf/Dockerfile`:

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish examples/RememberingChatBot/maf/RememberingChatBot.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
COPY examples/RememberingChatBot/chatbot.aorg /app/chatbot.aorg
COPY examples/RememberingChatBot/bindings /app/bindings
COPY examples/RememberingChatBot/web /app/web
ENV PORT=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "RememberingChatBot.dll"]
```

### Deploy to Azure Container Apps

> **Prerequisites.** Run `az login`, install the Container Apps extension (`az extension add --name containerapp --upgrade`), and create or pick a resource group and Azure Container Registry. Replace `my-rg`, `myregistry`, and the Foundry endpoint below. These commands create billable resources. The demo reads `bindings/aorg.dev.toml`; configure that file's deployment names before building. For a production host, explicitly select your production bindings and durable stores.

```bash
az acr build --registry myregistry --image remembering-chatbot-maf:latest \
  --file examples/RememberingChatBot/maf/Dockerfile .

az containerapp up \
  --name remembering-chatbot-maf \
  --resource-group my-rg \
  --location westus \
  --image myregistry.azurecr.io/remembering-chatbot-maf:latest \
  --registry-server myregistry.azurecr.io \
  --ingress external \
  --target-port 8080 \
  --env-vars FOUNDRY_ENDPOINT=https://my-foundry.cognitiveservices.azure.com

az containerapp identity assign -g my-rg -n remembering-chatbot-maf --system-assigned
```

Grant that identity Foundry access using Section 2 with the actual app/resource names. If registry pulls use managed identity, grant `AcrPull` and configure the app's registry identity before disabling other registry authentication.

**Orleans clustering and reminders in Azure.**
- Configure `UseAzureStorageClustering`, `AddAzureTableGrainStorage("AutoOrgStore")` (matching `OrgActorGrain`'s `[PersistentState("orgActor", "AutoOrgStore")]`), and `UseAzureTableReminderService` so multiple replicas form one virtual actor mesh with single-writer isolation per grain, crash-safe outbox replay, and durable SLA Reminders.
- For multi-silo networking, AKS is simpler than Container Apps because silos talk directly over pod IPs on TCP ports `11111` (silo-to-silo) and `30000` (gateway). Set `AdvertisedIPAddress` to `status.podIP`.

---

## 5. Option B: Deploy LangGraph (`Python 3.12`) on Azure Container Apps

### Dockerfile (LangGraph web app)

The shipped `examples/RememberingChatBot/langgraph/Dockerfile` runs its stdlib HTTP server; it does not depend on a nonexistent `server:app` module:

```dockerfile
FROM python:3.12-slim
WORKDIR /app
COPY src/python/autoorg-core /app/src/python/autoorg-core
COPY src/langgraph /app/src/langgraph
RUN pip install --no-cache-dir /app/src/python/autoorg-core /app/src/langgraph
COPY examples/RememberingChatBot/bindings /app/bindings
COPY examples/RememberingChatBot/web /app/web
COPY examples/RememberingChatBot/langgraph /app/langgraph
ENV PORT=8080
EXPOSE 8080
CMD ["python", "/app/langgraph/app.py"]
```

Use the same image-build/deploy commands from Section 4 with `--file examples/RememberingChatBot/langgraph/Dockerfile` and a distinct image/app name.

**Production checklist for LangGraph on Azure.**
1. Point the checkpointer at Azure Database for PostgreSQL Flexible Server (`PostgresSaver`) so parked `interrupt()` human approval gates survive container scale-to-zero and rolling deploys.
2. Connect Azure Service Bus (or API Management webhooks) to invoke `POST /api/tickets` and resume `POST /api/approvals/{correlation_id}` when a human clicks Approve in Teams or Slack.
3. Keep `desk.orgir.json` in your release artifact (produced by `aorg build` in CI). Never skip proof attestation, as `ProofPolicy.Production` rejects unverified bundles.
4. Keep production Python images slim: install `autoorg-core[postgres]` and `autoorg-langgraph`, and omit dev-only verification extras such as `[z3]`.

---

## 6. Horizontal scaling and production hosting on AKS

When running multiple replicas behind a Kubernetes or Azure Load Balancer, stateless request routing alone is not enough because actors hold mutable state and in-flight outboxes. Choose between AKS and Container Apps based on how replicas route actor turns:

| Hosting pattern | State & locking | Actor routing | Best fit |
| :--- | :--- | :--- | :--- |
| **AKS + `.NET 10` Rendezvous** (`OrgFabricEngine` + `OrgClusterRouter`) | Azure Postgres (`pg_advisory_lock` + fresh reload) | Headless Service DNS + SHA-256 Rendezvous hash | Multi-pod `.NET` services without an Orleans dependency |
| **AKS + `.NET 10` Orleans 10.4.2** (`AutoOrg.Runtime.Orleans`) | Azure Table Storage (membership, `AutoOrgStore`, reminders) | Native Orleans Grain Directory | High-throughput `.NET` actor meshes with durable SLA reminders |
| **AKS + `Python 3.12` Rendezvous** (`AutoOrgLangGraphEngine` + `OrgClusterRouter`) | Azure Postgres (`pg_advisory_lock` + fresh reload) | Headless Service DNS + SHA-256 Rendezvous hash | Multi-pod Python / LangGraph deployments |
| **Azure Container Apps** | Azure Postgres or Cosmos DB | No native headless pod DNS A-records; use single-writer DB locking or VNet + Dapr | Scale-to-zero or low-ops PaaS workloads |

### Headless DNS, pod spread, and Orleans silo tuning

- **Headless Service for Rendezvous routing.** Expose a headless Service (`clusterIP: None`, `publishNotReadyAddresses: false`) alongside your LoadBalancer Service so `OrgClusterRouter` discovers only Ready pod IPs. Adding or removing replicas moves only `~K/N` actor keys and never shuffles keys between surviving pods.
- **Spread pods across VMs.** Add `topologySpreadConstraints` on `kubernetes.io/hostname` (`maxSkew: 1`) so replicas land on distinct AKS nodes instead of co-locating on one VM.
- **Tune Orleans membership and shutdown for Kubernetes.** Set `terminationGracePeriodSeconds: 30` on your Deployment so scale-down deactivates grains cleanly. Tighten `ClusterMembershipOptions` so an ungracefully killed pod (`SIGKILL` or node eviction) is evicted in ~5 seconds instead of the ~30-second default:

```csharp
silo.Configure<EndpointOptions>(o =>
{
    o.AdvertisedIPAddress = IPAddress.Parse(podIp);
    o.SiloPort = 11111;
    o.GatewayPort = 30000;
});
silo.Configure<ClusterMembershipOptions>(o =>
{
    o.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(5);
    o.ProbeTimeout = TimeSpan.FromSeconds(2);
    o.NumMissedProbesLimit = 2;
    o.TableRefreshTimeout = TimeSpan.FromSeconds(3);
});
```

### Crash recovery under `SIGKILL`, locking rules, and singletons

- **Run a background stale-outbox reaper on every pod.** Startup recovery only helps when the same process restarts. In a multi-node cluster, if a pod is `SIGKILL`ed after committing Phase 2A and before a remote downstream `emit` returns HTTP 200, a surviving pod must finish that outbox. Run `engine.RecoverStaleDistributedOutboxesAsync(TimeSpan.FromSeconds(3))` (`.NET`) or `engine.recover_stale_distributed_outboxes(min_age_seconds=3.0)` (`Python`) on a 2-second background timer. Both engines generate deterministic SHA-256 `emit_*` envelope IDs so replay is idempotent.
- **Send stable `envelopeId`s from callers and retry transient errors.** External callers behind a load balancer should attach a deterministic `envelopeId` per business event and retry `5xx` or connection resets during pod evictions. Actor deduplication and deterministic tool `IdempotencyKey`s prevent duplicate irreversible effects.
- **Never hold locks across cross-pod calls.** Both engines release per-actor locks, upgrade locks, and correlation drain locks before forwarding or delivering remote emits. Custom host wrappers should follow the same rule so `Pod A -> Pod B -> Pod A` chains for the same correlation ID cannot self-deadlock.
- **Keep singleton actors lean.** Actors without `keyed_by(...)` serialize globally on `"__singleton__"` (one owner pod and one advisory lock, or one Orleans grain). Keep singleton handlers to fast state updates (counters, rollups) with no LLM or slow external I/O, or add a partition key when throughput grows.

### Enterprise Azure policies and database hygiene

- **Entra ID on AKS.** Many enterprise Azure subscriptions enforce Entra ID auth on AKS (`--enable-aad --enable-azure-rbac`). Authenticate `kubectl` with `kubelogin convert-kubeconfig -l azurecli`.
- **Storage shared keys disabled by policy.** If your subscription sets `allowSharedKeyAccess: false`, configure Orleans `TableServiceClient(new Uri("https://<account>.table.core.windows.net/"), new DefaultAzureCredential())` and grant the AKS kubelet or workload identity `Storage Table Data Contributor` on the storage account.
- **Azure Postgres TLS and cold-start retries.** Azure Database for PostgreSQL Flexible Server requires TLS (`SSL Mode=Require` in Npgsql, `sslmode=require` in psycopg). Retry initial schema/connection checks briefly at container startup so pods do not crash-loop while Postgres or network rules warm up.

A complete runnable AKS harness exercising all three runtimes (`dotnet`, `orleans`, `python`) across `3 -> 5 -> 2 -> 3` scaling and live pod `SIGKILL` injection lives in `infra/scale-test/azure/`.

---

## 7. Human gates and enterprise AuthZ in Azure

For production `role` gates (`Manager`, `TechLead`, `CFO`):
1. Map each `.aorg` role name to a Microsoft Entra ID security group in your approval service.
2. When `request_approval` fires, post an Adaptive Card in Microsoft Teams (or a Slack/GitHub action) showing `ActorName`, `RoleName`, and the cryptographic `BoundHash` (for example, the exact PR `diff_hash`).
3. When the human clicks Approve, validate their Entra ID JWT and group membership on your backend before feeding `ApprovalGranted(role, payload_hash)` back into `OrgActorGrain` or LangGraph `Command(resume=...)`.

`aorg-server` listens on `127.0.0.1` unless `AORG_HOST` or `--host` is set. Container Apps, the VM Compose file, the AKS manifests, and the scale harnesses set `AORG_HOST=0.0.0.0`, so the public port and the admin port accept traffic from the ingress. The same boundary applies on `POST /v1/approvals/{requestId}/decide` and `POST /v1/orgs/{orgId}/approvals/{requestId}/decide`. The caller presents an approval HMAC signature, a verified JWT for the gate's role, or the admin API key when neither `approval_hmac_secret` nor a JWT issuer is configured. With none of those set on a non-loopback bind, the server returns 401 and leaves the gate parked. The check is the same on the public port and the admin port.

---

## 8. CI/CD formal verification gate (GitHub Actions)

Gate every PR and release with `aorg verify`, `aorg diff`, and `aorg build`:

```yaml
name: Verify & Build OrgBundle
on: [push, pull_request]

jobs:
  verify:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with: { dotnet-version: "10.0.x" }
      - run: dotnet tool install -g AutoOrg.Cli --prerelease

      # 1. Fail PR immediately if any static taint wall, tunable bound, or actor invariant fails
      - run: aorg verify examples/SimpleSupportDesk/desk.aorg

      # 2. Seal proof-carrying OrgBundle for both MAF & LangGraph deployments
      - run: aorg build examples/SimpleSupportDesk/desk.aorg -o dist/desk.orgir.json

      # 3. Classify the shipped upgrade example; substitute your actual old/new specs.
      - run: aorg diff examples/EnterpriseOrderFlow/order-flow.aorg examples/EnterpriseOrderFlow/order-flow-v2.aorg

      # 4. Run .NET tests; the repository CI also has a Python conformance job.
      - run: dotnet test AutoOrg.slnx
```

> **Hot-swap without rebuild.** If `aorg diff` reports `contract_sha256` unchanged and only `law_sha256` changed (such as a new rule row, prompt directive, or `tunable` adjustment), your existing tool adapters remain binary-compatible. MAF can hot-swap the verified bundle via `OrgFabricEngine.HotSwapBundle(nextBundle)` without recompiling adapters.
