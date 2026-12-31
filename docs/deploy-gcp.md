---
title: Deploying to Google Cloud
description: Cloud Run quick start, Terraform stack (Cloud Run or Compute Engine Orleans VMs + Cloud SQL + Cloud Armor), and aorg deploy gcp CLI.
---

# Deploying `auto-org` to Google Cloud

Three paths run `ghcr.io/danielgerlag/aorg-server:latest` on Google Cloud (proxied automatically through an Artifact Registry remote repository because Cloud Run does not pull from `ghcr.io` directly):

| Path | What it creates | Best for |
| :--- | :--- | :--- |
| **Cloud Run quick start** (`infra/gcp/cloudrun/deploy.sh`) | One Cloud Run service, Secret Manager admin key, two Cloud Storage buckets (`config` + `json_dir` state) | Trying a spec in ~2 minutes with no database |
| **Terraform stack** (`infra/gcp/terraform`) | VPC, Cloud Run or Compute Engine VM MIG (Orleans), Cloud SQL PostgreSQL 16 (private IP), optional Memorystore Redis, Global ALB + Cloud Armor allowlist | Production deployments |
| **`aorg deploy gcp`** | Drives `infra/gcp/terraform` with remote state in Cloud Storage | Managed Terraform workflow from the CLI |

![Google Cloud Terraform architecture: Internet through Global ALB and Cloud Armor to Cloud Run or Compute Engine Orleans MIG, into VPC with Cloud SQL, Memorystore Redis, Cloud NAT, Secret Manager, and Cloud Storage](/diagrams/deploy-gcp.svg)

## Quick start (Cloud Run)

Needs an authenticated `gcloud` and a billed project:

```bash
PROJECT=my-project infra/gcp/cloudrun/deploy.sh path/to/org.aorg
PROJECT=my-project infra/gcp/cloudrun/deploy.sh org.orgir.json
PROJECT=my-project PUBLIC=1 infra/gcp/cloudrun/deploy.sh org.aorg    # disable Cloud Run IAM
PROJECT=my-project infra/gcp/cloudrun/teardown.sh
```

With `PUBLIC=0` (default), connect through the local proxy so `gcloud` attaches your identity token:

```bash
gcloud run services proxy aorg --region us-central1 --port 8080
KEY=$(gcloud secrets versions access latest --secret aorg-admin-api-key)
curl http://localhost:8080/healthz
curl -H "X-AutoOrg-Api-Key: $KEY" http://localhost:8080/v1/state
```

## Deploy with the CLI (`aorg deploy gcp`)

```bash
aorg deploy gcp --project my-project --region us-central1 --dry-run
aorg deploy gcp examples/learning-curve/01-hello-actor.aorg --project my-project --region us-central1
aorg deploy gcp path/to/org.orgir.json --project my-project --model-provider vertex --model-id gemini-2.5-flash
aorg deploy gcp --project my-project --platform compute --orleans-provider postgres --replicas 2
aorg undeploy gcp --project my-project --region us-central1
```

Terraform keeps the keys you pass, and the ones it generates, in plain text in its state in the bucket `<project>-aorg-tfstate`, so limit who can read that bucket. While a deploy runs, they are also in a plan file in a temporary folder that only your user account can read. If a deploy is killed, the next one removes that folder.

## Terraform stack directly

```bash
cd infra/gcp/terraform
terraform init
terraform apply -var project_id=my-project -var allowed_cidr=203.0.113.4/32
terraform output app_url
gcloud secrets versions access latest --secret auto-org-admin-api-key
```

| Variable | Default | Notes |
| :--- | :--- | :--- |
| `project_id` / `allowed_cidr` | required | Target GCP project and Cloud Armor allowlist CIDR. |
| `platform` | `cloudrun` | `cloudrun` or `compute` (Container-Optimized OS MIG for Orleans clustering). |
| `orleans_provider` | `none` | `postgres` (Cloud SQL) or `redis` (Memorystore) when `platform = "compute"`. |
| `domain` | empty | Optional custom domain for a Google-managed TLS certificate on the Global ALB. |
| `model_provider` / `model_id` | `none` / empty | `vertex` (see [Google Vertex AI](/vertex)), `openrouter`, or `foundry`. |
| `files_bucket_name` | empty | Optional Cloud Storage bucket for `[files]` (`backend = "gcs"`), e.g., cross-node sandbox workspace archives. Grants the runtime service account `roles/storage.objectAdmin`. |
| `sandbox_backend` | `none` | Optional agent sandbox backend (`e2b`, `daytona`, `k8s_agent_sandbox`, `local_dir`). Emits `[threads]` and `[sandboxes]` in `aorg.toml`. |
| `sandbox_api_url` | empty | Optional API URL (`api_url` for `e2b`/`daytona`, `api_endpoint` for `k8s_agent_sandbox`). |
| `sandbox_api_key` | empty | Optional sandbox API key or Kubernetes bearer token. Stored in Secret Manager as `<name>-sandbox-api-key` and injected as `SANDBOX_API_KEY`. |
| `sandbox_workspace_archive` | `none` | `none` or `filestore`. Setting `filestore` requires `files_bucket_name` so archives persist in Cloud Storage. |
| `sandbox_k8s_namespace` | empty | Optional Kubernetes namespace for `k8s_agent_sandbox`. |
| `sandbox_k8s_template` | empty | Optional `SandboxTemplate` name for `k8s_agent_sandbox`. |

## Gotchas

- **Cloud Run `/healthz` path:** Google's `run.app` front end intercepts `/healthz` before it reaches the container. Call `/healthz/` (trailing slash) on `run.app` URLs, or use the Terraform Global ALB (which forwards `/healthz`).
- **Cloud Run `Authorization` header:** Cloud Run IAM consumes `Authorization: Bearer <id-token>`, so pass the AutoOrg admin key in `X-AutoOrg-Api-Key`.
- **Single writer on Cloud Storage:** The Cloud Run quick start uses `json_dir` on a GCS bucket and fixes `min_instances = max_instances = 1`. Use the Terraform stack with Cloud SQL PostgreSQL for multi-replica or `api` mode.
- **Shared server config:** See [No-Code Server Reference](/server) for ingress HMAC signing, approval authentication, and [Persistence & Recovery](/persistence).
