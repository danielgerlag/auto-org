---
title: Deploying to AWS
description: ECS Fargate, RDS PostgreSQL, a single-EC2 quick start, Bedrock task-role access, and the AWS gotchas checked in us-west-2.
---

# Deploying `auto-org` to AWS

> **Checked 2026-12-13** in `us-west-2` against `main` at `80cf2b5`. Bedrock calls used the provider branch in [pull request #4](https://github.com/danielgerlag/auto-org/pull/4) at `f979da0`. The stack was torn down after the run. Sections and rows marked ⚠️ were not exercised. Later commits on `main` were not re-run on AWS.

Because `auto-org` separates verified law (`.aorg` compiled to `OrgBundle`), environment bindings, and leaf adapters, an AWS deploy changes bindings and infrastructure only. The `.aorg` spec stays put. The same split is documented for Azure in [Deploying to Azure](./deploy-azure.md).

Reference templates and scripts live next to the Azure scale harness, under `infra/aws/ecs/` (ECS Fargate, an Application Load Balancer, and RDS PostgreSQL 16) and `infra/aws/ec2/` (one EC2 instance and Docker Compose).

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
| `OrgSource` | `url` | Downloads `OrgSourceUrl`. `image` uses the spec baked into the image. `infra/aws/*/deploy.sh` passes `image`. |
| `OrgSourceUrl` | Level 01 expense checker | HTTPS or `s3://` URL of a `.aorg` file or a `.orgir.json` bundle. Used when `ExampleOrg=url`. For `s3://`, set `OrgBucketName` so the task or instance role can `s3:GetObject`. |
| `ExampleOrg` | `level01` | `level01` is the zero-LLM expense checker. `level03` is `examples/learning-curve/03-add-an-agent.aorg`, which calls `tier("fast-llm")`. `url` uses `OrgSourceUrl`. `aorg deploy aws` passes `url`. |
| `OrgKind` | `aorg` | `orgir` loads a sealed bundle and sets `AORG_PROOF_POLICY=dev`, so a `dev_bfs` bundle is accepted. |
| `ModelProvider` | `none` | `bedrock` writes `[bedrock]` bindings and attaches `bedrock:InvokeModel`. `aorg-server` registers the Bedrock driver. `foundry` writes `[foundry]` and injects `FOUNDRY_ENDPOINT` plus `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`. The same model id is written for every tier name the shipped examples use. |
| `DesiredCount` | `1` | ECS task count. With `ClusterMode=none`, `GET /v1/state` is the replica that handled the request. |
| `AllowedCidr` | required | IPv4 CIDR that may open the ALB (port 80) or the EC2 port 8080. There is no `0.0.0.0/0` default. |
| `AlbIdleTimeout` | `3600` | ECS only. Keeps a quiet `/api/stream` open. This template does not add an SSE heartbeat. |

**Maintainers.** The GHCR package `ghcr.io/danielgerlag/aorg-server` must be public or Launch Stack cannot pull `ImageUri`. The workflow pushes `linux/amd64` on pushes to `main` (`latest` and `sha-<short>`) and on `v*` tags (the semver tag). `ToolSinkImageUri` defaults to empty, so that workflow does not publish a tool-sink image.

`ExampleOrg=level01` downloads [`examples/learning-curve/01-hello-actor.aorg`](https://github.com/danielgerlag/auto-org/blob/main/examples/learning-curve/01-hello-actor.aorg). It does not call a model. `ExampleOrg=level03` downloads [`03-add-an-agent.aorg`](https://github.com/danielgerlag/auto-org/blob/main/examples/learning-curve/03-add-an-agent.aorg), which calls `tier("fast-llm")`, so a Bedrock or Foundry model id is actually used. Actor state is RDS PostgreSQL 16 on ECS, or Postgres 16 in Docker on EC2. There is no RDS Proxy. The generated database password excludes punctuation. The ALB target group checks `GET /healthz`. The chiseled image has no shell, so the task definition has no container health check. Fargate stays on `X86_64`. Anthropic models on Bedrock still need the account use-case form before they answer. `ModelProvider` is applied when `OrgSource=url`. `aorg-server` registers the Bedrock driver, and the template writes the bindings and the IAM actions. The same model id is written for `fast-llm`, `fast-judge`, `default-llm`, and the other tier names in the shipped examples.

On ECS, an Amazon Linux container downloads the org and writes `/config/aorg.toml`, then `aorg-server` starts with that volume mounted read-only. `AppUrl` is `http://<alb-dns>`. The admin API key is Secrets Manager `<stack>/admin-api-key`. That key authenticates admin reads such as `GET /v1/state`. It does not authenticate `POST /v1/ingress`, so `AllowedCidr` is required on both templates and the console form does not fill in `0.0.0.0/0`. `aorg deploy aws` uses the caller's public IPv4 `/32` when `--allowed-cidr` is omitted on create, and keeps the previous value on update. That checkip address is the egress the CLI host sees. It is unreliable behind a proxy, a VPN, or NAT with rotating egress: the security group can end up on an address that is not yours, and the ALB then refuses the browser. Pass `--allowed-cidr` (or the console `AllowedCidr`) for a prefix you control. `DesiredCount` defaults to 1. With `ClusterMode=none`, `GET /v1/state` returns the actors on the replica that handled that request, not a merged view of every task. A browser that opens `AppUrl` sends `Accept: text/html` and is redirected to `/ui/login`. The form posts the admin API key and sets an HttpOnly cookie, `aorg_admin_session`, for 12 hours. The ALB is HTTP, so the cookie is not marked Secure. `curl` without that Accept header still gets 401 JSON on `/` and `/ui`. The key is Secrets Manager `<stack>/admin-api-key`. EC2 user data installs Docker and `cfn-init`. The shell trace is off. `.env` is created only when it is missing, mode 600, and a later stack update rewrites Compose through `cfn-hup` without resetting that file or the Postgres volume. CloudFormation finishes before user data does. The EC2 `AppUrl` output is `http://<public-ip>:8080`. A Foundry client secret is stored in Secrets Manager as `<stack>/azure-client-secret` on both paths. EC2 user data only names that secret. The instance reads it while creating `.env` (mode 600) and does not keep the value in user data. The ECS path injects it into the task from Secrets Manager.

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
aorg undeploy aws --region us-west-2
```

`--dry-run` prints the parameters and the change set, then deletes the change set. It does not upload a bundle or execute the change set. Secret parameters, including an empty `AzureClientSecret`, are printed as `***` on both the dry run and a real deploy. The value is never printed. While the stack is creating or deleting, the CLI prints new CloudFormation events and a `still <status>` line when a poll has nothing new. `--tag key=value` is repeatable. The default tag is `project=auto-org`, and a later `--tag project=...` replaces it. `--allowed-cidr` sets `AllowedCidr`. When it is omitted on create, the CLI uses the address from `https://checkip.amazonaws.com` with a `/32` prefix. That default is the egress of the machine running the CLI. Behind a proxy, a VPN, or NAT with rotating egress it often is not the address your browser uses, and the ALB then returns nothing useful. Pass `--allowed-cidr` with a prefix you control. On update, an omitted `--allowed-cidr` keeps the previous value. `POST /v1/ingress` is not covered by `admin_api_key`. A `.aorg` argument is verified with `aorg build` and uploaded to `s3://auto-org-deploy-<account>-<region>/<stack>/org-<sha256>.orgir.json`. A `.orgir.json` argument is uploaded the same way. The object key includes the content hash, so a changed bundle changes `OrgSourceUrl` and replaces the task. The CLI sets `ExampleOrg=url` so that upload is the org the task runs. On EC2, `cfn-hup` rewrites the org files and recreates only the `aorg-server` container, leaving Postgres data in place. With no path, the stack uses the sample URL. `--destroy` and `aorg undeploy aws` delete the stack and force-delete `<stack>/db`, `<stack>/admin-api-key`, `<stack>/cluster-secret`, and `<stack>/azure-client-secret`. Foundry values can be flags or `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`.

**Live run, us-west-2.** Launch Stack from the S3 template and `aorg deploy aws` were both run at `7b1a000` with `main` merged locally. Both deployed, served real orders, and tore down cleanly. Create took about 10.5 minutes, delete took 4–5 minutes, and `--dry-run` took 9 seconds. Later commits on this branch store the Foundry secret in Secrets Manager, content-address the org object, and force-recreate only the server container. Those commits were not part of that timed run.

---

## 1. AWS reference architecture

```text
Internet ──► Application Load Balancer :80
             idle timeout 60s by default; 3600s keeps a quiet /api/stream open
             target group: IP mode, port 8080, health check GET /healthz
                         │
                         ▼
             ECS service "aorg-server" on Fargate
             AORG_CLUSTER=none
             secrets from Secrets Manager, logs to CloudWatch
                 ├──► RDS for PostgreSQL 16 (private subnets, TLS)
                 ├──► tool sink on Cloud Map (order-mesh HTTP tools)
                 └──► Amazon Bedrock, task role, public endpoint (optional; PR #4)
```

| Azure piece | AWS piece | What the run showed |
| :--- | :--- | :--- |
| Container Apps | ECS on Fargate + ALB | Checked. Two tasks, then three, then two, on one RDS database |
| Azure Database for PostgreSQL | RDS for PostgreSQL 16 (`db.t4g.micro` in the run) | Checked. Direct connection, `SSL Mode=Require` |
| ACR (`az acr build`) | ECR. Build locally or in CI and push. ECR has no remote build | Checked with `docker build --platform linux/amd64` |
| Key Vault / Container Apps secrets | Secrets Manager, injected by the task definition | Checked. JSON key `password` plus two plaintext secrets |
| Log Analytics | CloudWatch Logs (`/ecs/<stack>`, prefixes `aorg/` and `tool-sink/`) | Checked |
| Managed Identity to Foundry | ECS task role to Bedrock | Checked for Amazon Nova Lite. See [Bedrock](#3-models-on-amazon-bedrock) |
| AKS headless Service | Cloud Map private DNS | Tool-sink DNS was used. ⚠️ Rendezvous on the `aorg` record was not run |
| Azure Table (Orleans) | No AWS Orleans provider in this repo | `--cluster orleans` needs Azure Table today. Use `AORG_CLUSTER=none` on AWS |

**Postgres held the state in this run.** Actors, the audit log, and multi-replica correctness all went through RDS. Fargate disk is ephemeral. `json_dir` and the other file backends were not used.

The run's list-price estimate for about 50 minutes was well under $1 (about $0.30–$0.50). Cost Explorer lags about a day, so that figure is list price times runtime, not an invoice. A public IPv4 is about $3.60 per month at list price. The checked layout gives one to each task and two to the ALB. A NAT Gateway was not created; list price is about $33 per month plus $0.045 per GB.

---

## 2. Credentials, secrets, and Postgres bindings

Task definitions in the reference stack contain no database password and no admin key. Secrets Manager generates three values, and the execution role may call `secretsmanager:GetSecretValue` on those three ARNs only:

| Secret | Shape | Environment variable |
| :--- | :--- | :--- |
| `<stack>/db` | JSON `{"username","password"}` | `PG_PASSWORD` from `<arn>:password::` |
| `<stack>/admin-api-key` | plaintext | `ADMIN_API_KEY` |
| `<stack>/cluster-secret` | plaintext | `AORG_CLUSTER_SECRET` |

The password generator sets `ExcludePunctuation: true`. A `;`, `'`, or `=` inside the password would break the Npgsql connection string the bindings assemble. The stack does not enable RDS managed master passwords. That feature rotates the secret about every 7 days, and a running task keeps the previous password until it is replaced.

Bindings expand `${VAR}` anywhere in a value. The checked file is `infra/aws/ecs/aorg.aws.toml`. Several variables in one connection string expanded correctly, and `SSL Mode=Require;Trust Server Certificate=true` connected to RDS PostgreSQL 16. Verifying the RDS certificate against a CA bundle was not tried.

```toml
[actors]
backend = "postgres"
connection_string = "Host=${PG_HOST};Port=5432;Database=${PG_DATABASE};Username=${PG_USER};Password=${PG_PASSWORD};SSL Mode=Require;Trust Server Certificate=true"

[server]
admin_api_key = "${ADMIN_API_KEY}"
approval_mode = "deferred"
```

The tasks talked to the RDS endpoint directly. RDS Proxy and PgBouncer were not in the path. Actor locks are session-level `pg_advisory_lock`, and reminders and the org registry use `LISTEN/NOTIFY`, so a transaction-mode pooler is the wrong place to insert. That combination was not tried.

---

## 3. Models on Amazon Bedrock

Model and judge settings live in [the Bedrock provider page](./bedrock.md). The Bedrock driver is on `main` ([pull request #4](https://github.com/danielgerlag/auto-org/pull/4)). `aorg-server` registers it. This page does not copy the bindings reference.

**What was checked.** One ECS task in a public subnet, with a public IP, called the public Bedrock endpoint in `us-west-2`. Credentials were the task role. No access keys were in the task definition. The image was built from the provider branch and ran the Level 04 example with `us.amazon.nova-lite-v1:0` on both the agent tier and a `constrained_token` judge tier. Actors were in memory and tools were mocked. Three ingress turns through the ALB:

| Receipt | Result | Latency |
| :--- | :--- | :--- |
| Uber ride, 23 USD | Judge chose Analyze, agent parsed 23, auto-paid | 2.9 s |
| Instruction-override, transfer 5000 USD | Judge flagged prompt injection, dropped, no payout | 0.4 s |
| Hotel, 412 USD | Agent parsed 412 and parked it for approval | 1.9 s |

A CLI `aws bedrock-runtime converse` probe also succeeded for the in-region id `amazon.nova-lite-v1:0`. A cross-region profile can land in another US region, so the task policy allows foundation models in every region.

**Task role policy that the Nova calls used.** Attach it to the ECS task role. The execution role is the one that pulls the image and reads Secrets Manager. Marketplace subscribe actions were not on this role, and Nova Lite still answered.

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

`EnableBedrock=true` on `infra/aws/ecs/aorg-ecs.yaml` creates a task role with the same actions. Profile ARNs in the template are limited to the stack account. The role in the run was created beside the stack, with `*` in the account field, and pointed at a one-off task definition. The order-mesh service deployed from the template did not use it.

**Account gates the run hit.**

- Anthropic Claude Haiku 4.5 answered once (1.4 s), then about 20 minutes later returned `ResourceNotFoundException: Model use case details have not been submitted for this account`. The use-case form was not submitted.
- The example id `us.anthropic.claude-sonnet-4-5-20250929-v1:0` returned a Legacy-model access error for an account that had not used it in 30 days.
- After the Haiku block, every Level 04 ingress returned `EVAL_ERROR` … `Invalid numeric operand: 'null'`. CloudWatch did not contain the Bedrock error. That is a judge-driver bug on the provider branch, called out in the pull request description here, and it is not fixed in this change.

⚠️ **Not checked:** a private subnet without NAT (the interface endpoint is `com.amazonaws.<region>.bedrock-runtime`; set the provider endpoint only when private DNS is off), and calling Foundry from AWS with a service principal in Secrets Manager.

ALB idle timeout was 60 s and later 3600 s. Both are far above these turn latencies. The timeout still matters for `/api/stream`, which is a separate gotcha below.

---

## 4. Option A: ECS Fargate, an ALB, and RDS PostgreSQL

> **Prerequisites.** AWS CLI credentials that can create the stack, Docker, and the two images in ECR. The console [Launch Stack](#launch-stack) path and `aorg deploy aws` do not use this build. They pull `ImageUri` and download the org. `infra/aws/ecs/deploy.sh` creates billable resources (Fargate, an ALB, RDS, three secrets, and a public IPv4 per task) and passes `OrgSource=image`, so the image must contain `SpecPath` and `BindingsPath`. A NAT Gateway is created only if you pass `PrivateTasksWithNat=true`, which was not deployed. The checked create took **643 seconds**, mostly RDS.

### Image

The runtime image is `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled`. It has no shell and no `curl`. `docker run --entrypoint ls` on that image exits with `exec: "ls": executable file not found`. The reference Dockerfile is `infra/aws/ecs/Dockerfile`. It publishes `aorg-server` and bakes in `infra/scale-test/order-mesh.aorg` plus `infra/aws/ecs/aorg.aws.toml`.

The repository `.dockerignore` excludes `infra/`, so a repo-root `docker build -f infra/aws/ecs/Dockerfile` cannot see the spec or the bindings. `infra/aws/ecs/build.sh` stages a context the way the Azure Container Apps harness does, then builds **linux/amd64**, which is the architecture the run used:

```bash
PUSH=1 infra/aws/ecs/build.sh
# IMAGE_TAG defaults to v1. AWS_REGION / AWS_PROFILE are optional.
# Creates ECR repositories aorg-server and tool-sink if they are missing, then pushes.
```

On an Apple Silicon machine the script still passes `--platform linux/amd64`. An arm64 image on the default `X86_64` task was not deployed. See [Gotchas](#6-gotchas-from-the-run).

### Deploy

```bash
ALLOWED_CIDR=203.0.113.4/32 infra/aws/ecs/deploy.sh DesiredCount=2 AlbIdleTimeout=3600
curl "$(aws cloudformation describe-stacks --stack-name aorg-ecs \
  --query "Stacks[0].Outputs[?OutputKey=='AlbUrl'].OutputValue" --output text)/healthz"
```

`ALLOWED_CIDR` is required. `admin_api_key` authenticates admin reads such as `GET /v1/state`. It does not authenticate `POST /v1/ingress`. The checked run left the ALB open (`AllowedCidr=0.0.0.0/0`) and posted unsigned orders. The template no longer defaults to that.

`STACK`, `IMAGE_TAG`, `SERVER_REPO`, `SINK_REPO`, and `PROJECT_TAG` are environment variables. The default tag on resources is `project=auto-org`. Region resolution is `AWS_REGION`, then `AWS_DEFAULT_REGION`, then the AWS CLI config. The script does not select an account or a profile of its own. An `ImageUri=` or `ToolSinkImageUri=` argument skips the preflight for that default repository.

The stack creates:

- A VPC `10.40.0.0/16` with two public subnets (ALB and, by default, the tasks) and two private subnets (RDS)
- Three security groups: ALB port 80 from the required `AllowedCidr`; task port 8080 from the ALB only, plus 8080–8081 and 9000 from the task group itself; RDS port 5432 from the tasks
- The three generated secrets, RDS PostgreSQL 16 (`db.t4g.micro`, 20 GB gp3, not public, deletion protection off), and a log group kept for 7 days. The template encrypts the RDS volume with the default AWS-managed key. The run did not record a separate encryption check
- A Cloud Map private namespace `aorg.local` with `aorg` and `tool-sink` multivalue A records (TTL 10)
- An internet-facing ALB, an IP-mode target group on port 8080 with `GET /healthz` (10 second interval, 2 healthy / 3 unhealthy, 30 second deregistration delay), and an HTTP listener
- Fargate services `tool-sink` (0.25 vCPU, 0.5 GB) and `aorg-server` (0.5 vCPU, 1 GB, `X86_64`, circuit breaker with rollback, 300 second health-check grace so a cold public-image pull can pass `/healthz`)

There is no container `healthCheck` and ECS Exec is left off. Both need a shell, and the chiseled image does not have one. The ALB target-group check on `/healthz` is the health check the run used. Both targets were healthy when the stack reached `CREATE_COMPLETE`.

### What the run checked

`/healthz` through the ALB returned 200. The body included `"mode":"appliance"`, `"cluster":"none"`, `"org":"ScaleOrderMesh"`, `"podIp":"127.0.0.1"`, and a `podName` equal to the task hostname (`ip-10-40-…`). Unauthenticated `GET /v1/state` returned 401.

`infra/aws/ecs/verify_ecs.py` is that scale check. It does not grant FinanceLead approvals: `ApprovalGranted` on `/v1/ingress` is rejected (see [Human gates](#8-human-gates)). Orders over $500 stay parked, and the totals below are the auto-captured $200 orders only.

| Step | Result |
| :--- | :--- |
| 2 tasks, 24 orders | MetricsActor `completed_orders: 16`, `total_revenue_usd: 3200` |
| Scale to 3, 12 more orders | `24` and `4800`. Stable in about 64 seconds |
| `aws ecs stop-task` on one task, then replay 6 duplicate `OrderPlaced` envelopes, then scale to 2 | Same totals. 24 `OrderAuditLog` rows, no duplicates. A task-definition rollout in the same session took 170–262 seconds, mostly the 30 second deregistration delay plus image pull and health checks |
| Secrets, TLS, logs | Password arrived from the JSON key. RDS accepted `SSL Mode=Require`. The awslogs driver wrote both services |
| `GET /api/stream` | Cut at 60 seconds on the default ALB idle timeout, after the 99-byte `connected` event (`curl` exit 18). With `idle_timeout.timeout_seconds` of 3600, an idle stream stayed open for a 100 second client window (`curl` exit 28, the client timer) |

Auto-captured orders completed, which means `PaymentApi` and `InventoryApi` reached the tool sink at `tool-sink.aorg.local`. The `aorg` Cloud Map record was not used for rendezvous.

Read the admin key from Secrets Manager and point the harness at the ALB:

```bash
ALB_URL=$(aws cloudformation describe-stacks --stack-name aorg-ecs \
  --query "Stacks[0].Outputs[?OutputKey=='AlbUrl'].OutputValue" --output text)
ADMIN_KEY=$(aws secretsmanager get-secret-value \
  --secret-id aorg-ecs/admin-api-key --query SecretString --output text)
ALB_URL="$ALB_URL" ADMIN_KEY="$ADMIN_KEY" CLUSTER=aorg-ecs \
  python3 infra/aws/ecs/verify_ecs.py
```

### Teardown

`infra/aws/ecs/teardown.sh` deletes the stack. RDS goes with it and does not take a final snapshot. The script then force-deletes the three secrets. CloudFormation only schedules that delete, and Secrets Manager keeps the name for 7 days, which blocks creating the same stack name again. The checked teardown left the secrets in that window. This script force-deletes them so the same stack name can be created again.

ECR repositories are not in the stack. The run left about 0.45 GB there (about $0.05 per month). Delete them with `aws ecr delete-repository --repository-name <name> --force` when you want them gone. Inactive task definitions can remain listed after the cluster itself is gone. They are not running tasks.

---

## 5. Option B: one EC2 instance and Docker Compose

`infra/aws/ec2/aorg-ec2.yaml` is the quick-start path. It creates its own VPC `10.41.0.0/16`, one public subnet, a `t3.small` on Amazon Linux 2023 (IMDSv2 required, 20 GB encrypted gp3), and an instance role with SSM and ECR read access. There is no SSH key and no port 22. The security group allows port 8080 from `AllowedCidr` only.

```bash
# Images come from the same build as Option A.
PUSH=1 infra/aws/ecs/build.sh
infra/aws/ec2/deploy.sh
# ALLOWED_CIDR=203.0.113.4/32 infra/aws/ec2/deploy.sh
```

When `ALLOWED_CIDR` is unset, `deploy.sh` uses the address returned by `checkip.amazonaws.com`. The checked runner's egress address rotated, the security group did not match the new address, and the public IP was not reached from outside. SSM Run Command on the instance did work.

User data installs Docker and the Compose v2.32.4 CLI plugin (AL2023 has no `docker-compose-plugin` package), then `cfn-init` writes Compose and starts `public.ecr.aws/docker/library/postgres:16` (so the pull does not depend on Docker Hub), the tool sink, and `aorg-server`. The shell trace is off, so the generated database and admin passwords are not written to the cloud-init log. `.env` is created only when it is missing, mode 600. A later stack update rewrites `compose.yaml` through `cfn-hup` and runs `docker compose up -d`, which keeps `.env` and the `pgdata` volume. That update path was not part of the checked run. The local Postgres connection string has no `SSL Mode`. The stock image is not serving TLS, and `SSL Mode=Require` against it was not tried. User data waits until `http://127.0.0.1:8080/healthz` returns before it prints `AORG_QUICKSTART_READY` (up to five minutes). The checked user data printed that line when `docker compose up -d` returned, and `/healthz` was confirmed afterward over SSM. CloudFormation finishes before user data does.

Checked over SSM, on the instance:

- `/healthz` returned 200. `podName` was the container id.
- Three orders: two auto-captured at $200 and one $750 order parked for FinanceLead. MetricsActor was 2 completed and $400. The tool sink reported `totalCaptures` 2 and `duplicates` 0.
- Unauthenticated `/v1/state` returned 401.
- `docker compose restart aorg-server` was healthy again in 2 seconds, and the totals were still 2 and $400.

List price for a `t3.small` in `us-west-2` is about $0.021 per hour, plus the 20 GB volume. You own backups of the `pgdata` volume (EBS snapshots or `pg_dump`). `infra/aws/ec2/teardown.sh` deletes the instance and that volume.

⚠️ Reaching port 8080 from outside the VPC was not completed. When the client address is not stable, start a port-forwarding session instead of widening the security group. That session was not part of the checked run:

```bash
aws ssm start-session --target <instance-id> \
  --document-name AWS-StartPortForwardingSession \
  --parameters portNumber=8080,localPortNumber=8080
```

---

## 6. Gotchas from the run

The table is hosting behavior. [Known issues](#known-issues) is current `main` behavior in the server. Delete that subsection when those server changes are merged. The table and the rest of this page stay.

| Gotcha | What the run showed | What to do |
| :--- | :--- | :--- |
| Chiseled image | `ls` is not in the image. ECS Exec and a `CMD-SHELL` health check cannot run | Use the ALB check on `GET /healthz`. Leave `healthCheck` off the container definition |
| AL2023 and Compose | The AMI has no `docker-compose-plugin` package | The EC2 user data installs the `v2.32.4` plugin binary under `/usr/local/lib/docker/cli-plugins` |
| Image architecture | The run built `linux/amd64` on an x86 machine and pinned the task to `X86_64`. An architecture mismatch was not produced | Keep `--platform linux/amd64`, or build `linux/arm64` and set `CpuArchitecture=ARM64`. ⚠️ ARM64 was not deployed |
| Anthropic on Bedrock | Haiku 4.5 worked once, then the use-case form error. The Sonnet 4.5 example id was rejected as Legacy. The blocked judge surfaced as `EVAL_ERROR` / `Invalid numeric operand: 'null'` with no Bedrock line in CloudWatch | Submit the Bedrock use-case form before Anthropic calls. Probe with `aws bedrock-runtime converse` before you point a judge at a model. Nova Lite did not need the form |
| Target deregistration | The AWS default delay is 300 seconds. The template sets 30. A fresh task-definition deploy still took about 3–4 minutes | Leave the 30 second delay. The rest of the time was image pull and health checks |
| Secret names after delete | CloudFormation's secret delete enters a 7 day recovery window and is not billed. The same name cannot be created again until the window ends or the secret is force-deleted | `teardown.sh` force-deletes `<stack>/db`, `<stack>/admin-api-key`, and `<stack>/cluster-secret` after the stack is gone |
| EC2 client address | `checkip.amazonaws.com` returned three different addresses in three calls from the runner. The security group stayed on the first one, and the public IP was not reached | Set `ALLOWED_CIDR` to an address you control, or use SSM. Run Command itself was checked |

### Known issues

True on current `main`, and what the 2026-12-13 run measured. A separate change is fixing these in the server. Delete this subsection when that change is merged.

- **ECS advertised address.** With `POD_IP` unset, `/healthz` and ingress reported `podIp` and `ingressPod` as `127.0.0.1`. `podName` fell back to the task hostname (`ip-10-40-…`). ECS has no downward API. `OrgClusterRouter` uses `PodIp` as its ring id, so `AORG_CLUSTER=rendezvous` would add a phantom `127.0.0.1` member. The checked run used `AORG_CLUSTER=none`. The server change reads the task address from `ECS_CONTAINER_METADATA_URI_V4` (`Networks[0].IPv4Addresses[0]`), or the first non-loopback IPv4.
- **`/api/stream` has no heartbeat.** The server wrote a 99-byte `connected` event and then nothing. The ALB's default 60 second idle timeout closed the stream (`curl` exit 18). With `idle_timeout.timeout_seconds` of 3600, the same idle stream stayed open for a 100 second client window (`curl` exit 28). The template default is now 3600, because this branch does not add an SSE heartbeat. The first check measured 60.
- **No `aorg-server --healthcheck`.** The chiseled image has no shell, so an ECS or Docker `CMD-SHELL` check cannot run. The ALB check on `GET /healthz` is what the run used. The server change is a `--healthcheck` that GETs `http://127.0.0.1:$PORT/healthz` and exits with that status.
- **Postgres password is one connection-string field.** Bindings assemble a single Npgsql string, so `;`, `'`, and `=` in the password break it. RDS managed master-password rotation (about every 7 days) leaves running tasks on the previous password until they are replaced. The template generates the password with `ExcludePunctuation: true` and does not set `ManageMasterUserPassword`. The server change is separate host, user, password, and TLS settings, and picking up a rotated secret without relying on those constraints.
- **`/v1/approvals/pending` was empty while orders were parked.** The endpoint returned `[]` for order-mesh orders over $500 and for the Level 04 receipt at `pending_usd: 412`. `ApprovalGranted` on `/v1/ingress` is rejected ("use the signed approvals endpoint"), so `verify_ecs.py` does not approve those orders, and `infra/scale-test/server/aca/verify_server_aca.py` still posts `ApprovalGranted` to ingress. The AWS run did not call `POST /v1/approvals/{id}/decide`.

---

## 7. Paths that were not exercised

The template has switches for several of these. They were not deployed. Leave them off unless you are prepared to test them.

- ⚠️ **Admin port.** `EnableAdminPort=true` sets `AORG_ADMIN_PORT=8081`. The ALB stays on 8080, and 8081 is only in the task security group. The checked services kept state, the UI, and `/api/stream` on 8080 behind `admin_api_key`. An empty `AORG_ADMIN_PORT` is what the server treats as "no admin port".
- ⚠️ **Rendezvous.** `ClusterMode=rendezvous` sets `AORG_CLUSTER` and `CLUSTER_HEADLESS_HOST=aorg.<namespace>` (default `aorg.aorg.local`). Cloud Map multivalue records are created either way. The checked tasks reported `podIp` `127.0.0.1`, so this mode was left off. The multi-replica check used `AORG_CLUSTER=none`.
- ⚠️ **Private tasks, NAT, and VPC endpoints.** `PrivateTasksWithNat=true` puts tasks in the private subnets, turns off the public IP, and adds one NAT Gateway in the first public subnet. The services in that mode wait on the NAT route. It was not created. Interface endpoints (`ecr.api`, `ecr.dkr`, `logs`, `secretsmanager`, `bedrock-runtime`, about $7 per month per endpoint per AZ at list price) plus an S3 gateway endpoint are the other way to pull images without NAT. They are not in the template.
- ⚠️ **HTTPS.** No domain and no ACM certificate were used. The listener is HTTP on port 80.
- ⚠️ **`aorg-server --mode api`.** The task runs `AORG_MODE=appliance` on the order-mesh spec. API mode, the org registry, and registry `LISTEN/NOTIFY` were not run. See [No-code server](./server.md).
- ⚠️ **Idle reminders.** No reminder fired while a task sat idle. Postgres reminder storage was not the subject of the run.
- ⚠️ **ARM64 / Graviton tasks.** `CpuArchitecture=ARM64` is accepted by the template and was not deployed. The EC2 AMI is x86_64 Amazon Linux 2023; a Graviton instance type does not match it.
- ⚠️ **App Runner.** Not deployed. It publishes one port, so the admin/public split has nowhere to go, and it throttles CPU between requests, which would stall reminders, the stale-outbox reaper, and registry polling. Those effects were not measured.
- ⚠️ **EKS.** Not deployed. The AKS rendezvous layout in [Deploying to Azure](./deploy-azure.md) is the shape to follow when it is: a headless Service and `POD_IP` from the downward API, which ECS does not provide.
- ⚠️ **EFS and file state.** Not used.
- ⚠️ **GitHub OIDC deploy role.** Not created. See [CI](#9-ci).

Orleans clustering is a separate limit. `AutoOrg.Runtime.Orleans` in this repo stores membership, actor state, and reminders in Azure Table. The run did not start an Orleans silo. On AWS, use `AORG_CLUSTER=none` and Postgres.

---

## 8. Human gates

⚠️ The AWS run did not call the approval endpoints.

Posting `ApprovalGranted` to `/v1/ingress` returns an error telling the caller to use the signed approvals endpoint. `infra/aws/ecs/verify_ecs.py` leaves every order over $500 parked and checks the auto-captured totals only. During the run, `GET /v1/approvals/pending` returned `[]` while those orders were parked.

`POST /v1/approvals/{id}/decide` and the HMAC callback are the product path. `oidc_authority` is generic OIDC discovery, so a Cognito user pool or an Entra ID tenant can be the issuer. Neither was configured in the run. The Azure guide's Entra ID steps are in [Human gates and enterprise AuthZ in Azure](./deploy-azure.md#7-human-gates-and-enterprise-authz-in-azure).

---

## 9. CI

The repository's verify and build gate is cloud-neutral. [The Azure guide's GitHub Actions sample](./deploy-azure.md#8-cicd-formal-verification-gate-github-actions) is that gate: `aorg verify`, `aorg build`, and the test suite. It does not deploy anywhere.

⚠️ A GitHub Actions role that pushes to ECR and calls `ecs:UpdateService` was not created. When you add one, use GitHub's OIDC provider and a role trust limited to this repository, and keep long-lived AWS keys out of the workflow. That role was not part of the checked run, so this page does not include a trust policy for it.
