---
title: Deploying to Azure
description: Reference architecture, Managed Identity setup, Azure memory plane bindings, Container Apps / Orleans hosting, and CI verification gates for running auto-org on Azure.
---

# Deploying `auto-org` to Azure

Because `auto-org` strictly separates **verified law** (`.aorg` → `OrgBundle`), **environment bindings** (`bindings/aorg.prod.toml`), and **leaf adapters**, moving from local dev (`az login` + local disk files) to production Azure requires **zero changes to your `.aorg` spec**.

---

## 1. Azure Reference Architecture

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

## 2. Zero-Secret Auth with Managed Identity

Both `AutoOrg.Runtime.Foundry` (`.NET`) and `autoorg-langgraph` (`Python`) authenticate to Microsoft Foundry using **`DefaultAzureCredential`** scoped to `https://cognitiveservices.azure.com/.default`:
- **Locally**: picks up your `az login` session automatically.
- **In Azure**: picks up the Container App / AKS **Managed Identity** automatically—zero API keys in env vars or Key Vault.

Grant your Container App's managed identity access to your Microsoft Foundry resource:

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

## 3. Environment Promotion via `bindings/aorg.prod.toml`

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

### Mapping `.aorg` Memory Modalities to Azure Services

| `.aorg` Modality | Local Dev (`aorg.dev.toml`) | Azure Production Target |
| :--- | :--- | :--- |
| **`kv`** (shared & `private_memory`) | `json_kv` | **Azure Cosmos DB** (partitioned by `storeName` / `agentName`) or **Azure Postgres** |
| **`semantic`** (shared + `propose` staging) | `foundry_embeddings` (`*.vectors.json`) | **Foundry IQ / Azure AI Search** (canonical index + separate `staging` index for quarantine) |
| **`artifact`** (content-addressed blobs) | `artifact_dir` | **Azure Blob Storage** (immutable SHA-256 blob keys) |
| **`log`** (append-only audit) | `jsonl_hash_log` | **Azure Confidential Ledger** or **WORM Immutable Append Blob** |
| **`thread_by`** (agent conversations) | `json_dir` | **Cosmos DB** / **Azure Postgres** with TTL retention |

> **Current v1 status**: Local disk + live Foundry `text-embedding-3-small` backends ship out of the box; Cosmos DB / AI Search / Postgres backends implement the single `IMemoryStoreBackend` (`.NET`) or `MemoryBackendBase` (`Python`) interface (see [Roadmap — Phase 1](./roadmap.md)).

---

## 4. Option A: Deploy MAF (`.NET 10`) + Orleans on Azure Container Apps

### Dockerfile (MAF Web + Orleans Silo)

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish examples/SimpleSupportDesk/maf/SimpleSupportDesk.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
COPY examples/SimpleSupportDesk/desk.aorg /app/desk.aorg
COPY examples/SimpleSupportDesk/bindings/aorg.prod.toml /app/bindings/aorg.prod.toml
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "SimpleSupportDesk.dll"]
```

### Deploy to Azure Container Apps

> **Prerequisites**: Run `az login`, ensure the Container Apps extension is installed (`az extension add --name containerapp --upgrade`), and create or pick a resource group (`az group create -n my-rg -l westus`).

```bash
az containerapp up \
  --name support-desk-maf \
  --resource-group my-rg \
  --location westus \
  --source . \
  --ingress external \
  --target-port 8080

az containerapp identity assign -g my-rg -n support-desk-maf --system-assigned
```

**Orleans clustering & reminders in Azure**:
- Configure `UseAzureStorageClustering` (or Cosmos DB clustering) + `AddAzureTableGrainStorage("org-actors")` + `UseAzureTableReminderService` so multiple Container App / AKS replicas form one virtual actor mesh where every `OrgActorGrain` has single-writer isolation, crash-safe Outbox replay, and durable SLA Reminders.
- Enable **Session Affinity / VNet integration** for internal Orleans silo-to-silo TCP ports (`11111` / `30000`) on Container Apps Environments or AKS.

---

## 5. Option B: Deploy LangGraph (`Python 3.12`) on Azure Container Apps

### Dockerfile (LangGraph + FastAPI)

```dockerfile
FROM python:3.12-slim
WORKDIR /app
COPY src/langgraph /app/src/langgraph
RUN pip install --no-cache-dir /app/src/langgraph fastapi uvicorn langgraph-checkpoint-postgres psycopg[binary]

COPY examples/SimpleSupportDesk/langgraph /app/service
COPY examples/SimpleSupportDesk/bindings/aorg.prod.toml /app/bindings/aorg.prod.toml
WORKDIR /app/service
EXPOSE 8080
CMD ["uvicorn", "server:app", "--host", "0.0.0.0", "--port", "8080"]
```

**Production checklist for LangGraph on Azure**:
1. Point the checkpointer at **Azure Database for PostgreSQL Flexible Server** (`PostgresSaver`) so parked `interrupt()` human approval gates survive container scale-to-zero and rolling deploys.
2. Connect **Azure Service Bus** (or API Management webhooks) to invoke `POST /api/tickets` and resume `POST /api/approvals/{correlation_id}` when a human clicks Approve in Teams/Slack.
3. Keep `desk.orgir.json` checked into your release artifact (produced by `aorg build` in CI)—never skip proof attestation (`ProofPolicy.Production` rejects unverified bundles).

---

## 6. Human Gates & Enterprise AuthZ in Azure

For production `role` gates (`Manager`, `TechLead`, `CFO`):
1. Map each `.aorg` role name to a **Microsoft Entra ID security group** in your approval service.
2. When `request_approval` fires, post an **Adaptive Card in Microsoft Teams** (or a Slack/GitHub action) displaying `ActorName`, `RoleName`, and the cryptographic **`BoundHash`** (e.g., exact PR `diff_hash`).
3. When the human clicks **Approve**, validate their Entra ID JWT + group membership on your backend before feeding `ApprovalGranted(role, payload_hash)` back into `OrgActorGrain` or LangGraph `Command(resume=...)`.

---

## 7. CI/CD Formal Verification Gate (GitHub Actions)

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

      # 1. Fail PR immediately if any static taint wall, tunable bound, or actor invariant fails
      - run: dotnet run --project src/core/AutoOrg.Cli -- verify examples/SimpleSupportDesk/desk.aorg

      # 2. Seal proof-carrying OrgBundle for both MAF & LangGraph deployments
      - run: dotnet run --project src/core/AutoOrg.Cli -- build examples/SimpleSupportDesk/desk.aorg -o dist/desk.orgir.json

      # 3. Classify deployment impact (safe law_sha256 hot-swap vs contract_sha256 redeploy)
      - run: dotnet run --project src/core/AutoOrg.Cli -- diff main-desk.aorg examples/SimpleSupportDesk/desk.aorg || true

      # 4. Run full .NET + Python golden conformance & Z3 SMT test suites
      - run: dotnet test AutoOrg.slnx
```

> **Zero-Rebuild Hot-Swap**: If `aorg diff` reports `contract_sha256` unchanged (only `law_sha256` changed—e.g. a new rule row, prompt directive, or `tunable` adjustment), your existing tool adapters remain binary-compatible and MAF can hot-swap the verified bundle via `OrgFabricEngine.HotSwapLawBundle(nextBundle)` without recompiling adapters.
