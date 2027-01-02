---
title: Deploying to AWS
description: aorg deploy aws CLI, CloudFormation templates for ECS Fargate + RDS PostgreSQL 16 or EC2, and Amazon Bedrock task-role access.
---

# Deploying `auto-org` to AWS

Reference CloudFormation templates and scripts for `ghcr.io/danielgerlag/aorg-server:latest` live under `infra/aws/ecs/` (ECS Fargate + ALB + RDS PostgreSQL 16) and `infra/aws/ec2/` (single EC2 instance + Docker Compose). Creating the ECS stack takes about 10 minutes (mostly RDS); deleting takes about 5 minutes.

![AWS reference architecture: Internet through Application Load Balancer to ECS Fargate aorg-server, connecting to RDS PostgreSQL 16, Cloud Map tool sink, and Amazon Bedrock](/diagrams/deploy-aws.svg)

## Quick start with `aorg deploy aws`

`aorg deploy aws` uses the AWS SDK for .NET credential chain (`--profile`, `--region`, or env vars) with no `aws` CLI shell-out and no local Docker build. Each CLI version deploys the ECS and EC2 CloudFormation templates embedded in that binary, so the stack matches the CLI you ran:

```bash
aorg deploy aws --region us-west-2 --dry-run
aorg deploy aws examples/learning-curve/01-hello-actor.aorg --region us-west-2
aorg deploy aws path/to/org.orgir.json --model-provider bedrock --model-id us.amazon.nova-lite-v1:0 --region us-west-2
aorg deploy aws examples/learning-curve/01-hello-actor.aorg --target ec2 --region us-west-2
aorg undeploy aws --region us-west-2
```

- Passing a `.aorg` or `.orgir.json` uploads a content-addressed bundle to `s3://auto-org-deploy-<account>-<region>/<stack>/org-<sha256>.orgir.json`. Leaving the path off boots multi-org `api` mode.
- When `--allowed-cidr` is omitted on create, the CLI detects your public IPv4 `/32`. Behind a VPN or rotating NAT, pass `--allowed-cidr` explicitly.
- Rotate a Bedrock API key by re-running with `--bedrock-api-key <new-key>`; the CLI bumps `BedrockApiKeyRevision` so ECS rolls tasks automatically.

## Deploy with the AWS CLI

Use `aws cloudformation deploy` when you want the AWS CLI and a template file from this repository or from a GitHub release. `AllowedCidr` is required. Pass `--capabilities CAPABILITY_IAM` because the templates create IAM roles.

From a clone of this repository:

```bash
# ECS Fargate + ALB + RDS PostgreSQL 16
aws cloudformation deploy \
  --region us-west-2 \
  --stack-name auto-org \
  --template-file infra/aws/ecs/aorg-ecs.yaml \
  --capabilities CAPABILITY_IAM \
  --parameter-overrides AllowedCidr=203.0.113.4/32

# Single EC2 instance + Docker Compose
aws cloudformation deploy \
  --region us-west-2 \
  --stack-name auto-org-ec2 \
  --template-file infra/aws/ec2/aorg-ec2.yaml \
  --capabilities CAPABILITY_IAM \
  --parameter-overrides AllowedCidr=203.0.113.4/32
```

GitHub releases also attach `aorg-ecs.yaml` and `aorg-ec2.yaml` for that version. Download those files and pass them as `--template-file` so the stack matches the release. Pin `ImageUri` to the same tag when you want the server image from that release:

```bash
gh release download vX.Y.Z --pattern 'aorg-ecs.yaml' --pattern 'aorg-ec2.yaml'
aws cloudformation deploy \
  --region us-west-2 \
  --stack-name auto-org \
  --template-file aorg-ecs.yaml \
  --capabilities CAPABILITY_IAM \
  --parameter-overrides AllowedCidr=203.0.113.4/32 ImageUri=ghcr.io/danielgerlag/aorg-server:vX.Y.Z
```

`infra/aws/ecs/deploy.sh` and `infra/aws/ec2/deploy.sh` wrap the same templates for local ECR images. Prefer `aorg deploy aws` unless you need the AWS CLI path.

| Parameter | Default | Notes |
| :--- | :--- | :--- |
| `ImageUri` | `ghcr.io/danielgerlag/aorg-server:latest` | `linux/amd64` server image. |
| `OrgSourceUrl` | empty | Optional HTTPS or `s3://` URL of a `.aorg` or `.orgir.json`. Empty boots multi-org `api` mode. |
| `ModelProvider` | `none` | `bedrock` (writes `[bedrock]` bindings and grants `bedrock:InvokeModel`) or `foundry`. |
| `DesiredCount` | `1` | ECS task count. Use `OrleansProvider=postgres` or `redis` when scaling past 1 replica. |
| `OrleansProvider` | `none` | `postgres` (RDS) or `redis` (ElastiCache) runs tasks as an Orleans silo mesh (`AORG_CLUSTER=orleans`). |
| `AllowedCidr` | required | IPv4 CIDR allowed to reach the ALB (port 80) or EC2 port `8080` (no `0.0.0.0/0` default). |
| `AlbIdleTimeout` | `3600` | Keeps SSE `/api/stream` open (server sends heartbeat comments every 15s). |
| `FilesBucketName` | empty | Optional S3 bucket for `[files]` (`backend = "s3"`), e.g., cross-node sandbox workspace archives. Grants task/instance role S3 access. |
| `SandboxBackend` | `none` | Optional agent sandbox backend (`e2b`, `daytona`, `k8s_agent_sandbox`, `local_dir`). Emits `[threads]` and `[sandboxes]` in `aorg.toml`. |
| `SandboxApiUrl` | empty | Optional API URL (`api_url` for `e2b`/`daytona`, `api_endpoint` for `k8s_agent_sandbox`). |
| `SandboxApiKey` | empty | Optional sandbox API key or Kubernetes bearer token. Stored in Secrets Manager as `<stack>/sandbox-api-key` and injected as `SANDBOX_API_KEY`. |
| `SandboxWorkspaceArchive` | `none` | `none` or `filestore`. Setting `filestore` requires `FilesBucketName` so archives persist in S3. |
| `SandboxK8sNamespace` | empty | Optional Kubernetes namespace for `k8s_agent_sandbox`. |
| `SandboxK8sTemplate` | empty | Optional `SandboxTemplate` name for `k8s_agent_sandbox`. |

## AWS service mapping

| Role | AWS service | Notes |
| :--- | :--- | :--- |
| Compute | ECS Fargate + ALB (or EC2 / EKS) | `AORG_HOST=0.0.0.0`; ALB checks `GET /healthz`. |
| Database | RDS PostgreSQL 16 (`db.t4g.micro`) | Direct connection (`SSL Mode=Require`); do not put RDS Proxy in front. |
| Secrets | AWS Secrets Manager | `<stack>/admin-api-key`, `<stack>/db`, `<stack>/cluster-secret`, `<stack>/bedrock-api-key`, `<stack>/sandbox-api-key`. |
| Files / archives | Amazon S3 (`[files] backend = "s3"`) | Optional `FilesBucketName` for cross-node workspace archives and claim-check `File` payloads. |
| Logs | CloudWatch Logs | `/ecs/<stack>`. |
| Models | Amazon Bedrock | Uses ECS task IAM role (or `AWS_BEARER_TOKEN_BEDROCK` via `--bedrock-api-key`). See [Amazon Bedrock](/bedrock). |

## Gotchas

- **No RDS Proxy:** Actor locking uses session-level `pg_advisory_lock` and the registry uses `LISTEN/NOTIFY`. Connect directly to RDS.
- **No shell in container:** The `aorg-server` image is chiseled (no `/bin/sh`), so ECS Exec and shell-based container health checks do not apply; the ALB health check hits `GET /healthz` directly.
- **Bedrock Anthropic models:** Require submitting the AWS Bedrock Anthropic use-case form in your account before they answer.
- **Plaintext ALB default:** The default ALB serves HTTP unless you pass an ACM `CertificateArn`. For production, attach TLS and restrict `AllowedCidr`.
- **EKS & shared config:** For EKS, use the [Kubernetes Helm chart](./deploy-kubernetes.md). See [No-Code Server Reference](/server) for ingress HMAC signing and approval authentication.
