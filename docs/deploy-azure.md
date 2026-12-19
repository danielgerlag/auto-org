---
title: Deploying to Azure
description: One-click Deploy to Azure templates, aorg deploy azure CLI, Azure Container Apps + PostgreSQL 16, Managed Identity to Microsoft Foundry, and AKS hosting.
---

# Deploying `auto-org` to Azure

Reference ARM templates and scripts for `ghcr.io/danielgerlag/aorg-server:latest` live under `infra/azure/aca/` (Azure Container Apps + PostgreSQL Flexible Server 16 + Managed Identity) and `infra/azure/vm/` (single Ubuntu 24.04 VM + Docker Compose). Your `.aorg` spec does not change between local dev and Azure.

![Azure reference architecture: External World through Azure Ingress to Azure Container Apps or AKS, connecting via Managed Identity to Microsoft Foundry and Azure State and Memory](/diagrams/deploy-azure.svg)

## Quick start with `aorg deploy azure`

`aorg deploy azure` deploys the embedded ACA template using `DefaultAzureCredential` (`az login`, Managed Identity, or service principal env vars) with no local Docker build:

```bash
# Preview changes with ARM What-If
aorg deploy azure --location westus --dry-run

# Deploy a local .aorg spec (verifies, seals, uploads to private Storage, deploys ACA + Postgres 16)
aorg deploy azure examples/learning-curve/01-hello-actor.aorg --location westus

# Deploy with Microsoft Foundry (Managed Identity + automatic RBAC assignment)
aorg deploy azure examples/SimpleSupportDesk/desk.aorg \
  --location westus \
  --model-provider foundry \
  --foundry-endpoint "$FOUNDRY_ENDPOINT" \
  --foundry-resource-id "/subscriptions/<sub>/resourceGroups/<rg>/providers/Microsoft.CognitiveServices/accounts/<name>" \
  --model-id gpt-5.4-mini \
  --judge-model-id Decision-1.1 \
  --judge-mode native_decisions

# Deploy the multi-org control plane (default when no spec/bundle is passed)
aorg deploy azure --location westus --resource-group auto-org-cp-rg

# Tear down
aorg undeploy azure --resource-group auto-org-rg
```

## One-click Deploy to Azure

**Azure Container Apps + PostgreSQL 16 + Managed Identity**

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fdanielgerlag%2Fauto-org%2Fmain%2Finfra%2Fazure%2Faca%2Fazuredeploy.json)

**Single Ubuntu VM + Docker Compose**

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2Fdanielgerlag%2Fauto-org%2Fmain%2Finfra%2Fazure%2Fvm%2Fazuredeploy.json)

| Parameter | Default | Notes |
| :--- | :--- | :--- |
| `imageUri` | `ghcr.io/danielgerlag/aorg-server:latest` | `linux/amd64` server image. |
| `orgSourceUrl` | empty | Optional HTTPS/SAS URL of a `.aorg` or `.orgir.json`. Empty boots multi-org `api` mode. |
| `modelProvider` | `none` | `foundry` (SystemAssigned Managed Identity) or `openrouter` (API key stored as ACA secret). |
| `modelId` / `judgeModelId` | empty | Foundry deployment names or OpenRouter slugs. |
| `allowedCidr` | required | IPv4 CIDR allowed to reach HTTPS ingress (no `0.0.0.0/0` default). |
| `adminApiKey` | required (`>= 16` chars) | ACA secret for `/v1/state`, `/v1/flights`, `/docs`, and `/mission`. |
| `postgresAdminPassword` | required (`>= 12` chars) | ACA only; stored in `postgres-conn` secret (`SSL Mode=Require`). |

Prefer `az` CLI scripts? Use `infra/azure/aca/deploy.sh` and `teardown.sh` (or `infra/azure/vm/`).

## Managed Identity and Azure service mapping

Both `AutoOrg.Runtime.Foundry` (`.NET`) and `autoorg-langgraph` (`Python`) authenticate to Microsoft Foundry via `DefaultAzureCredential` with no API keys in env vars. For isolated code-executing agents on Azure, bind `[sandboxes] backend = "aca_sandbox"` (Azure Container Apps Dynamic Sessions / SandboxGroups) and assign least-privilege Managed Identities via `[sandboxes.profiles.<name>.cloud_identity]` — see [Portable Agent Sandboxes](/sandboxes).

```bash
PRINCIPAL_ID=$(az containerapp identity show -g my-rg -n auto-org-app --query principalId -o tsv)
FOUNDRY_ID=$(az cognitiveservices account show -g my-rg -n my-foundry --query id -o tsv)
az role assignment create \
  --assignee-object-id "$PRINCIPAL_ID" \
  --assignee-principal-type ServicePrincipal \
  --role "Cognitive Services OpenAI User" \
  --scope "$FOUNDRY_ID"
```

| `.aorg` resource | Azure production target |
| :--- | :--- |
| Actors & control-plane registry | Azure Database for PostgreSQL Flexible Server 16 (private VNet subnet) |
| `kv` / `[thread_field]` | Azure Cosmos DB or Azure PostgreSQL |
| `semantic` memory | Foundry IQ / Azure AI Search |
| `artifact` / `log` memory | Azure Blob Storage / WORM Immutable Append Blob |
| Multi-replica clustering | AKS with `--cluster rendezvous` or `--cluster orleans` (see [Deploying to Kubernetes](./deploy-kubernetes.md)) |

## Gotchas

- **ACA template is single-replica by design:** `minReplicas` and `maxReplicas` are fixed to `1` because ACA does not expose pod-to-pod clustering. Use AKS for multi-replica Rendezvous or Orleans clusters.
- **Private PostgreSQL:** The ACA template injects PostgreSQL into a private delegated subnet (`10.40.2.0/24`) with public access disabled. Upgrading an older public-access resource group requires deploying into a new resource group.
- **Ingress timeout:** ACA Envoy drops requests after 240s, so the template sets `[ingress] sync_wait_sec = 25` (requests still running return `202` with a receipt URL).
- **VM template TLS:** `infra/azure/vm` serves plaintext HTTP on port `8080` behind `allowedCidr`; terminate TLS with a reverse proxy for production.
- **Shared server config:** See [No-Code Server Reference](/server) for ingress HMAC signing, Entra ID / OIDC approval auth, and [Persistence & Recovery](/persistence).
