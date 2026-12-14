---
title: Deploying to Azure
description: Reference architecture, Managed Identity setup, Azure memory plane bindings, Container Apps / Orleans hosting, and CI verification gates for running auto-org on Azure.
---

# Deploying `auto-org` to Azure

Because `auto-org` separates verified law (`.aorg` compiled to `OrgBundle`), environment bindings (`bindings/aorg.prod.toml`), and leaf adapters, moving from local dev (`az login` and local disk files) to production Azure requires zero changes to your `.aorg` spec.

The same split is what you change on AWS. See [Deploying to AWS](./deploy-aws.md) for the ECS Fargate and single-EC2 paths.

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

Both `AutoOrg.Runtime.Foundry` (`.NET`) and `autoorg-langgraph` (`Python`) authenticate to Microsoft Foundry through `DefaultAzureCredential` scoped to `https://cognitiveservices.azure.com/.default`:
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

`aorg-server` listens on `127.0.0.1` unless `AORG_HOST` or `--host` is set. Container Apps, the AKS manifests, and the scale harnesses set `AORG_HOST=0.0.0.0`, so the public port and the admin port accept traffic from the ingress. The same boundary applies on `POST /v1/approvals/{requestId}/decide` and `POST /v1/orgs/{orgId}/approvals/{requestId}/decide`. The caller presents an approval HMAC signature, a verified JWT for the gate's role, or the admin API key when neither `approval_hmac_secret` nor a JWT issuer is configured. With none of those set on a non-loopback bind, the server returns 401 and leaves the gate parked. The check is the same on the public port and the admin port.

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
