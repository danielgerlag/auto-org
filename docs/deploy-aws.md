---
title: Deploying to AWS
description: ECS Fargate, RDS PostgreSQL, a single-EC2 quick start, and Bedrock task-role access.
---

# Deploying `auto-org` to AWS

Because `auto-org` separates verified law (`.aorg` compiled to `OrgBundle`), environment bindings, and leaf adapters, an AWS deploy changes bindings and infrastructure only. The `.aorg` spec stays put. The same split is documented for Azure in [Deploying to Azure](./deploy-azure.md).

Reference templates and scripts live under `infra/aws/ecs/` (ECS Fargate, an Application Load Balancer, and RDS PostgreSQL 16) and `infra/aws/ec2/` (one EC2 instance and Docker Compose).

Creating the ECS stack takes about 10 minutes, mostly while RDS comes up. Deleting it takes about 5 minutes.

## Launch Stack

Both templates can be created from the CloudFormation console. Publish them first with `scripts/publish-aws-templates.sh` (the keys are below). The buttons open the quick-create form in `us-west-2` with `stackName` filled in.

**ECS Fargate, an ALB, and RDS PostgreSQL 16**

[![Launch Stack](https://s3.amazonaws.com/cloudformation-examples/cloudformation-launch-stack.png)](https://console.aws.amazon.com/cloudformation/home?region=us-west-2#/stacks/quickcreate?templateURL=https%3A%2F%2Fauto-org-templates.s3.us-west-2.amazonaws.com%2Faws%2Fecs%2Flatest%2Faorg-ecs.yaml&stackName=auto-org)

**One EC2 instance and Docker Compose**

[![Launch Stack](https://s3.amazonaws.com/cloudformation-examples/cloudformation-launch-stack.png)](https://console.aws.amazon.com/cloudformation/home?region=us-west-2#/stacks/quickcreate?templateURL=https%3A%2F%2Fauto-org-templates.s3.us-west-2.amazonaws.com%2Faws%2Fec2%2Flatest%2Faorg-ec2.yaml&stackName=auto-org-ec2)

The form is enough. No local image build.

| Parameter | Default | What it does |
| :--- | :--- | :--- |
| `ImageUri` | `ghcr.io/danielgerlag/aorg-server:latest` | linux/amd64 server image from `src/maf/AutoOrg.Server/Dockerfile`. `.github/workflows/publish-aorg-server-image.yml` pushes this name. |
| `OrgSource` | `url` | `url` runs `api` mode when `OrgSourceUrl` is empty, or downloads `OrgSourceUrl` in `appliance` mode. `image` uses the spec baked into the image (`infra/aws/*/deploy.sh` passes `image`). |
| `OrgSourceUrl` | empty | Optional HTTPS or `s3://` URL of a `.aorg` spec or sealed `.orgir.json` bundle. Leave empty to run the multi-org control plane (`api` mode), where orgs are deployed via `/v1/orgs/*` or `/ui`. For `s3://`, set `OrgBucketName` so the task or instance role can `s3:GetObject`. |
| `OrgKind` | `aorg` | ECS only (used when `OrgSourceUrl` is set). `aorg` compiles on boot; `orgir` loads a sealed `.orgir.json` bundle. EC2 infers this from the URL path automatically. |
| `ProofPolicy` | empty | Optional `AORG_PROOF_POLICY` override (`dev` or `strict_formal`). Empty uses server defaults (`strict_formal` for `.orgir.json` bundles; `dev` for `.aorg` specs and `api` mode). |
| `MockTools` | `false` | Set `true` to enable `AORG_MOCK_TOOLS` for testing specs that declare tools without live bindings. |
| `LogLevel` | empty | Optional `AORG_LOG_LEVEL` override (`Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`). Empty uses server defaults (`Microsoft.AspNetCore` at `Warning`). |
| `ModelProvider` | `none` | `bedrock` writes `[bedrock]` bindings and attaches `bedrock:InvokeModel`. `aorg-server` registers the Bedrock driver. `foundry` writes `[foundry]` and injects `FOUNDRY_ENDPOINT` plus `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`. The same model id is written for every tier name the shipped examples use. |
| `DesiredCount` | `1` | ECS task count. With `ClusterMode=none`, `GET /v1/state` is the replica that handled the request. |
| `TaskCpu` | `512` | ECS only. Fargate task CPU units (`256`, `512`, `1024`, `2048`, `4096`, `8192`, `16384`). Must pair with a valid `TaskMemory` size. |
| `TaskMemory` | `1024` | ECS only. Fargate task memory in MiB (e.g. `1024`, `2048`, `4096`). Must pair with `TaskCpu`. |
| `OrleansProvider` | `none` | `postgres` or `redis` runs the tasks as an Orleans silo mesh (`AORG_CLUSTER=orleans`). See [Orleans clustering](#orleans-clustering). |
| `RedisNodeType` | `cache.t4g.micro` | ElastiCache node type when `OrleansProvider=redis`. |
| `AllowedCidr` | required | IPv4 CIDR that may open the ALB (port 80) or the EC2 port 8080. There is no `0.0.0.0/0` default. |
| `AlbIdleTimeout` | `3600` | ECS only. Keeps a quiet `/api/stream` open. The server also sends an SSE comment about every 15 seconds. |

The GHCR package `ghcr.io/danielgerlag/aorg-server` must be public, or Launch Stack cannot pull `ImageUri`. The publish workflow pushes `linux/amd64` and `linux/arm64` on pushes to `main` (`latest` and `sha-<short>`) and on `v*` tags (the semver tag). Versioned templates (`aws/ecs/<tag>/aorg-ecs.yaml`, `aws/ec2/<tag>/aorg-ec2.yaml`) default `ImageUri` to that same tag; the `latest` templates default to `:latest`. `ToolSinkImageUri` defaults to empty, so that workflow does not publish a tool-sink image.

With `OrgSourceUrl` left empty, both templates boot `aorg-server` in multi-org `api` mode backed by PostgreSQL (RDS PostgreSQL 16 on ECS, or Postgres 16 in Docker on EC2), so you can deploy any `.aorg` spec or `.orgir.json` bundle via `/v1/orgs/*` or `/ui`. Setting `OrgSourceUrl` boots single-org `appliance` mode. There is no RDS Proxy. The generated database password excludes punctuation. The ALB target group checks `GET /healthz`. The chiseled image has no shell, so the task definition has no container health check. ECS Exec does not work because the image has no shell. The default architecture is `X86_64`. Anthropic models on Bedrock need the account use-case form before they answer. `ModelProvider` is applied when `OrgSource=url`. `aorg-server` registers the Bedrock driver, and the template writes the bindings and the IAM actions. The same model id is written for `fast-llm`, `fast-judge`, `default-llm`, and the other tier names in the shipped examples.

The process listens on `127.0.0.1` unless `AORG_HOST` or `--host` is set. The task definition, the EC2 Compose file, and the EKS manifest set `AORG_HOST=0.0.0.0`, so the public port and the admin port accept connections from the ALB and from the instance. On ECS, an Amazon Linux container downloads the org and writes `/config/aorg.toml`, then `aorg-server` starts with that volume mounted read-only. `AppUrl` is `http://<alb-dns>`. The admin API key is Secrets Manager `<stack>/admin-api-key`. That key authenticates admin reads such as `GET /v1/state`. It does not authenticate `POST /v1/ingress`, so `AllowedCidr` is required on both templates and the console form does not fill in `0.0.0.0/0`. `aorg deploy aws` asks `https://checkip.amazonaws.com` four times when `--allowed-cidr` is omitted on create, uses that address with a `/32` prefix when the answers match, and keeps the previous value on update. When the answers differ, it stops and asks for `--allowed-cidr`. That checkip address is the egress the CLI host sees. It is unreliable behind a proxy, a VPN, or NAT with rotating egress: the security group can end up on an address that is not yours, and the ALB then refuses the browser. Pass `--allowed-cidr` (or the console `AllowedCidr`) for a prefix you control. `DesiredCount` defaults to 1. With `ClusterMode=none`, `GET /v1/state` returns the actors on the replica that handled that request, not a merged view of every task. A browser that opens `AppUrl` sends `Accept: text/html` and is redirected to `/ui/login`. The form posts the admin API key and sets an HttpOnly cookie, `aorg_admin_session`, for 12 hours. The ALB is HTTP, so the cookie is not marked Secure. `curl` without that Accept header still gets 401 JSON on `/` and `/ui`. The key is Secrets Manager `<stack>/admin-api-key`. EC2 user data installs Docker and `cfn-init`. The shell trace is off. `.env` is created only when it is missing, mode 600, and a later stack update rewrites Compose through `cfn-hup` without resetting that file or the Postgres volume. CloudFormation finishes before user data does. The EC2 `AppUrl` output is `http://<public-ip>:8080`. A Foundry client secret is stored in Secrets Manager as `<stack>/azure-client-secret` on both paths. EC2 user data only names that secret. The instance reads it while creating `.env` (mode 600) and does not keep the value in user data. The ECS path injects it into the task from Secrets Manager. An Amazon Bedrock API key passed with `--bedrock-api-key` (parameter `BedrockApiKey`) is handled the same way as `<stack>/bedrock-api-key` and reaches the server as `AWS_BEARER_TOKEN_BEDROCK`, which Bedrock then uses instead of the task or instance role.

`scripts/publish-aws-templates.sh` uploads the two templates with the AWS CLI. `BUCKET` defaults to `auto-org-templates`, `PREFIX` to `aws`, and the region to `AWS_REGION` or `us-west-2`. A `VERSION` value, or an exact git tag on HEAD, also writes versioned keys.

```bash
AWS_REGION=us-west-2 scripts/publish-aws-templates.sh
```

| Local file | S3 key |
| :--- | :--- |
| `infra/aws/ecs/aorg-ecs.yaml` | `aws/ecs/latest/aorg-ecs.yaml` |
| `infra/aws/ec2/aorg-ec2.yaml` | `aws/ec2/latest/aorg-ec2.yaml` |

The bucket policy has to allow public reads, and Block Public Access has to allow that policy. CloudFormation fetches the template URL. This script does not publish the container image.

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Sid": "PublicReadTemplates",
      "Effect": "Allow",
      "Principal": "*",
      "Action": "s3:GetObject",
      "Resource": "arn:aws:s3:::auto-org-templates/aws/*"
    }
  ]
}
```

`.github/workflows/publish-aws-templates.yml` runs that script on a GitHub release. It assumes `secrets.AWS_ROLE_ARN` with OIDC. When the secret is empty, the job logs that and exits successfully.

## Deploy with the CLI

`aorg deploy aws` creates or updates the ECS stack from the same template, embedded in the `aorg` binary. Pass `--template` with a path or with the published URL to use a different copy. The CLI is C# and calls the AWS SDK for .NET (`CloudFormation`, `S3`, `Secrets Manager`, and `STS`). That is the standard credential chain, including `--profile` and `--region`, and it does not shell out to the `aws` CLI.

```bash
aorg deploy aws --region us-west-2 --dry-run
aorg deploy aws examples/learning-curve/01-hello-actor.aorg --region us-west-2
aorg deploy aws path/to/org.orgir.json --model-provider bedrock --model-id us.amazon.nova-lite-v1:0 --region us-west-2
aorg deploy aws examples/learning-curve/01-hello-actor.aorg --target ec2 --region us-west-2
aorg undeploy aws --region us-west-2
```

`--target ec2` deploys the single-instance template from [Option B](#5-option-b-one-ec2-instance-and-docker-compose) instead of ECS. It takes the same org, model, and CIDR flags and rejects `--desired-count`.

`--dry-run` prints the parameters and the change set, then deletes the change set. It does not upload a bundle or execute the change set. Secret parameters, including an empty `AzureClientSecret` and `BedrockApiKey`, are printed as `***` on both the dry run and a real deploy. The value is never printed. While the stack is creating or deleting, the CLI prints new CloudFormation events and a `still <status>` line when a poll has nothing new. `--tag key=value` is repeatable. The default tag is `project=auto-org`, and a later `--tag project=...` replaces it. `--allowed-cidr` sets `AllowedCidr`. When it is omitted on create, the CLI asks `https://checkip.amazonaws.com` four times over separate connections and uses that address with a `/32` prefix. When the answers differ, it stops and asks for `--allowed-cidr`. That default is the egress of the machine running the CLI. Behind a proxy, a VPN, or NAT with rotating egress it often is not the address your browser uses, and the ALB then returns nothing useful. Pass `--allowed-cidr` with a prefix you control. On update, an omitted `--allowed-cidr` keeps the previous value. `POST /v1/ingress` is not covered by `admin_api_key`. A `.aorg` argument is verified with `aorg build` and uploaded to `s3://auto-org-deploy-<account>-<region>/<stack>/org-<sha256>.orgir.json` (with `ProofPolicy=dev`). A `.orgir.json` argument is uploaded the same way. The object key uses the bundle's canonical IR hash (`ir_sha256`, independent of certificate `issuedAt`), so redeploying an unchanged spec keeps `OrgSourceUrl` stable and a changed spec changes `OrgSourceUrl` and replaces the task. On EC2, `cfn-hup` rewrites the org files and recreates only the `aorg-server` container, leaving Postgres data in place. With no path, the stack runs in multi-org `api` mode. `--destroy` and `aorg undeploy aws` delete the stack and force-delete `<stack>/db`, `<stack>/admin-api-key`, `<stack>/cluster-secret`, `<stack>/azure-client-secret`, `<stack>/bedrock-api-key`, `<stack>/orleans-conn`, and `<stack>/redis-auth`. `--bedrock-api-key` is never read from your environment, and an update without it keeps the previous key. Foundry values can be flags or `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`.

### Rotating the Bedrock API key

Pass the new key with the same flag on a later deploy: `aorg deploy aws --bedrock-api-key <new-key> ...`. The CLI updates the `<stack>/bedrock-api-key` secret and sets the non-secret `BedrockApiKeyRevision` parameter to a short hash of the key. A new revision changes the ECS task definition, so ECS starts new tasks that read the new key. On EC2 it changes the instance metadata, so `cfn-hup` re-reads the secret into `/opt/aorg/.env` and recreates `aorg-server`. Omit the flag to keep the current key and revision. If you deploy the templates directly, change `BedrockApiKeyRevision` whenever you change `BedrockApiKey`.

---

## 1. AWS reference architecture

```text
Internet ──► Application Load Balancer :80
             idle timeout 3600s by default; the server sends an SSE comment about every 15s
             target group: IP mode, port 8080, health check GET /healthz
                         │
                         ▼
             ECS service "aorg-server" on Fargate
             AORG_CLUSTER=none
             secrets from Secrets Manager, logs to CloudWatch
                 ├──► RDS for PostgreSQL 16 (private subnets, TLS)
                 ├──► tool sink on Cloud Map (order-mesh HTTP tools)
                 └──► Amazon Bedrock, task role, public endpoint (optional)
```

| Azure piece | AWS piece | Notes |
| :--- | :--- | :--- |
| Container Apps | ECS on Fargate + ALB | One or more tasks share one RDS database. With `ClusterMode=none`, `GET /v1/state` is the replica that handled the request. |
| Azure Database for PostgreSQL | RDS for PostgreSQL 16 (default `db.t4g.micro`) | Direct connection, `SSL Mode=Require` |
| ACR (`az acr build`) | ECR. Build locally or in CI and push. ECR has no remote build | The reference build is `docker build --platform linux/amd64` |
| Key Vault / Container Apps secrets | Secrets Manager, injected by the task definition | JSON key `password` plus plaintext secrets |
| Log Analytics | CloudWatch Logs (`/ecs/<stack>`, prefixes `aorg/` and `tool-sink/`) | awslogs driver on both services |
| Managed Identity to Foundry | ECS task role to Bedrock | See [Models on Amazon Bedrock](#3-models-on-amazon-bedrock) |
| AKS headless Service | Cloud Map private DNS | The tool sink registers as `tool-sink.<namespace>`. `ClusterMode=rendezvous` uses the `aorg` record; see [Other options](#8-other-options-and-platforms). |
| Azure Table (Orleans) | RDS PostgreSQL or ElastiCache for Redis | `OrleansProvider=postgres` or `redis`. See [Orleans clustering](#orleans-clustering) |

Actors, the audit log, and multi-replica correctness use RDS. Fargate disk is ephemeral. Single-replica `json_dir` state on encrypted EFS is in [State on EFS](#state-on-efs). The other file backends are not covered by this guide.

#### Database sizing and per-task connection footprint

Every `aorg-server` task shares one pooled `NpgsqlDataSource` across actors, inbox, reminders, deferred approvals, and matching Postgres memory stores. The ECS template caps that pool with `DbMaxPoolSize` (default `24`, injected as `AORG_PG_MAX_POOL_SIZE` and written to `[actors] max_pool_size`) rather than Npgsql's default of `100`, which exceeds `db.t4g.micro`'s ~80–90 usable connections (`max_connections` minus RDS reserved slots).

- **Appliance mode (`ClusterMode=none` or `rendezvous`):** up to `DbMaxPoolSize` connections per task, including 2 long-lived `LISTEN` connections (reminders + inbox) and at most `max(1, (DbMaxPoolSize - 2) / 2)` concurrent advisory-lock connections so queries and inbox writes always keep headroom.
- **API mode (`ServerMode=api`):** same shared pool, with 1 shared inbox `LISTEN` connection, 1 org-registry `LISTEN` connection, plus 1 reminder `LISTEN` connection per mounted org (`ControlPlaneHostBuilder` creates a reminder store per mounted org). Size `DbMaxPoolSize` well above `2 + mounted_orgs` so listeners cannot exhaust the pool before request load arrives.
- **Rolling deploys and `DesiredCount > 1`:** ECS rolling updates briefly run up to `2 × DesiredCount` tasks. Keep `2 × DesiredCount × DbMaxPoolSize` below the RDS instance's usable `max_connections` (roughly ~85 on `db.t4g.micro`, ~170 on `db.t4g.small`, ~380 on `db.t4g.medium`), either by raising `DbInstanceClass` or lowering `DbMaxPoolSize`.
- **`OrleansProvider=postgres`:** Orleans opens its own ADO.NET Npgsql pool (`Maximum Pool Size=${DbMaxPoolSize}` in `<stack>/orleans-conn`) in addition to the app's pool when Postgres memories or deferred approvals are used. Budget up to `2 × DbMaxPoolSize` connections per task and size `DbInstanceClass` accordingly (e.g., `db.t4g.small` or larger for `DesiredCount >= 2`).

When a task's pool budget is saturated, `aorg-server` sheds early with HTTP `503` (`code: "store_unavailable"`, `Retry-After`) so throughput plateaus instead of collapsing.

At list price, the default layout for about an hour is well under $1. Cost Explorer lags about a day, so estimate from list price times runtime. A public IPv4 is about $3.60 per month. The default layout gives one to each task and two to the ALB. A NAT Gateway is about $33 per month plus $0.045 per GB, and is created only when `TaskNetwork=nat`. `TaskNetwork=endpoints` instead adds five interface endpoints (about $7 per month each per AZ) and a free S3 gateway endpoint.

---

## 2. Credentials, secrets, and Postgres bindings

Task definitions in the reference stack contain no database password and no admin key. Secrets Manager generates three values, and the execution role may call `secretsmanager:GetSecretValue` on those three ARNs only:

| Secret | Shape | Environment variable |
| :--- | :--- | :--- |
| `<stack>/db` | JSON `{"username","password"}` | `PG_PASSWORD` from `<arn>:password::` |
| `<stack>/admin-api-key` | plaintext | `ADMIN_API_KEY` |
| `<stack>/cluster-secret` | plaintext | `AORG_CLUSTER_SECRET` |

The password generator sets `ExcludePunctuation: true` because `infra/aws/ecs/aorg.aws.toml` interpolates `PG_PASSWORD` into one Npgsql connection string. The server can instead take `host`, `database`, `username`, and `password` separately, and re-read `password_file` for new connections. The stack does not enable RDS managed master passwords. That feature rotates the secret about every 7 days. A password injected only as an environment variable stays fixed until the task is replaced.

Bindings expand `${VAR}` anywhere in a value. The reference file is `infra/aws/ecs/aorg.aws.toml`. Use `SSL Mode=Require;Trust Server Certificate=true` for RDS PostgreSQL 16. Verifying the RDS certificate against a CA bundle is not covered by this guide.

```toml
[actors]
backend = "postgres"
connection_string = "Host=${PG_HOST};Port=5432;Database=${PG_DATABASE};Username=${PG_USER};Password=${PG_PASSWORD};SSL Mode=Require;Trust Server Certificate=true"

[server]
admin_api_key = "${ADMIN_API_KEY}"
approval_mode = "deferred"

[ingress]
sync_wait_sec = 25
```

The tasks connect to the RDS endpoint directly. Do not put a transaction-mode pooler (RDS Proxy or PgBouncer) in front of these connections. Actor locks are session-level `pg_advisory_lock`, and reminders and the org registry use `LISTEN/NOTIFY`.

---

## 3. Models on Amazon Bedrock

Model and judge settings live in [the Bedrock provider page](./bedrock.md). `aorg-server` registers the Bedrock driver. This page does not copy the bindings reference.

On ECS, put the task in a subnet that can reach the public Bedrock endpoint, and give the task role `bedrock:InvokeModel`. Do not put access keys in the task definition. A cross-region inference profile can land in another region, so the task policy allows foundation models in every region. `ModelProvider=bedrock` writes `[bedrock]` and the same model id for every tier name the shipped examples use. `us.amazon.nova-lite-v1:0` is a current inference profile for both an agent tier and a `constrained_token` judge tier.

Amazon Nova can be invoked once the model is enabled in the task's region. Anthropic Claude needs the one-time use-case form in the Bedrock console. Without it, `InvokeModel` returns `ResourceNotFoundException: Model use case details have not been submitted for this account`. Dated Claude ids such as `us.anthropic.claude-sonnet-4-5-20250929-v1:0` are rejected as Legacy. A failed judge returns `status = "Uncertain"` and logs the Bedrock exception. Probe with `aws bedrock-runtime converse` before you point a judge at a model.

**Task role.** `ModelProvider=bedrock` or `EnableBedrock=true` on `infra/aws/ecs/aorg-ecs.yaml` creates this role. The execution role is the one that pulls the image and reads Secrets Manager. Profile ARNs in the template are limited to the stack account. The sample below uses `*` in the account field so a cross-region profile can resolve.

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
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

`TaskNetwork=endpoints` creates the interface endpoint `com.amazonaws.<region>.bedrock-runtime` (see [Private tasks](#private-tasks)). Set the provider endpoint only when private DNS is off. Calling Foundry from a private subnet is not covered by this guide. `ModelProvider=foundry` stores the client secret in Secrets Manager `<stack>/azure-client-secret` and injects `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`.

`AlbIdleTimeout` defaults to 3600 seconds. The server sends an SSE comment about every 15 seconds (`AORG_SSE_HEARTBEAT_SEC`, `0` disables), so a quiet `/api/stream` stays open through the default timeout. A 60 second idle timeout closes that stream.

The durable ingress inbox is on by default, and a synchronous `POST /v1/ingress/...` waits until its entry completes unless `[ingress] sync_wait_sec` caps the wait. The ECS template writes `sync_wait_sec = 25`: well under the ALB idle timeout (3600 s here, 60 s by AWS default) and under typical client and proxy timeouts, so a slow request gets `202` with a receipt (`Location: /v1/inbox/{receiptId}`) instead of a `504`, while the work continues. Keep it below `AlbIdleTimeout` if you lower that. The EC2 option has no load balancer and keeps the default (`0`, wait until completed). See [Durable ingress inbox](./server.md#durable-ingress-inbox-ingress-inbox).

---

## 4. Option A: ECS Fargate, an ALB, and RDS PostgreSQL

> **Prerequisites.** AWS CLI credentials that can create the stack, Docker, and the two images in ECR. The console [Launch Stack](#launch-stack) path and `aorg deploy aws` do not use this build. They pull `ImageUri` and download the org. `infra/aws/ecs/deploy.sh` creates billable resources (Fargate, an ALB, RDS, three secrets, and a public IPv4 per task) and passes `OrgSource=image`, so the image must contain `SpecPath` and `BindingsPath`. A NAT Gateway is created only if you pass `TaskNetwork=nat`. See [Private tasks](#private-tasks). Creating the stack takes about 10 minutes, mostly RDS.

### Image

The runtime image is `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled`. It has no shell and no `curl`. `docker run --entrypoint ls` on that image exits with `exec: "ls": executable file not found`. The reference Dockerfile is `infra/aws/ecs/Dockerfile`. It publishes `aorg-server` and bakes in `infra/scale-test/order-mesh.aorg` plus `infra/aws/ecs/aorg.aws.toml`.

The repository `.dockerignore` excludes `infra/`, so a repo-root `docker build -f infra/aws/ecs/Dockerfile` cannot see the spec or the bindings. `infra/aws/ecs/build.sh` stages a context the way the Azure Container Apps harness does, then builds **linux/amd64**, which matches the default `X86_64` task:

```bash
PUSH=1 infra/aws/ecs/build.sh
# IMAGE_TAG defaults to v1. AWS_REGION / AWS_PROFILE are optional.
# Creates ECR repositories aorg-server and tool-sink if they are missing, then pushes.
```

On an Apple Silicon machine the script still passes `--platform linux/amd64`. An arm64 image on the default `X86_64` task will not start. See [Gotchas](#6-gotchas).

### Deploy

```bash
ALLOWED_CIDR=203.0.113.4/32 infra/aws/ecs/deploy.sh DesiredCount=2 AlbIdleTimeout=3600
curl "$(aws cloudformation describe-stacks --stack-name aorg-ecs \
  --query "Stacks[0].Outputs[?OutputKey=='AlbUrl'].OutputValue" --output text)/healthz"
```

`ALLOWED_CIDR` is required. `admin_api_key` authenticates admin reads such as `GET /v1/state`. It does not authenticate `POST /v1/ingress`. The template does not default `AllowedCidr` to `0.0.0.0/0`.

`STACK`, `IMAGE_TAG`, `SERVER_REPO`, `SINK_REPO`, and `PROJECT_TAG` are environment variables. The default stack name is `aorg-ecs`. The default tag on resources is `project=auto-org`. Region resolution is `AWS_REGION`, then `AWS_DEFAULT_REGION`, then the AWS CLI config. The script does not select an account or a profile of its own. An `ImageUri=` or `ToolSinkImageUri=` argument skips the preflight for that default repository.

The stack creates:

- A VPC `10.40.0.0/16` with two public subnets (ALB and, by default, the tasks) and two private subnets (RDS)
- Three security groups: ALB port 80 from the required `AllowedCidr`; task port 8080 from the ALB only, plus 8080–8081 and 9000 from the task group itself; RDS port 5432 from the tasks
- The three generated secrets, RDS PostgreSQL 16 (`db.t4g.micro`, 20 GB gp3, not public, deletion protection off), and a log group kept for 7 days. The template encrypts the RDS volume with the default AWS-managed key
- A Cloud Map private namespace `aorg.local` with `aorg` and `tool-sink` multivalue A records (TTL 10)
- An internet-facing ALB, an IP-mode target group on port 8080 with `GET /healthz` (10 second interval, 2 healthy / 3 unhealthy, 30 second deregistration delay), and an HTTP listener
- Fargate services `tool-sink` (0.25 vCPU, 0.5 GB) and `aorg-server` (0.5 vCPU, 1 GB, `X86_64`, circuit breaker with rollback, 300 second health-check grace so a cold public-image pull can pass `/healthz`)

The task definition leaves the container `healthCheck` off. ECS Exec does not work because the chiseled image has no shell. The image can probe itself with `aorg-server --healthcheck` (no shell). This template does not set that check. The ALB target group checks `GET /healthz`.

### Health and scale

`/healthz` through the ALB returns 200 in appliance mode. The body includes `mode`, `cluster`, `org`, `podIp`, and `podName`. On ECS, when `POD_IP` is unset, `podIp` is the task address from `ECS_CONTAINER_METADATA_URI_V4`, then a routable interface address. `podName` is the task hostname. Unauthenticated `GET /v1/state` returns 401.

`infra/aws/ecs/verify_ecs.py` places orders through the ALB, scales the service from 2 to 3 and back to 2, stops one task, and replays duplicate envelopes. Posting `ApprovalGranted` on `/v1/ingress` is rejected, so the script lists the 12 parked FinanceLead gates on `GET /v1/approvals/pending`, checks that a decide without credentials returns 401, and decides each gate with the admin API key (see [Human gates](#9-human-gates)). The expected end state is 36 completed orders and $13800, with 36 `OrderAuditLog` rows and no duplicates after the replay. A task-definition rollout waits on the 30 second deregistration delay plus image pull and health checks, so plan on a few minutes. `GET /api/stream` stays open while the client is connected: the server sends an SSE comment about every 15 seconds, and `AlbIdleTimeout` defaults to 3600 seconds.

Completed auto-captured orders mean `PaymentApi` and `InventoryApi` reached the tool sink at `tool-sink.aorg.local`. The `aorg` Cloud Map record is for rendezvous, which this guide does not cover.

Read the admin key from Secrets Manager and point the harness at the ALB:

```bash
ALB_URL=$(aws cloudformation describe-stacks --stack-name aorg-ecs \
  --query "Stacks[0].Outputs[?OutputKey=='AlbUrl'].OutputValue" --output text)
ADMIN_KEY=$(aws secretsmanager get-secret-value \
  --secret-id aorg-ecs/admin-api-key --query SecretString --output text)
ALB_URL="$ALB_URL" ADMIN_KEY="$ADMIN_KEY" CLUSTER=aorg-ecs \
  python3 infra/aws/ecs/verify_ecs.py
```

### Orleans clustering

`OrleansProvider=postgres` or `OrleansProvider=redis` runs the `aorg-server` tasks as one Orleans silo mesh. The task gets `AORG_CLUSTER=orleans`, `ORLEANS_PROVIDER`, and `ORLEANS_STORAGE_CONN`, and `ClusterMode` is ignored. Membership, actor state, and reminders live in the selected store, so `GET /v1/state/{actor}/{key}` returns the same record from every task, and a grain moves to a surviving task when its owner stops. `DesiredCount` can be any value from 1 to 20.

| Provider | Store | Setup the stack does |
| :--- | :--- | :--- |
| `postgres` | The stack RDS database (`DbName`) | A non-essential `orleans-schema` container (`postgres:16-alpine` from `public.ecr.aws`) downloads the Orleans 10.4.2 ADO.NET scripts (`PostgreSQL-Main.sql`, `PostgreSQL-Clustering.sql`, `PostgreSQL-Persistence.sql`, `PostgreSQL-Reminders.sql`), checks their SHA-256 hashes, and applies them in one transaction under a Postgres advisory lock when `orleansquery` does not exist yet. `aorg-server` starts only after that container exits 0. Every task runs it, and tasks after the first find the schema in place |
| `redis` | ElastiCache for Redis OSS 7.1, one node (`RedisNodeType`), private subnets | TLS in transit, encryption at rest, a generated AUTH token in `<stack>/redis-auth`, and a parameter group with `maxmemory-policy noeviction`. No schema step |

The connection string carries a password, so the stack stores it in Secrets Manager as `<stack>/orleans-conn` and the task definition injects it. The task security group admits silo port 11111 and gateway port 30000 from itself. RDS port 5432, and Redis port 6379 when `OrleansProvider=redis`, are open from that same group. Tasks use this group for every `TaskNetwork` value. RDS and ElastiCache are in the private subnets, and the VPC routes the public subnets to those addresses, so `public`, `nat`, and `endpoints` can all reach the stores. `endpoints` has no internet route, which those stores do not need. The schema container does: it pulls a public Postgres image and downloads the scripts over HTTPS, so `OrleansProvider=postgres` needs `TaskNetwork=public` or `nat`. A template rule rejects `OrleansProvider=postgres` with `TaskNetwork=endpoints`; use `OrleansProvider=redis` on that network. Each silo advertises its task ENI address, which `aorg-server` reads from `ECS_CONTAINER_METADATA_URI_V4` when `POD_IP` is unset. Orleans mode does not serve the embedded UI, so the task sets `AORG_UI=false`. Use `/healthz`, `GET /ring` (admin key, lists the active silo addresses), and `GET /v1/state/{actor}/{key}`.

```bash
aws cloudformation create-stack --stack-name auto-org --capabilities CAPABILITY_IAM \
  --template-body file://infra/aws/ecs/aorg-ecs.yaml \
  --parameters ParameterKey=OrleansProvider,ParameterValue=postgres \
    ParameterKey=DesiredCount,ParameterValue=2 \
    ParameterKey=AllowedCidr,ParameterValue=203.0.113.4/32
curl -H "X-AutoOrg-Api-Key: $ADMIN_KEY" "$ALB_URL/ring"
```

ElastiCache does not keep data through a node replacement in this one-node layout. Use a replica with Multi-AZ, or Amazon MemoryDB, when Redis is the system of record. Changing `OrleansProvider` on an existing stack does not move state or reminders between stores. Orleans reminders fire no sooner than one minute after they are scheduled. A reminder that falls due while every task is stopped fires after the cluster starts again.

### Teardown

`infra/aws/ecs/teardown.sh` deletes the stack. RDS goes with it and does not take a final snapshot. The script then force-deletes `<stack>/db`, `<stack>/admin-api-key`, `<stack>/cluster-secret`, `<stack>/azure-client-secret`, `<stack>/bedrock-api-key`, `<stack>/orleans-conn`, and `<stack>/redis-auth`. CloudFormation only schedules a secret delete, and Secrets Manager keeps the name for 7 days, which blocks creating the same stack name again. The force-delete lets you create that name again.

ECR repositories are not in the stack. Delete them with `aws ecr delete-repository --repository-name <name> --force` when you want them gone. Storage is about $0.10 per GB-month. Inactive task definitions can remain listed after the cluster itself is gone. They are not running tasks.

---

## 5. Option B: one EC2 instance and Docker Compose

`infra/aws/ec2/aorg-ec2.yaml` is the quick-start path. It creates its own VPC `10.41.0.0/16`, one public subnet, a `t3.small` on Amazon Linux 2023 (IMDSv2 required, 20 GB encrypted gp3), and an instance role with SSM and ECR read access. There is no SSH key and no port 22. The security group allows port 8080 from `AllowedCidr` only.

```bash
# Images come from the same build as Option A.
PUSH=1 infra/aws/ecs/build.sh
infra/aws/ec2/deploy.sh
# ALLOWED_CIDR=203.0.113.4/32 infra/aws/ec2/deploy.sh
```

When `ALLOWED_CIDR` is unset, `deploy.sh` uses the address returned by `checkip.amazonaws.com`. That address is the egress of the machine running the script. Behind a proxy, a VPN, or NAT with rotating egress it often is not the address you connect from, and the security group then blocks port 8080. Set `ALLOWED_CIDR` to a prefix you control, or use SSM.

User data installs Docker and the Compose v2.32.4 CLI plugin (AL2023 has no `docker-compose-plugin` package), then `cfn-init` writes Compose and starts `public.ecr.aws/docker/library/postgres:16` (so the pull does not depend on Docker Hub), the tool sink, and `aorg-server`. The shell trace is off, so the generated database and admin passwords are not written to the cloud-init log. `.env` is created only when it is missing, mode 600. A later stack update rewrites `compose.yaml` through `cfn-hup` and runs `docker compose up -d`, which keeps `.env` and the `pgdata` volume. The local Postgres connection string has no `SSL Mode`. The stock image does not serve TLS. User data waits until `http://127.0.0.1:8080/healthz` returns before it prints `AORG_QUICKSTART_READY` (up to five minutes). CloudFormation finishes before user data does.

`/healthz` on the instance returns 200, and `podName` is the container id. Unauthenticated `/v1/state` returns 401. Actor state is the Docker volume, so `docker compose restart aorg-server` keeps it. The baked-in order mesh auto-captures orders at or below its threshold and parks larger ones for FinanceLead.

List price for a `t3.small` in `us-west-2` is about $0.021 per hour, plus the 20 GB volume. You own backups of the `pgdata` volume (EBS snapshots or `pg_dump`). `infra/aws/ec2/teardown.sh` deletes the instance and that volume.

When the client address is not stable, start a port-forwarding session instead of widening the security group:

```bash
aws ssm start-session --target <instance-id> \
  --document-name AWS-StartPortForwardingSession \
  --parameters portNumber=8080,localPortNumber=8080
```

---

## 6. Gotchas

| Gotcha | What happens | What to do |
| :--- | :--- | :--- |
| Chiseled image | The image has no shell. ECS Exec does not work, and a `CMD-SHELL` health check cannot run | Use `aorg-server --healthcheck`, or the ALB check on `GET /healthz` |
| AL2023 and Compose | The AMI has no `docker-compose-plugin` package | User data installs the `v2.32.4` plugin binary under `/usr/local/lib/docker/cli-plugins` |
| Image architecture | The default task is `X86_64`. An arm64 image will not start on it | The published `aorg-server` image is multi-arch (`linux/amd64` and `linux/arm64`). For your own build, use `docker buildx build --platform linux/amd64,linux/arm64`, then set `CpuArchitecture=ARM64` for Graviton |
| Anthropic on Bedrock | Without the use-case form, `InvokeModel` returns `ResourceNotFoundException` about model use case details. Dated Claude ids are rejected as Legacy. A failed judge returns `status = "Uncertain"` and logs the Bedrock error | Submit the Bedrock use-case form before Anthropic calls. Probe with `aws bedrock-runtime converse`. Amazon Nova does not need the form. See [Amazon Bedrock](./bedrock.md) |
| Target deregistration | The AWS default delay is 300 seconds. The template sets 30. A new task definition still waits on image pull and health checks, so a rollout is often a few minutes | Leave the 30 second delay |
| Secret names after delete | CloudFormation's secret delete enters a 7 day recovery window and is not billed. The same name cannot be created again until the window ends or the secret is force-deleted | `teardown.sh` force-deletes the stack secrets after the stack is gone |
| Postgres not reachable at boot | The server retries transient database errors (connection refused, DNS, timeouts) with backoff for 120 seconds before exiting | Set `AORG_STARTUP_RETRY_SEC` to change the budget. Configuration errors such as a bad password fail at once |
| ALB and a NAT pool | The ALB has one address per Availability Zone. A client behind a NAT pool can reach each ALB address from a different egress address, so with a `/32` `AllowedCidr` some requests return in milliseconds and the rest time out, while the targets stay healthy | Set `AllowedCidr` to a prefix that covers every egress address of the client network |
| EC2 client address | `checkip.amazonaws.com` is the script host's egress. A rotating address will not match the security group, and port 8080 will not be reachable | Set `ALLOWED_CIDR` to an address you control, or use SSM |

---

## 7. Private tasks, API mode, state, and EKS

<a id="private-tasks"></a>`TaskNetwork` chooses how the tasks reach AWS APIs and the internet. It can be changed on an existing stack.

| Value | Tasks run in | Outbound path | Requirements |
| :--- | :--- | :--- | :--- |
| `public` (default) | Public subnets, public IP | Internet gateway | None |
| `nat` | Private subnets, no public IP | One NAT Gateway in the first public subnet | None |
| `endpoints` | Private subnets, no public IP | Interface endpoints for `ecr.api`, `ecr.dkr`, `logs`, `secretsmanager`, and `bedrock-runtime`, plus an S3 gateway endpoint. No internet | `ImageUri` and `BootstrapImageUri` in ECR, and `OrgSourceUrl` an `s3://` URL with `OrgBucketName` set |

With `endpoints`, the bootstrap container signs the S3 request (SigV4) with the task role's credentials, so it needs only `bash` and `curl`. Copy the default bootstrap image into your own ECR repository, or add an ECR pull-through cache rule for ECR Public:

```bash
aws ecr create-repository --repository-name aorg-bootstrap
docker pull public.ecr.aws/amazonlinux/amazonlinux:2023
docker tag public.ecr.aws/amazonlinux/amazonlinux:2023 <account>.dkr.ecr.<region>.amazonaws.com/aorg-bootstrap:al2023
docker push <account>.dkr.ecr.<region>.amazonaws.com/aorg-bootstrap:al2023
```

The task role can read only the object path in `OrgBucketName`, and S3 answers 403 rather than 404 for a missing key. Check the key first if the bootstrap container exits with `curl: (22) ... 403`. A model provider other than Bedrock, and tool calls to outside hosts, need `nat`.

### API mode

`ServerMode=api` runs the multi-org control plane instead of one org. No org is downloaded. The org registry and its `LISTEN/NOTIFY` channel use the stack's PostgreSQL database, the same connection as the actors, so every replica sees a deploy, pause, resume, or upgrade within about a second (a 5 second poll backs up the notifications). Use it with `ClusterMode=rendezvous` and `DesiredCount` of 2 or more.

```bash
KEY=$(aws secretsmanager get-secret-value --secret-id <stack>/admin-api-key --query SecretString --output text)
jq -n --rawfile src org.aorg '{aorgSource: $src}' |
  curl -sS -X POST "$ALB/v1/orgs/acme/deploy" -H "Authorization: Bearer $KEY" -H 'content-type: application/json' -d @-
curl -sS -X POST "$ALB/v1/orgs/acme/ingress/ExpenseActor/ExpenseClaim" -H 'content-type: application/json'   -d '{"correlationId":"c1","sender":"Employee","envelopeId":"e1","payload":{"claim_id":"c1","amount_usd":20}}'
```

The registry endpoints and per-org routes are listed in [No-code server](./server.md).

### State on EFS

`StateStore=efs` creates an encrypted EFS file system with mount targets in the private subnets, an access point owned by the container user (UID 1654), and binds `[actors] backend = "json_dir"` under `/state/actors`. State survives task replacement. File stores allow a single writer, so a template rule rejects any `DesiredCount` other than 1; keep `ClusterMode=none`. Deployments stop the old task before starting the new one (`MinimumHealthyPercent=0`, `MaximumPercent=100`), so an update has a short outage instead of two writers. A second task would be a second writer on the same files, which the store does not coordinate (see [Persistence](./persistence.md)). Use the default `StateStore=postgres` for more than one replica. RDS is still created in this mode.

### Reminders

Reminders are rows in Postgres, so a `schedule_reminder ... every 1m` keeps firing while no requests arrive and continues after the task is replaced. Fargate does not throttle CPU between requests.

<a id="eks"></a>
### EKS

`infra/aws/eks` has a CloudFormation template for a small cluster (`cluster.yaml`: a VPC with two public subnets, the control plane, and a managed node group of two `t3.medium` nodes) and manifests (`aorg.yaml`) for two `aorg-server` replicas with rendezvous clustering: a headless Service, `POD_IP` and `POD_NAME` from the downward API, and `CLUSTER_HEADLESS_HOST` set to the headless Service. `deploy.sh` generates the database password, cluster secret, and admin API key into Kubernetes Secrets and mounts the bindings and org from a Secret.

```bash
IMAGE_URI=<account>.dkr.ecr.<region>.amazonaws.com/aorg-server:<tag> ORG=examples/learning-curve/01-hello-actor.aorg \
  infra/aws/eks/deploy.sh
kubectl -n aorg port-forward svc/aorg-server 8080:8080 8081:8081
infra/aws/eks/teardown.sh
```

The EKS control plane is billed hourly (about $0.10 per hour at list price) on top of the nodes. The manifest's Postgres keeps data in an `emptyDir`, so it is lost with the pod; set `connection_string` to RDS for state you keep. The Services are cluster-internal; expose port 8080 with the AWS Load Balancer Controller and keep 8081 private.

## 8. Other options and platforms

- **Admin port.** `EnableAdminPort=true` sets `AORG_ADMIN_PORT=8081`. The ALB stays on 8080, and 8081 is only in the task security group. The default keeps state, the UI, and `/api/stream` on 8080 behind `admin_api_key`. An empty `AORG_ADMIN_PORT` means no admin port.
- **Rendezvous.** `ClusterMode=rendezvous` sets `AORG_CLUSTER` and `CLUSTER_HEADLESS_HOST=aorg.<namespace>` (default `aorg.aorg.local`). Cloud Map multivalue records are created either way. When `POD_IP` is unset, the server advertises the ECS task address from task metadata. The layout this guide describes uses `AORG_CLUSTER=none`.
- **HTTPS.** Pass `CertificateArn` (an ACM certificate in the stack's region) to add an HTTPS listener on port 443 with the `ELBSecurityPolicy-TLS13-1-2-2021-06` policy. An imported certificate works. Port 80 stays open but answers with an HTTP 301 redirect to `https://` on 443. `AppUrl` then reports the `https://` address. Point a DNS name that matches the certificate at the ALB.
- **ARM64 / Graviton.** `CpuArchitecture=ARM64` runs the Fargate tasks on Graviton. On EC2, set `Architecture=arm64` and a Graviton `InstanceType` such as `t4g.small`; the template then uses the Amazon Linux 2023 arm64 AMI and the arm64 Compose plugin. On EKS, pass `NodeArchitecture=arm64` (or `NODE_ARCH=arm64` to `infra/aws/eks/deploy.sh`) with a Graviton `NodeInstanceType` such as `t4g.medium`; the node group then uses the `AL2023_ARM_64_STANDARD` AMI type.
- **App Runner.** App Runner is closed to new AWS customers; creating a service in a new account fails. Use the ECS template.
- **EKS.** See [EKS](#eks).
- **GitHub OIDC deploy role.** See [CI](#10-ci).

For Orleans clustering with PostgreSQL or Redis on ECS, see [Orleans clustering](#orleans-clustering). Provider settings and manual PostgreSQL schema setup are in [Orleans storage providers](server.md#orleans-storage-providers). The EC2 template runs one instance, so it stays on `AORG_CLUSTER=none`: a silo mesh needs more than one host, and the local Postgres container already holds actor state.

---

## 9. Human gates

Posting `ApprovalGranted` to `/v1/ingress` returns an error telling the caller to use the signed approvals endpoint. `infra/aws/ecs/verify_ecs.py` lists the gates parked for orders over $500, decides them with the admin API key, and checks the totals including the approved orders.

Deferred mode lists those gates on `GET /v1/approvals/pending` and accepts `POST /v1/approvals/{id}/decide`.

The reference stack sets `admin_api_key` and `approval_mode = "deferred"`, and leaves `approval_hmac_secret`, `oidc_authority`, and `jwt_hmac_secret` unset. In that configuration, `POST /v1/approvals/{id}/decide` requires the admin API key (`Authorization: Bearer` or `X-AutoOrg-Api-Key`). A request without the key is rejected with 401, on the public port and on the admin port. The request id is derived from the parked gate and that key, so tasks that share the key compute the same id and a retried decision hits the same gate.

Setting `approval_hmac_secret` switches decide to an HMAC `signatureHex` in the body. Setting `oidc_authority` or `jwt_hmac_secret` switches decide to a verified bearer token for the gate's role. With none of the admin API key, the approval HMAC secret, and a JWT issuer configured, decide returns 401 and leaves the gate parked.

`POST /v1/approvals/callback` is the webhook path and requires the approval HMAC signature. `oidc_authority` is generic OIDC discovery, so a Cognito user pool or an Entra ID tenant can be the issuer. Configuring either issuer is not covered by this guide. The Azure guide's Entra ID steps are in [Human gates and enterprise AuthZ in Azure](./deploy-azure.md#7-human-gates-and-enterprise-authz-in-azure).

---

## 10. CI

The repository's verify and build gate is cloud-neutral. [The Azure guide's GitHub Actions sample](./deploy-azure.md#8-cicd-formal-verification-gate-github-actions) is that gate: `aorg verify`, `aorg build`, and the test suite. It does not deploy anywhere.

`infra/aws/github-oidc/github-oidc-role.yaml` creates a role that GitHub Actions assumes through OIDC, with no long-lived keys. The trust is limited to one repository, its `main` branch (`GitHubRef`), and release tags matching `GitHubTagPattern` (default `refs/tags/v*`, which the `release: published` trigger presents). Set `GitHubTagPattern` to empty to allow only `GitHubRef`. Set `CreateOidcProvider=false` if the account already has the `token.actions.githubusercontent.com` provider.
