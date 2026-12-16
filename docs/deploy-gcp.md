---
title: Deploying to Google Cloud
description: Cloud Run, Compute Engine VMs with Orleans clustering, Cloud SQL for PostgreSQL 16, Secret Manager, and a Cloud Armor allowlist.
---

# Deploying `auto-org` to Google Cloud

Because `auto-org` separates verified law (`.aorg` compiled to `OrgBundle`), environment bindings, and leaf adapters, a Google Cloud deploy changes bindings and infrastructure only. The `.aorg` spec stays put. The same split is documented in [Deploying to AWS](./deploy-aws.md) and [Deploying to Azure](./deploy-azure.md).

There are three ways in:

| Path | What it creates | Use it for |
| :--- | :--- | :--- |
| [Cloud Run quick start](#cloud-run-quick-start) (`infra/gcp/cloudrun/deploy.sh`) | One Cloud Run service, the admin API key in Secret Manager, and two Cloud Storage buckets: one for the org and bindings, one for `json_dir` actor state | Trying a spec. One `gcloud` command, no database, about two minutes |
| [Terraform stack](#terraform-stack) (`infra/gcp/terraform`) | A VPC, Cloud Run or a managed instance group of VMs, Cloud SQL for PostgreSQL 16 on a private IP, Memorystore for Redis when Orleans uses it, Secret Manager, and a global external Application Load Balancer with a Cloud Armor allowlist and an optional managed certificate | Anything you keep |
| [`aorg deploy gcp`](#deploy-with-the-cli) | The Terraform stack, driven by the `aorg` CLI with remote state in Cloud Storage | The same stack without managing Terraform state yourself |

All three run the published `ghcr.io/danielgerlag/aorg-server` image. Cloud Run pulls only from Artifact Registry, Container Registry, and Docker Hub, so each path creates an Artifact Registry remote repository that proxies `ghcr.io` and runs the image from there. Pass your own Artifact Registry image to skip the proxy.

The process listens on `127.0.0.1` unless `AORG_HOST` or `--host` is set. Every path sets `AORG_HOST=0.0.0.0`.

---

## Cloud Run quick start

`infra/gcp/cloudrun/deploy.sh` needs only an authenticated `gcloud` and a project with billing.

```bash
PROJECT=my-project infra/gcp/cloudrun/deploy.sh path/to/org.aorg     # your spec, compiled on boot
PROJECT=my-project infra/gcp/cloudrun/deploy.sh org.orgir.json       # a sealed bundle
PROJECT=my-project PUBLIC=1 infra/gcp/cloudrun/deploy.sh org.aorg    # allow unauthenticated callers
PROJECT=my-project infra/gcp/cloudrun/teardown.sh
```

| Variable | Default | What it does |
| :--- | :--- | :--- |
| `PROJECT` | `gcloud config get-value project` | Project for every resource |
| `REGION` | `us-central1` | Region for the service, buckets, and repository |
| `SERVICE` | `aorg` | Service name and resource prefix |
| `IMAGE` | `ghcr.io/danielgerlag/aorg-server:latest` | A `ghcr.io` image is pulled through `<SERVICE>-ghcr` |
| `PUBLIC` | `0` | `0` keeps Cloud Run IAM on: every request needs a Google identity token. `1` turns the invoker check off |
| `LABEL` | `auto-org` | Value of the `project` label |

The script is idempotent. Running it again uploads the org and bindings and replaces the running service, so the service is unavailable for the length of the update. The script creates:

- The Artifact Registry remote repository `<SERVICE>-ghcr`
- The Secret Manager secret `<SERVICE>-admin-api-key`, generated on the first run and never printed
- The service account `<SERVICE>-run`, with access to that secret and the two buckets only
- `gs://<project>-<SERVICE>-config` with `aorg.toml` and the org, mounted read-only at `/config`
- `gs://<project>-<SERVICE>-state`, mounted at `/state`, where `[actors] backend = "json_dir"` writes `/state/actors`
- The Cloud Run service: second-generation execution environment, 1 vCPU, 1 GiB, CPU always allocated so reminders fire between requests, a 3600 second request timeout for `/api/stream`, and exactly one instance

`json_dir` allows one writer, so the service keeps minimum and maximum instances at 1. An update stops the old service before the new one starts, because a Cloud Run rollout would otherwise run two revisions against the same bucket. State survives the update and an instance restart because it lives in the bucket.

The run.app URL is HTTPS with a Google-managed certificate. With `PUBLIC=0`, open it through the local proxy, which adds the identity token:

```bash
gcloud run services proxy aorg --region us-central1 --port 8080
KEY=$(gcloud secrets versions access latest --secret aorg-admin-api-key)
curl http://localhost:8080/healthz
curl -H "X-AutoOrg-Api-Key: $KEY" http://localhost:8080/v1/state
```

Cloud Run IAM uses the `Authorization` header for the identity token, so send the admin key in `X-AutoOrg-Api-Key` when you call the run.app URL directly:

```bash
URL=$(gcloud run services describe aorg --region us-central1 --format 'value(status.url)')
curl -H "Authorization: Bearer $(gcloud auth print-identity-token)" "$URL/healthz/"
```

Google's front end for run.app URLs reserves some paths that end in `z`, so `GET /healthz` on a run.app URL returns Google's 404 page before it reaches the container. Use `/healthz/` (the server matches the trailing slash), or the load balancer of the Terraform stack, which forwards `/healthz`. The container's startup and liveness probes call `/healthz` inside the instance and are not affected.

With `PUBLIC=1`, `admin_api_key` still guards `GET /v1/state`, the UI, and approvals, but `POST /v1/ingress` is open to the internet. Use the Terraform stack when callers must come from a known address range.

---

## Terraform stack

`infra/gcp/terraform` is a root module. It needs Terraform 1.5 or later, pins `hashicorp/google` 8.12.0, `hashicorp/random` 3.9.1, and `hashicorp/http` 3.6.3, and ships a lock file. It does not declare a backend: add one, use local state, or let [`aorg deploy gcp`](#deploy-with-the-cli) keep the state in Cloud Storage.

```bash
cd infra/gcp/terraform
terraform init
terraform apply -var project_id=my-project -var allowed_cidr=203.0.113.4/32
terraform output app_url
gcloud secrets versions access latest --secret auto-org-admin-api-key
```

Use it from another configuration with a Git source:

```hcl
module "aorg" {
  source       = "github.com/danielgerlag/auto-org//infra/gcp/terraform?ref=main"
  project_id   = "my-project"
  allowed_cidr = "203.0.113.0/24"
}
```

The module configures the `google` provider itself (project, region, and `default_labels`), so call it as a root module or as a module without `count` or `for_each`.

### Architecture

![Google Cloud Terraform architecture: Internet through Global ALB and Cloud Armor to Cloud Run or Compute Engine Orleans MIG, into VPC with Cloud SQL, Memorystore Redis, Cloud NAT, Secret Manager, and Cloud Storage](/diagrams/deploy-gcp.svg)

| AWS piece | Google Cloud piece | Notes |
| :--- | :--- | :--- |
| ECS on Fargate | Cloud Run (`platform = "cloudrun"`) | One service, `instance_count` minimum instances |
| ECS tasks as an Orleans silo mesh | Managed instance group (`platform = "compute"`) | Container-Optimized OS VMs, one `aorg-server` container each |
| Application Load Balancer | Global external Application Load Balancer | Serverless NEG for Cloud Run, instance group backend for VMs |
| `AllowedCidr` security group rule | Cloud Armor security policy | Allow `allowed_cidr`, default rule `deny(403)` |
| ACM certificate, `CertificateArn` | Google-managed certificate, `domain` | HTTPS on 443, port 80 redirects |
| RDS for PostgreSQL 16 | Cloud SQL for PostgreSQL 16 (`db-g1-small`) | Private IP through private services access |
| ElastiCache for Redis | Memorystore for Redis | `orleans_provider = "redis"` |
| Secrets Manager | Secret Manager | Read by the runtime service account only |
| `TaskNetwork=nat` | `vpc_egress = "all-traffic"` with Cloud NAT | VMs always use Cloud NAT |
| `StateStore=efs` | `state_store = "gcs"` | Cloud Storage volume, one writer |
| Graviton (`CpuArchitecture=ARM64`) | Tau T2A (`cpu_architecture = "ARM64"`) | `platform = "compute"` only |
| CloudWatch Logs | Cloud Logging | Cloud Run logs, and the `gcplogs` Docker driver on the VMs |

### Variables

| Variable | Default | What it does |
| :--- | :--- | :--- |
| `project_id` | required | Project for every resource |
| `allowed_cidr` | required | IPv4 CIDR that Cloud Armor admits. There is no `0.0.0.0/0` default |
| `region` | `us-central1` | Region for compute, Cloud SQL, Memorystore, and the subnet |
| `name` | `auto-org` | Prefix for resource names, 2 to 20 lowercase characters |
| `project_label`, `labels` | `auto-org`, `{}` | Every resource that takes labels gets `project=<project_label>` plus `labels` |
| `platform` | `cloudrun` | `cloudrun` or `compute` |
| `image` | `ghcr.io/danielgerlag/aorg-server:latest` | A `ghcr.io` image is pulled through `<name>-ghcr` |
| `server_mode` | auto (`api` when no org) | Optional override (`api` or `appliance`). Empty defaults to `api` when `org_file` and `org_url` are empty, or `appliance` when an org is supplied. See [API mode](#api-mode) |
| `state_store` | `postgres` | `gcs` keeps `json_dir` state in a bucket. See [State in Cloud Storage](#state-in-cloud-storage) |
| `org_file` | empty | Optional local `.aorg` or `.orgir.json` to run in `appliance` mode |
| `org_url` | empty | Optional HTTPS URL read at apply time when `org_file` is empty. Leave both empty for `api` mode |
| `proof_policy` | empty | Optional `AORG_PROOF_POLICY` override (`dev` or `strict_formal`). Empty uses server defaults |
| `instance_count` | `1` | Cloud Run minimum instances, or the VM count |
| `max_instance_count` | `1` | Cloud Run maximum instances (keep `1` for non-clustered `appliance` mode) |
| `cloudrun_cpu`, `cloudrun_memory` | `1`, `1Gi` | Cloud Run container vCPU (`1`, `2`, `4`, `6`, or `8`) and memory limit (`cloudrun` only) |
| `cloudrun_concurrency` | `250` | Cloud Run `max_instance_request_concurrency`, from `1` to `1000` (`cloudrun` only) |
| `mock_tools` | `false` | Set `true` to enable `AORG_MOCK_TOOLS=true` for testing specs that declare tools without live bindings |
| `orleans_provider` | `none` | `postgres` or `redis` runs the VMs as one Orleans silo mesh. Needs `platform = "compute"` |
| `redis_tier`, `redis_memory_size_gb` | `BASIC`, `1` | Memorystore tier and size when `orleans_provider = "redis"` |
| `load_balancer` | `true` | `false` serves the run.app URL directly. Needs `platform = "cloudrun"` and `allowed_cidr = "0.0.0.0/0"` |
| `domain` | empty | DNS name for a Google-managed certificate and HTTPS on 443 |
| `lb_timeout_sec` | `3600` | Cloud Run request timeout and VM backend timeout, so a quiet `/api/stream` stays open |
| `vpc_egress` | `private-ranges-only` | Cloud Run Direct VPC egress. `all-traffic` adds Cloud NAT |
| `subnet_cidr` | `10.42.0.0/20` | Subnet for Cloud Run egress and the VMs |
| `db_tier`, `db_name`, `db_user` | `db-g1-small`, `aorg`, `aorgadmin` | Cloud SQL Enterprise edition settings. See [Database sizing and per-instance connection footprint](#database-sizing-and-per-instance-connection-footprint) |
| `db_max_pool_size` | `0` (auto) | Max PostgreSQL pool size per instance (`AORG_PG_MAX_POOL_SIZE`). `0` sizes the pool to `db_tier` (`12` for `db-f1-micro`, `20` for `db-g1-small`, `24` for larger tiers) |
| `db_deletion_protection` | `false` | `false` deletes the database on destroy |
| `cpu_architecture`, `machine_type`, `zones` | `X86_64`, `e2-small`, all zones | VM settings for `platform = "compute"` |
| `enable_admin_port` | `false` | Sets `AORG_ADMIN_PORT=8081`. The load balancer stays on 8080 |
| `model_provider` | `none` | `foundry` or `vertex` writes provider bindings for every tier name the shipped examples use |
| `model_id` | empty | Model id (`gpt-5.4-mini` for `foundry`, `gemini-3.5-flash` for `vertex` when empty) |
| `vertex_location` | `global` | Vertex AI location written to `[vertex]` and `GOOGLE_CLOUD_LOCATION` when `model_provider = "vertex"` |
| `foundry_endpoint`, `azure_tenant_id`, `azure_client_id`, `azure_client_secret` | empty | Foundry settings. The client secret is stored in Secret Manager as `<name>-azure-client-secret` |
| `vertex_api_key`, `bedrock_api_key` | empty | Model provider API keys for orgs that use Vertex AI or Amazon Bedrock tiers. Stored in Secret Manager as `<name>-vertex-api-key` and `<name>-bedrock-api-key`, and set as `VERTEX_API_KEY` and `AWS_BEARER_TOKEN_BEDROCK` |

The module rejects combinations that cannot work: Orleans on Cloud Run, `server_mode = "api"` with an Orleans provider, `state_store = "gcs"` on VMs or with `server_mode = "api"`, a `domain` without the load balancer, and ARM64 on Cloud Run.

### What the stack creates

- The APIs it needs (left enabled on destroy)
- A VPC with one subnet and Private Google Access, a `/20` private services access range and its peering when Cloud SQL or Memorystore is in the stack, and Cloud NAT when the VMs or `vpc_egress = "all-traffic"` need it
- Cloud SQL for PostgreSQL 16, Enterprise edition, `db-g1-small`, 10 GB SSD, private IP only, `ENCRYPTED_ONLY` connections, no automated backups, and the `aorg` database and user
- The Secret Manager secrets `<name>-admin-api-key`, `<name>-cluster-secret`, `<name>-db-password`, and `<name>-orleans-conn` when Orleans is on. Values are generated by Terraform without punctuation, so `aorg.toml` can interpolate them into one Npgsql connection string
- The service account `<name>-run` with `secretAccessor` on those secrets and read access to the config bucket
- `gs://<name>-config-<suffix>` with `aorg.toml` and the org
- The Cloud Run service, or the instance template, health check, and regional managed instance group
- The load balancer: a global address, the Cloud Armor policy `<name>-allowlist`, a backend service, a URL map, an HTTP proxy and forwarding rule, and with `domain` a managed certificate, an HTTPS proxy, and a redirect from port 80

Terraform state holds the generated passwords. Keep the backend private.

#### Database sizing and per-instance connection footprint

Every `aorg-server` instance shares one pooled `NpgsqlDataSource` across actors, inbox, reminders, deferred approvals, and matching Postgres memory stores. The module sets `AORG_PG_MAX_POOL_SIZE` (and writes `[actors] max_pool_size = "${AORG_PG_MAX_POOL_SIZE}"`) so each instance stays below Cloud SQL's `max_connections` (which reserves slots for superusers and Cloud SQL internals) and sheds load cleanly with HTTP `503` (`code: "store_unavailable"`, `Retry-After`) instead of exhausting database connections.

| `db_tier` | RAM | Default `max_connections` | Approx. usable | Auto `db_max_pool_size` | Notes |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `db-f1-micro` | 0.6 GB | 25 | ~18–20 | `12` | Light trials only (single instance, low concurrency; memory saturates quickly under load) |
| `db-g1-small` (default) | 1.7 GB | 50 | ~40–45 | `20` | Default single-instance stack, including 2× rolling deploy headroom |
| `db-custom-1-3840` | 3.75 GB | 100 | ~90 | `24` | Multi-instance stacks, or Orleans on Postgres with a lower `db_max_pool_size` |
| `db-custom-2-7680` | 7.5 GB | 200 | ~190 | `24` | Higher concurrency, larger replica counts, or Orleans on Postgres |

- **Appliance mode (`orleans_provider = "none"`):** up to `db_max_pool_size` connections per instance, including 2 long-lived `LISTEN` connections (reminders + inbox) and at most `max(1, (db_max_pool_size - 2) / 2)` concurrent advisory-lock connections so queries and inbox writes retain headroom.
- **API mode (`server_mode = "api"`):** same shared pool, with 1 shared inbox `LISTEN` connection, 1 org-registry `LISTEN` connection, plus 1 reminder `LISTEN` connection per mounted org. Size `db_max_pool_size` well above `2 + mounted_orgs` so listeners cannot exhaust the pool before request load arrives.
- **Rolling deploys and multiple replicas:** budget for peak live replicas during a rollout — up to `2 × max(instance_count, max_instance_count)` instances on Cloud Run, or `instance_count + min(instance_count, 4)` VMs on Compute Engine (the MIG uses `max_surge_fixed = 4`). Keep `peak_replicas × db_max_pool_size` below the tier's usable `max_connections` by raising `db_tier` or lowering `db_max_pool_size`.
- **`orleans_provider = "postgres"`:** Orleans opens its own ADO.NET Npgsql pool (`Maximum Pool Size=${db_max_pool_size}` in `<name>-orleans-conn`) in addition to the app's pool. Budget `peak_replicas × 2 × db_max_pool_size` connections — for example, with `instance_count = 2` (4 VMs during rollout), use `db-custom-1-3840` with `db_max_pool_size = 10` (80 connections) or `db-custom-2-7680` with `db_max_pool_size = 20` (160 connections).

### Health and access

```bash
APP=$(terraform output -raw app_url)
KEY=$(gcloud secrets versions access latest --secret "$(terraform output -raw admin_api_key_secret)")
curl "$APP/healthz"
curl -H "Authorization: Bearer $KEY" "$APP/v1/state"
```

A new load balancer answers after a few minutes. Until then the address returns connection errors or 404. The Cloud Run service's own URL (`run_url`) admits only load balancer traffic and returns 404 to direct calls.

`/healthz` returns 200 with `mode`, `cluster`, `org`, `podIp`, and `podName`. Admin reads such as `GET /v1/state/{actor}/{key}` return 401 without the admin key. A browser that opens `app_url` is redirected to `/ui/login`; the session cookie is not marked Secure, so use `domain` for anything beyond a trial.

### HTTPS

Set `domain` to a name you control and point its A record at `load_balancer_ip`:

```bash
terraform apply -var project_id=my-project -var allowed_cidr=203.0.113.4/32 -var domain=aorg.example.com
terraform output load_balancer_ip     # create the A record for aorg.example.com
gcloud compute ssl-certificates describe "$(terraform output -raw certificate)" --global \
  --format 'value(managed.status,managed.domainStatus)'
```

The certificate moves from `PROVISIONING` to `ACTIVE` once DNS resolves to the load balancer, usually within 15 to 60 minutes. Port 80 then redirects to 443. The run.app URL of the Cloud Run service always has its own Google-managed certificate, which `load_balancer = false` exposes directly.

### The allowlist

`allowed_cidr` is the only address range Cloud Armor admits. Every other client gets 403 from the load balancer before the request reaches Cloud Run or a VM. `admin_api_key` authenticates admin reads, but not `POST /v1/ingress`, which is why the stack requires `allowed_cidr` and has no `0.0.0.0/0` default.

A client behind a NAT pool or a VPN can reach the load balancer from several addresses. Use a prefix that covers all of them. `load_balancer = false` with `allowed_cidr = "0.0.0.0/0"` removes the load balancer and the allowlist, and serves the run.app URL to any caller.

### Private networking

Cloud SQL and Memorystore have private addresses only, from the private services access range peered into the stack VPC. Neither has a public IP.

On Cloud Run, Direct VPC egress places the instances' outbound traffic in the stack subnet. `vpc_egress = "private-ranges-only"` (the default) sends private addresses through the VPC and everything else, such as a model endpoint, straight to the internet. `all-traffic` sends everything through the VPC and adds Cloud NAT. The Cloud Run ingress setting admits only the load balancer.

The VMs have no public IP. They reach Google APIs through Private Google Access and the internet through Cloud NAT. Firewall rules admit port 8080 from Google's health check ranges, and ports 8080, 8081, 11111, and 30000 between the stack's VMs. There is no SSH rule.

### Orleans clustering

`orleans_provider = "postgres"` or `"redis"` runs the VMs as one Orleans silo mesh. Each container gets `AORG_CLUSTER=orleans`, `ORLEANS_PROVIDER`, `ORLEANS_STORAGE_CONN` from Secret Manager, and `POD_IP` set to the VM's internal address, which the silo advertises. Silo port 11111 and gateway port 30000 are open between the VMs. Orleans mode does not serve the embedded UI, so the stack sets `AORG_UI=false`.

```bash
terraform apply -var project_id=my-project -var allowed_cidr=203.0.113.4/32 \
  -var platform=compute -var orleans_provider=postgres -var instance_count=2
curl -H "X-AutoOrg-Api-Key: $KEY" "$APP/ring"
```

| Provider | Store | Setup |
| :--- | :--- | :--- |
| `postgres` | The stack's Cloud SQL database | Before `aorg-server` starts, each VM runs `postgres:16-alpine` (from `mirror.gcr.io`), downloads the Orleans 10.4.2 ADO.NET scripts, checks their SHA-256 hashes, and applies them in one transaction under an advisory lock when `orleansquery` does not exist yet |
| `redis` | Memorystore for Redis 7.2, `BASIC` tier by default, AUTH on, `maxmemory-policy noeviction` | No schema step |

Cloud Run instances cannot accept connections from each other, so Orleans needs `platform = "compute"`. With more than one Cloud Run instance and no Orleans, every instance shares the Cloud SQL actor store, and `GET /v1/state` returns the actors of the instance that handled the request.

Memorystore in-transit encryption uses a per-instance certificate authority that the server image does not trust, so the stack leaves it off and relies on the private network and AUTH. A `BASIC` instance does not keep data through a node replacement. Use `redis_tier = "STANDARD_HA"` when Redis holds state you keep. Changing `orleans_provider` on an existing stack does not move state or reminders. Orleans reminders fire no sooner than one minute after they are scheduled.

### VMs

`platform = "compute"` runs a regional managed instance group of Container-Optimized OS VMs, `e2-small` by default, with Shielded VM, OS Login, and no public IP. Cloud-init installs a systemd unit that downloads the bindings and the org from the config bucket, reads the secrets from Secret Manager into an env file (mode 600), and runs `aorg-server` with host networking and the `gcplogs` log driver. The unit restarts the container after a crash, and the group's autohealing replaces a VM whose `/healthz` fails for 30 seconds after the first 5 minutes.

A change to the org, the bindings, the image, or the environment creates a new instance template, and the group brings up new VMs before it removes the old ones.

`cpu_architecture = "ARM64"` uses Container-Optimized OS for arm64 and `t2a-standard-1`. Tau T2A is offered only in some zones, so set `zones` (in `us-central1`: `["us-central1-a", "us-central1-b", "us-central1-f"]`). The published image is multi-arch.

### API mode

`server_mode = "api"` runs the multi-org control plane instead of one org. No org is uploaded. The org registry and its `LISTEN/NOTIFY` channel use the Cloud SQL database, so every instance sees a deploy, pause, resume, or upgrade within about a second. The registry endpoints are in [No-code server](./server.md).

```bash
jq -n --rawfile src org.aorg '{aorgSource: $src}' |
  curl -sS -X POST "$APP/v1/orgs/acme/deploy" -H "Authorization: Bearer $KEY" -H 'content-type: application/json' -d @-
```

### State in Cloud Storage

`state_store = "gcs"` creates `gs://<name>-state-<suffix>`, mounts it into the Cloud Run instance at `/state` (owned by the container user, UID 1654), and binds `[actors] backend = "json_dir"` under `/state/actors`. Cloud SQL is not created. File stores allow a single writer, so the stack pins Cloud Run to one instance and replaces the service on every change to it instead of rolling a new revision next to the old one. Updates are therefore not zero-downtime; use `state_store = "postgres"` when the service must stay up during a change. This is the counterpart of `StateStore=efs` on AWS.

### Models

`model_provider = "vertex"` enables `aiplatform.googleapis.com`, grants the runtime service account `roles/aiplatform.user`, sets `GOOGLE_CLOUD_PROJECT` and `GOOGLE_CLOUD_LOCATION` (from `vertex_location`, default `global`), and writes `[vertex]` plus `[models.tiers]` (`protocol = "generate_content"`) and `[judges.decision_tiers."fast-judge"]` (`mode = "constrained_token"`) using `model_id` (default `gemini-3.5-flash`). Calls authenticate with Application Default Credentials through the attached service account unless `--vertex-api-key` is also supplied. See [Google Vertex AI](./vertex.md).

`model_provider = "foundry"` writes `[foundry]` and the same deployment for every tier name the shipped examples use, and injects `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET` from Secret Manager. Model settings are in [Runtimes](./runtimes.md). With `vpc_egress = "private-ranges-only"`, Cloud Run reaches the model endpoint directly. Changing the client secret writes a new Secret Manager version and rolls the Cloud Run revision or the VMs, so running servers pick it up.

### Teardown

```bash
PROJECT=my-project infra/gcp/terraform/teardown.sh -var project_id=my-project -var allowed_cidr=203.0.113.4/32
```

The script runs `terraform destroy` and then lists anything in the project that still carries the `project` label. Cloud SQL is deleted without a final backup. Its instance name cannot be reused for about a week, which is why the stack adds a random suffix. The private services access peering is released with the VPC. Enabled APIs stay enabled.

Cloud Run releases the subnet addresses it reserved for Direct VPC egress one to two hours after the service is deleted, and the subnet and VPC cannot be deleted until then. With `platform = "cloudrun"`, the first `terraform destroy` therefore usually deletes everything except the subnet and the VPC and then fails with `resourceInUseByAnotherResource`. The teardown script retries every 10 minutes (`RETRY_WAIT`, `DESTROY_ATTEMPTS`). With the CLI, run `aorg undeploy gcp` again later. The leftover subnet and VPC are not billed.

---

## Deploy with the CLI

`aorg deploy gcp` runs the same module, embedded in the `aorg` binary, with Terraform on your machine. Install Terraform 1.5 or later, and sign in with application default credentials (`gcloud auth application-default login`, or `GOOGLE_APPLICATION_CREDENTIALS` for a service account key).

```bash
aorg deploy gcp --project my-project --dry-run
aorg deploy gcp examples/learning-curve/01-hello-actor.aorg --project my-project
aorg deploy gcp --project my-project --platform compute --orleans-provider postgres --instance-count 2
aorg deploy gcp --project my-project --domain aorg.example.com
aorg undeploy gcp --project my-project
```

| Option | Default | What it does |
| :--- | :--- | :--- |
| `--stack` | `auto-org` | Resource name prefix and state prefix |
| `--project` | `GOOGLE_CLOUD_PROJECT`, `CLOUDSDK_CORE_PROJECT`, or the service account project | Project |
| `--region` | `GOOGLE_CLOUD_REGION`, `CLOUDSDK_COMPUTE_REGION`, or `us-central1` | Region |
| `--platform` | `cloudrun` | `compute` for VMs. `--orleans-provider` alone selects `compute` |
| `--orleans-provider`, `--instance-count`, `--server-mode`, `--image`, `--domain` | | The matching Terraform variables |
| `--cpu`, `--memory`, `--concurrency` | `1`, `1Gi`, `250` | Cloud Run container vCPU, memory, and `max_instance_request_concurrency` (`cloudrun_cpu`, `cloudrun_memory`, `cloudrun_concurrency`) |
| `--db-max-pool-size` | `0` (auto) | Max PostgreSQL pool size per instance: `0` (auto by `db_tier`) or `4`–`200` (`db_max_pool_size` / `AORG_PG_MAX_POOL_SIZE`) |
| `--mock-tools`, `--no-mock-tools` | `false` | Enable or disable `AORG_MOCK_TOOLS=true` (`mock_tools`) |
| `--model-provider`, `--model-id`, `--vertex-location` | `none`, auto, `global` | Model provider (`none`, `foundry`, or `vertex`), model id, and Vertex AI location |
| `--foundry-endpoint`, `--azure-tenant-id`, `--azure-client-id`, `--azure-client-secret` | | Foundry settings. Also read from `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET` |
| `--vertex-api-key`, `--bedrock-api-key` | | A [Vertex AI](./vertex.md#api-keys) or [Amazon Bedrock](./bedrock.md#api-keys) API key. Passed to Terraform in the environment, never saved with the stack variables, never read from your environment, and printed as `***`. Pass them on every deploy that should keep them |
| `--allowed-cidr` | see below | `allowed_cidr` |
| `--var key=value` | | Any other variable, such as `--var vpc_egress=all-traffic` or `--var zones=us-central1-a,us-central1-b`. Repeatable |
| `--label key=value` | `project=auto-org` | Labels. Repeatable. `project` sets `project_label` |
| `--state-bucket` | `<project>-aorg-tfstate` | Bucket for Terraform state and the saved variables |
| `--module` | embedded | A module directory to run instead of the embedded copy |
| `--terraform` | `terraform` | Terraform binary |
| `--dry-run` | | `terraform plan`. With `--destroy`, `terraform plan -destroy` |
| `--destroy` | | `terraform destroy`, then delete the saved variables |

On the first deploy the CLI creates the state bucket (versioned, uniform access, public access prevention), runs `terraform init` with a `gcs` backend under the stack prefix, and saves the variables it passed as `gs://<state-bucket>/<stack>/aorg.tfvars.json`. Later deploys start from those saved variables, so `aorg deploy gcp --instance-count 3` changes only the instance count, and the saved region stays in effect unless `--region` is passed. The CLI saves the variables only after Terraform has produced a valid plan, so a rejected change leaves the previous settings in place, and it applies that plan. A dry run against a project without a state bucket plans with local state and creates nothing.

Interrupting the CLI with Ctrl+C asks Terraform to stop gracefully. The CLI waits for Terraform to finish the operations in flight and release the state lock, and ends the process only if it has not exited after five minutes.

A `.aorg` argument is verified with `aorg build` and deployed as a `.orgir.json` bundle (with `proof_policy = "dev"`). The config bucket object name (`org-<sha256>.orgir.json`) and `AORG_CONFIG_HASH` are keyed on the bundle's canonical IR hash (`ir_sha256`, independent of certificate `issuedAt`), so redeploying an unchanged spec produces an empty Terraform plan (no Cloud Storage object rewrite, no Cloud Run revision, and no `state_store = "gcs"` service replacement), while a changed spec rolls out the new bundle. A deploy without a path runs in multi-org `api` mode. The Foundry client secret reaches Terraform through `TF_VAR_azure_client_secret`, is never written to the saved variables, and is printed as `***`, so pass it (or set `AZURE_CLIENT_SECRET`) on every deploy that should keep it.

`--allowed-cidr` sets `allowed_cidr`. When it is omitted on create, the CLI asks `https://checkip.amazonaws.com` four times over separate connections and uses that address with a `/32` prefix. When the answers differ, it stops and asks for `--allowed-cidr`. That default is the egress of the machine running the CLI. Behind a proxy, a VPN, or NAT with rotating egress it often is not the address your browser uses, and Cloud Armor then returns 403. On update, an omitted `--allowed-cidr` keeps the saved value, and an explicit `--var allowed_cidr=<cidr>` skips the lookup as well.

The CLI prints the plan variables, streams Terraform output, and ends with `App URL` and the `gcloud secrets versions access` command for the admin API key. Provider plugins are cached in `~/.aorg/terraform-plugins` unless `TF_PLUGIN_CACHE_DIR` is set.

---

## Secrets and bindings

Neither the Cloud Run service definition nor the VM metadata contains a password or a key. Cloud Run injects them from Secret Manager as environment variables. The VMs read them at boot with the instance's service account.

| Secret | Environment variable |
| :--- | :--- |
| `<name>-admin-api-key` | `ADMIN_API_KEY` |
| `<name>-cluster-secret` | `AORG_CLUSTER_SECRET` |
| `<name>-db-password` | `PG_PASSWORD` |
| `<name>-orleans-conn` | `ORLEANS_STORAGE_CONN` |
| `<name>-azure-client-secret` | `AZURE_CLIENT_SECRET` |
| `<name>-vertex-api-key` | `VERTEX_API_KEY` |
| `<name>-bedrock-api-key` | `AWS_BEARER_TOKEN_BEDROCK` |

The generated `aorg.toml` uses `${VAR}` expansion:

```toml
[actors]
backend = "postgres"
connection_string = "Host=${PG_HOST};Port=5432;Database=${PG_DATABASE};Username=${PG_USER};Password=${PG_PASSWORD};SSL Mode=Require;Trust Server Certificate=true"
max_pool_size = "${AORG_PG_MAX_POOL_SIZE}"

[server]
admin_api_key = "${ADMIN_API_KEY}"
approval_mode = "deferred"

[ingress]
sync_wait_sec = 25
```

The servers connect to Cloud SQL's private IP directly. Do not put a transaction-mode pooler in front of these connections: actor locks are session-level `pg_advisory_lock`, and reminders and the org registry use `LISTEN/NOTIFY`. Approval decisions follow [Human gates](./deploy-aws.md#9-human-gates): with `admin_api_key` set and no HMAC secret or JWT issuer, `POST /v1/approvals/{id}/decide` needs the admin key, and without it the request gets 401 and the gate stays parked.

The durable ingress inbox is on by default, and a synchronous `POST /v1/ingress/...` waits until its entry completes unless `[ingress] sync_wait_sec` caps the wait. Both the Terraform template and `infra/gcp/cloudrun/deploy.sh` write `sync_wait_sec = 25`. `lb_timeout_sec` (Cloud Run request timeout and VM backend timeout, 3600 s here; the HTTPS load balancer's own default is 30 s) is far above it, and so are typical client and proxy timeouts, so a slow request gets `202` with a receipt (`Location: /v1/inbox/{receiptId}`) instead of a `504` while the work continues. Keep `sync_wait_sec` below `lb_timeout_sec` if you lower it. See [Durable ingress inbox](./server.md#durable-ingress-inbox-ingress-inbox).

---

## Gotchas

| Gotcha | What happens | What to do |
| :--- | :--- | :--- |
| `/healthz` on run.app | Google's front end answers `GET /healthz` on a `*.run.app` URL with its own 404 page | Call `/healthz/`, or go through the load balancer. Container probes are not affected |
| Image registry | Cloud Run cannot pull `ghcr.io` images | The stack and the quick start proxy `ghcr.io` through an Artifact Registry remote repository |
| Identity token and admin key | With Cloud Run IAM on, `Authorization` carries the Google identity token | Send the admin key in `X-AutoOrg-Api-Key` |
| Client address | `checkip.amazonaws.com` is the CLI host's egress. A rotating NAT gives a different address per connection | The CLI stops when four checks differ. Pass `--allowed-cidr` with a prefix that covers your egress |
| Load balancer warm-up | A new load balancer returns errors for a few minutes | Retry `/healthz` for up to 10 minutes |
| Managed certificate | The certificate stays `PROVISIONING` until the domain resolves to `load_balancer_ip` | Create the A record first. HTTPS answers once the status is `ACTIVE` |
| Cloud SQL names | A deleted instance name is reserved for about a week | The stack adds a random suffix |
| Private services access on destroy | Cloud SQL holds the peering for a while after the instance is deleted | The stack abandons the peering on destroy, and deleting the VPC removes it |
| Postgres not reachable at boot | The server retries transient database errors for 120 seconds | Set `AORG_STARTUP_RETRY_SEC` to change the budget |
| Subnet in use on destroy | Cloud Run keeps its Direct VPC egress addresses for one to two hours after the service is deleted | Retry the destroy later. The teardown script retries for you |
| Memorystore TLS | The server image does not trust the per-instance CA | The stack keeps Redis on the private network with AUTH and without in-transit encryption |

---

## Cost

At list price in `us-central1`, the Cloud Run quick start is about $0.06 per hour for one always-allocated instance, plus a few cents per month for storage and the secret. The default Terraform stack adds Cloud SQL `db-g1-small` (about $0.05 per hour; `--var db_tier=db-f1-micro` is about $0.015 per hour for light trials), the load balancer forwarding rule (about $0.025 per hour per rule), and the Cloud Armor policy (about $5 per month plus $1 per rule). `platform = "compute"` replaces Cloud Run with `e2-small` VMs (about $0.017 per hour each) and Cloud NAT (about $0.045 per hour plus data). Memorystore `BASIC` 1 GB is about $0.05 per hour. Billing reports lag about a day, so estimate from list price times runtime.
