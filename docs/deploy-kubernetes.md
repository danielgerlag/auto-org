---
title: Deploying to Kubernetes
description: A Helm chart and aorg deploy kubernetes for any cluster. One replica with file or PostgreSQL state, or an Orleans silo mesh on PostgreSQL or Redis.
---

# Deploying `auto-org` to Kubernetes

The Helm chart in `infra/kubernetes/helm/auto-org` runs the turnkey **`aorg-server`** image (`ghcr.io/danielgerlag/aorg-server:latest`) on any conformant Kubernetes cluster: a managed service, an on-premises cluster, or a local one such as kind, k3d, or minikube. It uses no cloud-specific resources. The same chart is embedded in the `aorg` CLI, so `aorg deploy kubernetes` installs it without a checkout.

As on AWS, Azure, and Google Cloud, the `.aorg` spec does not change between environments. The chart supplies the bindings, the secrets, and the topology.

## Quick start

```bash
aorg deploy kubernetes                                   # current kubeconfig context, namespace auto-org
kubectl port-forward -n auto-org svc/auto-org 8080:80
KEY=$(kubectl get secret auto-org -n auto-org -o jsonpath='{.data.admin-api-key}' | base64 -d)
curl http://localhost:8080/healthz
curl -H "X-AutoOrg-Api-Key: $KEY" http://localhost:8080/v1/state/ExpenseActor/c1
aorg undeploy kubernetes
```

Or with Helm directly:

```bash
helm install auto-org infra/kubernetes/helm/auto-org --namespace auto-org --create-namespace
```

With no org, the release runs the Level 01 expense checker that ships with the chart.

## Topologies

| Mode | Values | What runs |
| :--- | :--- | :--- |
| One replica, file state (default) | `state.store=file` | One pod. Actor state is `json_dir` on a persistent volume at `/state`, so it survives restarts and upgrades. File state allows one writer, so `replicaCount` must be 1. |
| One or more replicas, PostgreSQL state | `state.store=postgres` | The PostgreSQL actor store. The approval inbox is the shared `autoorg_pending_approvals` table, so any replica can list and decide. Without Orleans, each replica serves the actors it activated. |
| Orleans silo mesh | `cluster.mode=orleans`, `cluster.orleans.provider=postgres` or `redis` | N pods form one Orleans cluster. Grain state, membership, and reminders live in the Orleans store. `state.store` is `memory` (the default for Orleans) or `postgres`. |
| Control plane | `server.mode=api`, `state.store=postgres` | The multi-org control plane. No org is loaded; orgs are deployed through its API, and the registry is in PostgreSQL. |

```bash
aorg deploy kubernetes --state-store postgres                      # bundled PostgreSQL
aorg deploy kubernetes --orleans-provider postgres                  # 2 silos and bundled PostgreSQL
aorg deploy kubernetes --orleans-provider redis --replicas 3        # 3 silos and bundled Redis
```

### Orleans clustering

Each server pod gets `AORG_CLUSTER=orleans`, `ORLEANS_PROVIDER`, `ORLEANS_STORAGE_CONN`, and `POD_IP` from the downward API, which the silo advertises. The silo port (`cluster.orleans.siloPort`, default 11111) and gateway port (`cluster.orleans.gatewayPort`, default 30000) are passed to the server as `ORLEANS_SILO_PORT` and `ORLEANS_GATEWAY_PORT`, and declared on the pod, on a headless service, and in the optional NetworkPolicy. Silos find each other through the membership table, not DNS, so no extra discovery service is needed.

```bash
curl -H "X-AutoOrg-Api-Key: $KEY" http://localhost:8080/ring
# {"cluster":"orleans","self":"10.244.0.20","podName":"auto-org-0","peers":["10.244.0.20","10.244.0.21"]}
```

| Provider | Setup |
| :--- | :--- |
| `postgres` | Before each silo starts, an init container (`postgres:16-alpine`) applies the Orleans 10.4.2 ADO.NET PostgreSQL scripts in one transaction under an advisory lock, only when `orleansquery` does not exist yet. It connects to the same database as the silos: the one built from `postgresql.*`, or the one in `cluster.orleans.connectionString` or `cluster.orleans.existingSecret` (host, port, database, user name, password, and SSL mode are read from the Npgsql connection string). The scripts ship in the chart, so no internet access is needed. Set `cluster.orleans.initSchema=false` when you manage the schema yourself. |
| `redis` | No schema step. Use a Redis with persistence (AOF) and `maxmemory-policy noeviction` when it holds state you keep. |

Orleans mode does not serve the embedded UI. All silos must use the same provider and store. Changing the provider of a running release does not move state or reminders.

The server pods are a StatefulSet with `podManagementPolicy: Parallel`, so every silo starts at once, and a rolling update replaces one pod at a time. With more than one replica the chart adds a PodDisruptionBudget (`maxUnavailable: 1`) and spreads pods across nodes when it can.

## Backing services

For development and test, the chart can run PostgreSQL 16 and Redis as single-pod StatefulSets in the release:

| Value | Default | What it does |
| :--- | :--- | :--- |
| `postgresql.bundled` | `false` | PostgreSQL 16 with a generated password and a 2 GiB volume (`postgresql.persistence.*`). The CLI turns it on when the release needs PostgreSQL and you did not pass `--postgres external`. |
| `redis.bundled` | `false` | Redis 7.4 with a generated password, AOF, and `noeviction`. Data is on an `emptyDir` unless `redis.persistence.enabled=true`. |

For production, point the chart at managed services:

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
    existingSecret: aorg-db          # key "password"
    sslMode: Require
```

```bash
aorg deploy kubernetes --postgres external --values prod.yaml
```

| Value | What it does |
| :--- | :--- |
| `postgresql.external.host`, `port`, `database`, `username`, `sslMode`, `trustServerCertificate` | The server. The chart builds the Npgsql connection string for the actor store, the registry, and Orleans from these and the password. `sslMode` takes the Npgsql names `Disable`, `Allow`, `Prefer`, `Require`, `VerifyCA`, and `VerifyFull`. |
| `postgresql.external.password` or `existingSecret` + `existingSecretPasswordKey` | The password. A value is stored in the chart's Secret; an existing Secret is referenced. |
| `redis.external.connectionString` or `existingSecret` + `existingSecretKey` | A StackExchange.Redis string such as `redis.example.internal:6380,password=...,ssl=true,abortConnect=false` |
| `cluster.orleans.connectionString` or `existingSecret` + `existingSecretKey` | A complete Orleans connection string, when it differs from the one built above |

Connect directly to PostgreSQL. Do not put a transaction-mode pooler in front of these connections: actor locks are session-level `pg_advisory_lock`, and reminders and the org registry use `LISTEN/NOTIFY`.

## Secrets

The chart generates the admin API key and the cluster secret into the Secret `<release>` (keys `admin-api-key` and `cluster-secret`) on install and keeps them on every upgrade. Other generated values and the credentials you pass are in `<release>-generated`, and the bundled PostgreSQL password is in `<release>-db-auth`. Uninstalling the release deletes the first two, but keeps `<release>-db-auth` when the bundled database has a persistent volume, because the volume outlives the release and PostgreSQL keeps the password it was first initialized with.

| Value | What it does |
| :--- | :--- |
| `secrets.existingSecret` | Use your own Secret instead. It must hold `admin-api-key` and `cluster-secret` (names set by `secrets.adminApiKeyKey` and `secrets.clusterSecretKey`). |
| `secrets.env` | A map of environment variable names to values, stored in the chart Secret and injected into the server, such as model provider keys |
| `secrets.envFromSecrets` | Environment variables from Secrets you manage: `[{ name: OPENROUTER_API_KEY, secretName: model-keys, key: openrouter }]` |

No password or key appears in the ConfigMap or the pod spec. The generated `aorg.toml` uses `${VAR}` expansion, and connection strings that need a password are composed in the pod from Secret-backed variables:

```toml
[actors]
backend = "postgres"
connection_string = "Host=${PG_HOST};Port=${PG_PORT};Database=${PG_DATABASE};Username=${PG_USER};Password=${PG_PASSWORD};SSL Mode=Require;Trust Server Certificate=true"

[server]
admin_api_key = "${ADMIN_API_KEY}"
approval_mode = "deferred"

[ingress]
sync_wait_sec = 25
```

Approval decisions fail closed. `server.approvals` defaults to `deferred`, and with `admin_api_key` set and no HMAC secret or JWT issuer, `POST /v1/approvals/{id}/decide` needs the admin key. Without it the request gets 401 and the gate stays parked. See [Human gates](./deploy-aws.md#9-human-gates).

## Models

`models.provider=foundry` writes `[foundry]` and the same deployment (`models.modelId`) for every tier name the shipped examples use, and injects `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET` (from `models.foundry.clientSecret` or `models.foundry.existingSecret`).

For any other provider, pass the bindings and the credentials:

```bash
helm upgrade --install auto-org infra/kubernetes/helm/auto-org -n auto-org \
  --set-file bindings.content=aorg.prod.toml \
  --set secrets.envFromSecrets[0].name=OPENROUTER_API_KEY \
  --set secrets.envFromSecrets[0].secretName=model-keys \
  --set secrets.envFromSecrets[0].key=openrouter
```

The same pattern supplies model provider API keys from a Secret you manage:

```bash
kubectl -n auto-org create secret generic model-keys \
  --from-literal=vertex="$VERTEX_API_KEY" --from-literal=bedrock="$AWS_BEARER_TOKEN_BEDROCK"
helm upgrade --install auto-org infra/kubernetes/helm/auto-org -n auto-org \
  --set secrets.envFromSecrets[0].name=VERTEX_API_KEY \
  --set secrets.envFromSecrets[0].secretName=model-keys \
  --set secrets.envFromSecrets[0].key=vertex \
  --set secrets.envFromSecrets[1].name=AWS_BEARER_TOKEN_BEDROCK \
  --set secrets.envFromSecrets[1].secretName=model-keys \
  --set secrets.envFromSecrets[1].key=bedrock
```

Model settings are in [Runtimes](./runtimes.md). Pods reach model endpoints through the cluster's normal egress.

## Exposing the server

The service is `ClusterIP` on port 80 by default. `admin_api_key` authenticates admin reads, the UI, and approvals, but not `POST /v1/ingress`, so decide who can reach the server before you expose it.

| Option | Values | Notes |
| :--- | :--- | :--- |
| Port-forward | none | `kubectl port-forward -n auto-org svc/auto-org 8080:80` |
| Ingress | `ingress.enabled`, `ingress.className`, `ingress.hosts`, `ingress.tls`, `ingress.annotations` | Works with any controller. Use the controller's own source-range annotation, such as `nginx.ingress.kubernetes.io/whitelist-source-range`, to restrict clients. Server-sent events on `/api/stream` need a proxy read timeout longer than the 15-second heartbeat. |
| LoadBalancer | `service.type=LoadBalancer`, `service.loadBalancerSourceRanges` | The CLI requires `--allowed-cidr` with `--service-type LoadBalancer`. Pass `0.0.0.0/0` to accept every client. |

```bash
aorg deploy kubernetes --ingress-host aorg.example.com --ingress-class nginx --tls-secret aorg-tls
```

`networkPolicy.enabled=true` adds NetworkPolicies that admit HTTP traffic from `networkPolicy.httpFrom` (every source when empty), silo and gateway traffic only between the release's server pods, and database traffic only from the server pods. Enforcement depends on the cluster's network plugin.

**Load balancer idle timeouts and synchronous ingress.** The durable ingress inbox is on by default, and a synchronous `POST /v1/ingress/...` waits until its entry completes unless `[ingress] sync_wait_sec` caps the wait. A request that outlives the ingress controller's or load balancer's idle timeout (ingress-nginx `proxy-read-timeout` is 60 s by default; cloud L7 load balancers are often 60 s too) gets a `504` from the proxy even though the work continues. The chart writes `sync_wait_sec = 25` (`server.ingressSyncWaitSeconds`), so slow requests get `202` with a receipt (`Location: /v1/inbox/{receiptId}`) to poll instead. Keep it below the shortest timeout in front of the pods; `0` waits until completion. The same applies to `--mode api` (`/v1/orgs/{orgId}/inbox/{receiptId}`) and `--cluster orleans`. See [Durable ingress inbox](./server.md#durable-ingress-inbox-ingress-inbox).

## Deploy with the CLI

`aorg deploy kubernetes` runs Helm 3.15 or later and kubectl on your machine against the current kubeconfig context.

```bash
aorg deploy kubernetes --dry-run
aorg deploy kubernetes examples/learning-curve/02-human-gate.aorg
aorg deploy kubernetes --context prod --namespace orders --release orders --orleans-provider postgres --postgres external --values prod.yaml
aorg deploy kubernetes --replicas 3
aorg undeploy kubernetes
```

| Option | Default | What it does |
| :--- | :--- | :--- |
| `--release` | `auto-org` | Helm release name, up to 39 characters. The chart derives the names of its other resources from it |
| `-n`, `--namespace` | `auto-org` | Namespace. Created and labeled when it does not exist |
| `--context`, `--kubeconfig` | current context | Cluster connection |
| `--image` | `ghcr.io/danielgerlag/aorg-server:latest` | Server image: `repository`, `repository:tag`, or either with `@sha256:<digest>` to pin it. A digest sets `image.digest` |
| `--replicas` | 1, or 2 for a new Orleans release | `replicaCount` |
| `--state-store` | `file`, or `memory` with Orleans | `state.store` |
| `--orleans-provider` | `none` | `postgres` or `redis` sets `cluster.mode=orleans` |
| `--postgres`, `--redis` | `bundled` when needed | `external` uses `postgresql.external.*` or `redis.external.*` from `--values` or `--set` |
| `--server-mode` | `appliance` | `api` for the control plane |
| `--model-provider`, `--model-id`, `--foundry-endpoint`, `--azure-tenant-id`, `--azure-client-id`, `--azure-client-secret` | | Foundry settings. The Foundry values also come from `FOUNDRY_ENDPOINT`, `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`, and `AZURE_CLIENT_SECRET` |
| `--vertex-api-key`, `--bedrock-api-key` | | A [Vertex AI](./vertex.md#api-keys) or [Amazon Bedrock](./bedrock.md#api-keys) API key, stored in the chart Secret as `VERTEX_API_KEY` or `AWS_BEARER_TOKEN_BEDROCK`. Passed in a private values file, never read from your environment, and printed as `***`. Pass them on every deploy that should keep them, or use `secrets.envFromSecrets` |
| `--service-type`, `--allowed-cidr` | `ClusterIP` | Service type and LoadBalancer source ranges |
| `--ingress-host`, `--ingress-class`, `--tls-secret` | | Ingress |
| `--values`, `--set` | | Any chart value. Repeatable |
| `--chart` | embedded | A chart directory to install instead of the embedded copy |
| `--helm`, `--kubectl` | on `PATH` | Tool paths |
| `--timeout` | `10m` | How long Helm waits for the rollout |
| `--no-verify` | | Skip the checks after the rollout |
| `--dry-run` | | `helm upgrade --install --dry-run` with Secrets hidden. Server-side when the namespace exists |
| `--destroy`, `--keep-volumes` | | Uninstall. `--keep-volumes` keeps the persistent volume claims, the bundled PostgreSQL password Secret, and the namespace |

The CLI prints the values it sets, with secret values as `***`, then runs `helm upgrade --install --wait`. Values are applied in this order, so later ones win: install defaults (only for a new release, such as the bundled database), your `--values` files, the flags, then `--set`. On an upgrade Helm keeps the values of the last deploy (`--reset-then-reuse-values`), so `aorg deploy kubernetes --replicas 3` changes only the replica count. The client secret reaches Helm in a private temporary values file, never on the command line.

A `.aorg` argument is verified with `aorg build` and deployed as a `.orgir.json` bundle with `AORG_PROOF_POLICY=dev`. A deploy without a path runs the Level 01 sample. A change to the org, the bindings, or the Secret rolls the pods.

After the rollout the CLI opens a port-forward to the service and checks that `GET /healthz` returns 200, that `GET /openapi.json` (an admin route in every server mode) returns 401 without the admin API key and 200 with it, and, for Orleans, that `GET /ring` lists every replica. When `server.adminPort.enabled=true`, the admin routes are served only on the admin port, so the CLI forwards that port as well and runs those checks there. It ends with how to reach the app and the `kubectl` command that prints the admin API key. The key itself is never printed.

`aorg undeploy kubernetes` (or `--destroy`) runs `helm uninstall --wait`, deletes the release's persistent volume claims (the server state, and the bundled PostgreSQL and Redis data), and deletes the namespace when `aorg deploy kubernetes` created it and no other release is in it. A namespace the CLI did not create is left in place. `--dry-run` lists what would be removed.

With `--keep-volumes`, the claims and the `<release>-db-auth` Secret stay, so installing the same release name in the same namespace again finds the data and the password PostgreSQL expects. Without `--keep-volumes`, the command deletes the claims and that Secret. Delete them yourself with `kubectl delete pvc,secret -n <namespace> -l app.kubernetes.io/instance=<release>` when you no longer need the data.

## Images

`image.repository` and `image.tag` select the server image. Set `image.digest` to `sha256:<64 hex characters>` to pin the exact image: the pod then runs `repository@digest` (or `repository:tag@digest` when `image.tag` is also set, in which case the tag is informational). `--image ghcr.io/danielgerlag/aorg-server@sha256:...` sets it from the CLI. A pinned image defaults to `imagePullPolicy: IfNotPresent`.

## Probes and resources

| Setting | Default |
| :--- | :--- |
| Startup probe | `GET /healthz` every 3 s, up to 3 minutes |
| Readiness probe | `GET /healthz` every 5 s |
| Liveness probe | `GET /healthz` every 20 s, 3 failures |
| Resources | requests 100m CPU and 256 MiB, limit 1 GiB memory |
| Security | non-root UID 1654, read-only root file system with an `emptyDir` at `/tmp`, all capabilities dropped, `RuntimeDefault` seccomp, no service account token |

`/healthz` returns `mode`, `cluster`, `org`, `podIp`, and `podName`. Override any of these with `startupProbe`, `readinessProbe`, `livenessProbe`, `resources`, `podSecurityContext`, and `securityContext`. `extraEnv`, `extraVolumes`, `extraVolumeMounts`, `nodeSelector`, `tolerations`, `affinity`, `podAnnotations`, and `podLabels` pass through to the pod.

## Plain manifests

Render the chart once to get manifests for `kubectl apply` or a GitOps repository:

```bash
helm template auto-org infra/kubernetes/helm/auto-org --namespace auto-org \
  --values infra/kubernetes/helm/auto-org/ci/orleans-postgres-values.yaml > auto-org.yaml
```

Rendering outside the cluster generates new random secrets on every run. Create the admin key Secret yourself and pass `secrets.existingSecret` so the values stay fixed. The files in `infra/kubernetes/helm/auto-org/ci/` are working examples of each topology.

## Values reference

Resource names are the release name plus `-auto-org` (omitted when the release name already contains it), capped at 48 characters so that every derived name, such as `<name>-headless`, `<name>-generated`, and `<name>-orleans-schema`, stays within the Kubernetes limit of 63.

The full list, with comments, is in `infra/kubernetes/helm/auto-org/values.yaml`. The chart fails to render, with a message, when values contradict each other, such as `state.store=file` with more than one replica, or Orleans on Redis with no Redis.
