---
title: Deploying to Kubernetes
description: "Helm chart and aorg deploy kubernetes for any cluster: single replica, PostgreSQL state, control plane, or Orleans silo mesh."
---

# Deploying `auto-org` to Kubernetes

The Helm chart in `infra/kubernetes/helm/auto-org` runs `ghcr.io/danielgerlag/aorg-server:latest` on any conformant Kubernetes cluster (managed, on-prem, kind, k3d, or minikube). The same chart is embedded in the `aorg` CLI.

## Quick start

```bash
aorg deploy kubernetes                                   # current kubeconfig context, namespace auto-org
kubectl port-forward -n auto-org svc/auto-org 8080:80
KEY=$(kubectl get secret auto-org -n auto-org -o jsonpath='{.data.admin-api-key}' | base64 -d)
curl http://localhost:8080/healthz
curl -H "X-AutoOrg-Api-Key: $KEY" http://localhost:8080/v1/state/ExpenseActor/c1
aorg undeploy kubernetes
```

Or install directly with Helm:

```bash
helm install auto-org infra/kubernetes/helm/auto-org --namespace auto-org --create-namespace
```

With no org specified, the release runs the Level 01 expense checker bundled in the chart.

## Topologies

| Mode | Key Helm values | Notes |
| :--- | :--- | :--- |
| Single replica, file state (default) | `state.store=file` | `json_dir` on a `/state` PVC. Requires `replicaCount=1`. |
| Multi-replica, PostgreSQL | `state.store=postgres` | Shared `autoorg_pending_role_tasks` table and Postgres actor store. |
| Orleans silo mesh | `cluster.mode=orleans`, `cluster.orleans.provider=postgres` or `redis` | N silos form an Orleans cluster via the membership table (no DNS discovery needed). Does not serve `/ui`. |
| Multi-org control plane | `server.mode=api`, `state.store=postgres` | Deploy and manage multiple orgs via `/v1/orgs/*` and `/mission`. |

```bash
aorg deploy kubernetes --state-store postgres
aorg deploy kubernetes --orleans-provider postgres
aorg deploy kubernetes --orleans-provider redis --replicas 3
```

## Production backing services

For dev/test, `postgresql.bundled=true` and `redis.bundled=true` run single-pod StatefulSets in the release. For production, point at managed PostgreSQL or Redis:

```yaml
# prod.yaml
replicaCount: 3
state:
  store: postgres
cluster:
  mode: orleans
  orleans:
    provider: postgres
postgresql:
  external:
    host: aorg.postgres.example.internal
    database: aorg
    username: aorg
    existingSecret: aorg-db    # key "password"
    sslMode: Require
```

```bash
aorg deploy kubernetes --postgres external --values prod.yaml
```

Connect directly to PostgreSQL without a transaction-mode pooler (such as PgBouncer in transaction mode): actor locks use session-level `pg_advisory_lock`, and reminders and the org registry use `LISTEN/NOTIFY`.

## Portable Agent Sandboxes (`kubernetes-sigs/agent-sandbox`)

Enable `sandboxes.enabled=true` in the Helm chart to provision a `SandboxTemplate`, a `SandboxWarmPool` (named `sandboxes.warmPoolName` when set, otherwise `sandboxes.templateName` so it matches `SandboxClaim.spec.warmPoolRef.name` out of the box — including when `sandboxes.warmPoolReplicas: 0` for on-demand pods without standby replicas; supports gVisor or Kata via `sandboxes.runtimeClassName`), and least-privilege RBAC for `SandboxClaim`:

```yaml
sandboxes:
  enabled: true
  templateName: aorg-agent-sandbox
  # warmPoolName: ""                 # optional; defaults to templateName
  image: python:3.12-slim
  runtimeClassName: gvisor
  warmPoolReplicas: 3
```

When `sandboxes.enabled=true`, the chart enables `automountServiceAccountToken: true` on the `aorg-server` pod and binds the `agent-sandbox-claimer` Role to the pod's ServiceAccount (`aorg.serviceAccountName`, overridable via `sandboxes.serviceAccountName`).

Then set `[sandboxes] backend = "k8s_agent_sandbox"` in your bindings (with optional `template` / `warm_pool` if you override the chart defaults). `aorg-server` (via `AutoOrg.Sandbox.Kubernetes` / `KubernetesClient`) and Python hosts (via `autoorg-core[kubernetes]`) call the Kubernetes API directly using the pod's ServiceAccount and execute Pod commands over the Kubernetes WebSocket exec API, so no `kubectl` binary is needed inside the chiseled container image. See [Portable Agent Sandboxes](/sandboxes) for profile, egress proxy, and workload identity settings.

## Secrets and models

- The chart generates `admin-api-key` and `cluster-secret` into Secret `<release>` (or pass `secrets.existingSecret`). Passwords never appear in ConfigMaps or pod specs.
- `aorg deploy kubernetes` passes `--vertex-api-key`, `--bedrock-api-key` and `--azure-client-secret` to Helm on its standard input, never in a file or in Helm's arguments. For that reason `--values -` isn't available. `--set` does become a Helm argument, which other users of the computer may be able to see, so don't put secrets in it.
- Inject model provider keys via `secrets.envFromSecrets` and pass custom bindings with `--set-file bindings.content=aorg.prod.toml`:

```bash
kubectl -n auto-org create secret generic model-keys \
  --from-literal=vertex="$VERTEX_API_KEY" \
  --from-literal=bedrock="$AWS_BEARER_TOKEN_BEDROCK"

helm upgrade --install auto-org infra/kubernetes/helm/auto-org -n auto-org \
  --set-file bindings.content=aorg.prod.toml \
  --set secrets.envFromSecrets[0].name=VERTEX_API_KEY \
  --set secrets.envFromSecrets[0].secretName=model-keys \
  --set secrets.envFromSecrets[0].key=vertex \
  --set secrets.envFromSecrets[1].name=AWS_BEARER_TOKEN_BEDROCK \
  --set secrets.envFromSecrets[1].secretName=model-keys \
  --set secrets.envFromSecrets[1].key=bedrock
```

For `models.provider=foundry`, the chart writes `[foundry]` bindings and injects `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET`.

## Gotchas

- **Orleans schema init:** When `cluster.orleans.provider=postgres`, an init container applies the bundled Orleans 10.4.2 PostgreSQL schema under an advisory lock. Set `cluster.orleans.initSchema=false` if you manage schemas yourself.
- **Redis persistence:** When using Redis for Orleans state/reminders, enable AOF persistence and `maxmemory-policy noeviction`.
- **Shared server config:** See [No-Code Server Reference](/server) for ingress signing, approval auth, admin-port isolation, and [Persistence & Recovery](/persistence) for backend details. Full chart values are in `infra/kubernetes/helm/auto-org/values.yaml`.
