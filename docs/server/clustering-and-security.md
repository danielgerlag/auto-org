---
title: Clustering & Security
description: Scale aorg-server horizontally with Rendezvous or Microsoft Orleans clustering, and lock down public/admin ports, HMAC/OIDC auth, and Kubernetes network policies.
---

# Clustering & security

## Clustering modes (`--cluster`)

| Mode | Flag | How it scales |
| :--- | :--- | :--- |
| **Single-node** | `--cluster none` (default) | Local `OrgFabricEngine` with `in_memory`, `json_dir`, or cloud DB stores |
| **Rendezvous cluster** | `--cluster rendezvous` | Kubernetes Headless Service DNS (`CLUSTER_HEADLESS_HOST`) + `OrgClusterRouter` (`POST /internal/deliver`) + Postgres `pg_advisory_lock` + 2-second autonomous stale-outbox reaper |
| **Microsoft Orleans** | `--cluster orleans` | Real Microsoft Orleans 10.4.2 silo mesh (`OrgActorGrain` + `"AutoOrgStore"` Azure Table, PostgreSQL, or Redis persistence/clustering/reminders + `DeclarativeOrleansEffectHost`). Pass `--orleans-localhost` for single-node dev/test |

### Orleans storage providers

Select one backend for membership, grain state, and durable reminders with
`--orleans-provider azure|postgres|redis|memory` or `ORLEANS_PROVIDER`.
For a [storage plugin](/sdk/storage-plugins) with an Orleans ADO.NET driver,
use `--orleans-provider ado:<name>` and `ORLEANS_STORAGE_CONN`.
Set `ORLEANS_STORAGE_CONN` to that provider's connection string.
Azure also supports `ORLEANS_TABLE_URI` with `DefaultAzureCredential`.

Silos listen on port 11111 for silo-to-silo traffic and 30000 for the gateway. Change them with
`--orleans-silo-port` and `--orleans-gateway-port` (or `ORLEANS_SILO_PORT` and `ORLEANS_GATEWAY_PORT`).
Every silo in a cluster must use the same ports.

```bash
ORLEANS_STORAGE_CONN='Host=localhost;Port=5432;Database=orleans;Username=aorg;Password=...' \
  aorg-server --bundle org.orgir.json --cluster orleans --orleans-provider postgres

ORLEANS_STORAGE_CONN='localhost:6379,password=...,ssl=false' \
  aorg-server --bundle org.orgir.json --cluster orleans --orleans-provider redis
```

For PostgreSQL, create a database and apply these upstream scripts **once, in order**,
from the [Orleans v10.4.2 release](https://github.com/dotnet/orleans/tree/v10.4.2/src/AdoNet):
`Shared/PostgreSQL-Main.sql`, `Orleans.Clustering.AdoNet/PostgreSQL-Clustering.sql`,
`Orleans.Persistence.AdoNet/PostgreSQL-Persistence.sql`, and
`Orleans.Reminders.AdoNet/PostgreSQL-Reminders.sql`.
The server does not create or migrate these schemas automatically.
Keep the schema/migrations aligned with the server's Orleans package version.

Redis requires no schema initialization. For durable use, enable persistence
(for example AOF), configure backups/HA and `maxmemory-policy noeviction`,
and use authenticated TLS connections in production. Redis durability depends on
the Redis deployment's persistence and replication settings.

Existing deployments are unchanged: without an explicit provider, Azure credentials
select Azure Tables; with neither connection setting, the server uses local,
in-memory storage and reminders. `memory` and `--orleans-localhost` are non-durable
development modes. Combining `--orleans-localhost` with an explicit durable provider,
or selecting a durable provider without its required connection settings, fails at startup.
All silos must use the same provider, database, and org identity. Changing providers
does not migrate existing state or reminders.

Actor state follows `--orleans-provider`, not `[actors]`. Grains apply `[tunables]`, `[shadow]` and `[telemetry] replay_log` like the other modes.
Each silo writes the replay and divergence logs of the turns that ran on it, so collect the files from all silos.

#### `[delivery]` on Orleans

Limits count per silo.

| Setting | On grains |
| :--- | :--- |
| `max_hops` | Same as in the other modes |
| `internal_concurrency` | How many outbox effects the silo delivers at once, for the first time. Default 64. An emit to an agent holds its place until the agent's turn ends |
| `retry_concurrency` | The same for effects that were tried before, counted separately. Default 32 |
| `retry_backoff_ms` | The wait before an actor's outbox tries again after a busy receiver. Default `[100, 5000]` |
| `failure_backoff_sec`, `failure_window_hours`, `failure_max_attempts` | Same as in the other modes. See [Failed deliveries](/persistence#failed-deliveries) |
| `[delivery.targets.<Target>] max_concurrency` | How many turns of that actor, over all its keys, or of that agent run at once. |
| `receiver_wait_ms` | How long an emit waits for a receiver at its `max_concurrency`. The sender then tries again later, which doesn't count as a failed attempt. Default 5000 for actors and no limit for agents. Keep it below the Orleans response timeout. Refused at startup when no target has a `max_concurrency` |
| `max_waiters_per_key` | Refused at startup |

`receiver_wait_ms` and `max_waiters_per_key` depend on a queue that the runtime can't see. A message for a busy grain waits in the queue that Orleans keeps for that grain. It can't be
counted there, and it can't be taken back. That is why `receiver_wait_ms` doesn't cover a receiver that is only busy with another message for the same key.

A grain delivers its outbox in order. All of it waits for a busy receiver. A failed effect holds back the rest of its turn. If the turn contains a tool call, [later tool turns on the same key wait even after dead-lettering](/persistence#tool-delivery-order).

#### Proof policy

Grains also apply `--proof-policy` and the trusted keys, to every bundle they migrate to and to the one they stored earlier.
Before you raise the policy or remove a key, read [A grain whose stored bundle is refused](/sdk/dotnet-hosting#a-grain-whose-stored-bundle-is-refused).

Run `bash scripts/verify_orleans.sh` to provision disposable PostgreSQL and Redis,
initialize the pinned PostgreSQL schemas, and exercise two-silo HTTP routing,
state recovery and deduplication after full cluster restart, and automatic durable
reminder delivery. Requires Docker (or a compatible CLI), curl, and the .NET 10 SDK.

> **Outbox delivery leases:** A committed turn's pending outbox batch is delivered by one replica at a time. The deliverer leases the batch (`autoorg_outbox_claims` with the postgres actor backend; an ETag-conditional claim item/entity beside the actor record with the `cosmos` and `azure_table` backends; process-local for `in_memory` and `json_dir`), renews the lease every 10 seconds while agent runs or approval waits are in flight, and re-reads the batch before flushing so an acknowledged batch is never replayed. The stale-outbox reaper only redelivers a batch whose lease has expired (30 seconds after its holder stopped renewing). Agent `emit_*` envelope ids derive from the inbound envelope id and the emission ordinal, so a redelivered agent activation's messages are deduplicated by the receiving actors.

> **Role tasks in multi-node clusters:** Use `--role-tasks deferred` (or `webhook`) when running multiple replicas. In-process `interactive` mode holds an awaiting HTTP call in one pod's memory. `deferred` commits the actor (so fields such as `pending_amount` stay set) and records the task in the role-task inbox. `GET /v1/role-tasks/pending` lists those tasks, including `resolving` and `claimedResponse` when a response is in progress. Retry a claimed response with the same canonical response payload; a different payload returns 409. The server replays stale claimed responses after one minute, using the same deterministic response envelope id, so interrupted delivery and cleanup can recover from the inbox. `POST /v1/role-tasks/{taskId}/respond` submits the typed `task` response inside the process, which rendezvous still routes to the owner. The caller presents a role-task HMAC signature (`signatureHex` with `role_task_hmac_secret`), a verified JWT for the task's role, or `admin_api_key` when neither a signing secret nor a JWT issuer is configured. With none of those set, `respond` is accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`. Any listener on `0.0.0.0`, `::`, or another address returns 401 and leaves the task parked. The check uses the configured bind address, on the public port and the admin port, in appliance mode and in `--mode api`. A deferred task id is a pure function of the parked task, and of `admin_api_key` or `role_task_hmac_secret` when one of those is set, so replicas that share the secret compute the same id and a retried response submits the same deterministic response envelope. Declared `task` response types are rejected on `/v1/ingress`. With `[actors] backend = "postgres"` the inbox is the shared `autoorg_pending_role_tasks` table, so any replica can list and respond. `json_dir` keeps a `pending-role-tasks.json` file beside the actor state. A storage plugin can also supply shared tasks through `DeferredTasks`. Distributed turn providers must support that capability for deferred mode. Other actor backends keep the inbox in the process.

Deferred tasks keep their stored `expiresAt` on redelivery and restart. A null deadline means the task has no time limit. When a live reload adds or changes a role's SLA, the server persists deadlines for that role's untimed tasks before reporting success. Deadlines are measured from the original `requestedAt`. Existing deadlines do not move.

This also applies when a bindings change replaces the running mount but retains the task store. Assignments and escalations from older writers use the updated SLA. PostgreSQL coordinates these writes across replicas with a per-scope advisory lock and stores the latest change per role in `autoorg_role_sla_changes`. JSON store coordination is process-local.

### Kubernetes 3-node Appliance Deployment (Rendezvous or Orleans)

```yaml
apiVersion: v1
kind: Service
metadata:
  name: myorg-headless
spec:
  clusterIP: None
  publishNotReadyAddresses: false
  selector:
    app: myorg
  ports:
    - port: 8080
      targetPort: 8080
---
apiVersion: v1
kind: Service
metadata:
  name: myorg-lb
spec:
  type: LoadBalancer
  selector:
    app: myorg
  ports:
    - port: 80
      targetPort: 8080
---
apiVersion: apps/v1
kind: Deployment
metadata:
  name: myorg
spec:
  replicas: 3
  selector:
    matchLabels:
      app: myorg
  template:
    metadata:
      labels:
        app: myorg
    spec:
      terminationGracePeriodSeconds: 30
      topologySpreadConstraints:
        - maxSkew: 1
          topologyKey: kubernetes.io/hostname
          whenUnsatisfiable: ScheduleAnyway
          labelSelector:
            matchLabels:
              app: myorg
      containers:
        - name: aorg-server
          image: myacr.azurecr.io/aorg-server:latest
          ports:
            - containerPort: 8080
            - containerPort: 11111   # Orleans silo-to-silo (when AORG_CLUSTER=orleans)
            - containerPort: 30000   # Orleans gateway (when AORG_CLUSTER=orleans)
          env:
            - name: AORG_HOST
              value: 0.0.0.0
            - name: AORG_BUNDLE
              value: /app/org.orgir.json
            - name: AORG_BINDINGS
              value: /app/aorg.prod.toml
            - name: AORG_CLUSTER
              value: rendezvous      # or "orleans" (add ORLEANS_STORAGE_CONN or ORLEANS_TABLE_URI)
            - name: AORG_CLUSTER_SECRET    # required by rendezvous on a non-loopback bind
              valueFrom: { secretKeyRef: { name: myorg-secrets, key: AORG_CLUSTER_SECRET } }
            - name: AORG_ROLE_TASKS
              value: deferred
            - name: CLUSTER_HEADLESS_HOST
              value: myorg-headless.default.svc.cluster.local
            - name: POD_IP
              valueFrom: { fieldRef: { fieldPath: status.podIP } }
            - name: POD_NAME
              valueFrom: { fieldRef: { fieldPath: metadata.name } }
            - name: AORG_SSE_HEARTBEAT_SEC
              value: "15"
            - name: POSTGRES_CONN
              valueFrom: { secretKeyRef: { name: myorg-secrets, key: POSTGRES_CONN } }
          readinessProbe:
            httpGet: { path: /healthz, port: 8080 }
            initialDelaySeconds: 3
            periodSeconds: 3
          # Chiseled image: no shell or curl. Probe from inside the container with the server binary.
          livenessProbe:
            exec:
              command: ["dotnet", "aorg-server.dll", "--healthcheck", "--port", "8080"]
            initialDelaySeconds: 15
            periodSeconds: 20
            timeoutSeconds: 5
```

See [Deploying to Azure](/deploy-azure) for AKS setup, Entra ID RBAC, and `ClusterMembershipOptions`, [Deploying to AWS](/deploy-aws) for ECS Fargate, RDS PostgreSQL, and the single-EC2 quick start, [Deploying to Google Cloud](/deploy-gcp) for Cloud Run, Cloud SQL, and an Orleans silo mesh on Compute Engine, and [Deploying to Kubernetes](/deploy-kubernetes) for the Helm chart and `aorg deploy kubernetes` on any cluster.

---

## Securing network endpoints in production

`aorg-server` supports defense-in-depth across four layers: port isolation, cryptographic ingress signing, Bearer/OIDC authentication, and Kubernetes network policies.

### Endpoint security matrix

| Endpoint group | Port (when `--admin-port` set) | Auth enforced by `aorg-server` |
| :--- | :--- | :--- |
| `GET /healthz` | Public (`:8080`) & Admin (`:8081`) | None (K8s readiness/liveness probe; returns non-PII org/hash metadata only) |
| `POST /v1/ingress/{target}/{msgType}` | Public (`:8080`) | Timestamped `X-AutoOrg-Signature` HMAC-SHA256 (`ingress_hmac_secret`) over method, path, sender, correlation id, idempotency key, timestamp, and body, with `ingress_max_skew_sec` (default 300s) against replay (see [Ingress request signing](/server/http-api#ingress-request-signing)) + 1 MiB body limit (`413`) + internal principal/`__timer__`/`__reminder__`/`task` anti-spoofing (`403`) |
| `POST /mcp` | Public (`:8080`) | Only when `[mcp_server]` is configured. `Authorization: Bearer` `[mcp_server] token` and/or a verified JWT with `jwt_role` (the admin key and ingress HMAC are not accepted; open only on a loopback bind with no ingress/read auth configured) + `Origin` allow-list + 1 MiB body limit. Calls run the same anti-spoofing, ACL and inbox path as ingress with a fixed, configured sender per tool ([Inbound MCP Server](/server/mcp)) |
| `POST /v1/role-tasks/{id}/respond` | Public (`:8080`) and Admin | `signatureHex` HMAC when `role_task_hmac_secret` is set. Otherwise a verified OIDC/JWT (`roles` claim, or `preferred_username`/`upn`/`email` matching `role_principal.<Role>`) when an issuer or `jwt_hmac_secret` is set. When neither is set, `admin_api_key` (`Authorization: Bearer`, `X-AutoOrg-Api-Key`, or the `aorg_admin_session` cookie). With none of those configured, accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`. A bind of `0.0.0.0`, `::`, or any other address returns 401 naming `admin_api_key`, `role_task_hmac_secret`, an OIDC/JWT issuer, or a localhost bind. The same handler serves both ports |
| `POST /v1/role-tasks/callback` | Public (`:8080`) and Admin | Role-task HMAC signature over the response body. Used by `--role-tasks webhook` |
| `POST /internal/deliver` | Admin (`:8081`) only | Mounted only with `--cluster rendezvous`; constant-time `X-AutoOrg-Cluster-Secret` (`--cluster-secret` / `AORG_CLUSTER_SECRET`, decoupled from `ingress_hmac_secret`). The server refuses to start rendezvous mode without the secret unless it is bound to loopback. Peers that hold the secret are trusted to forward envelopes from any sender, including actor-to-actor messages and `task` responses |
| `GET /v1/inbox/{receiptId}`, `GET /v1/orgs/{orgId}/inbox/{receiptId}` | Public (`:8080`) and Admin; only `GET` and only `rcpt_…` ids are public | The receipt id is the capability. With `ingress_hmac_secret`, also a signed GET (empty body) or the read credential. In API mode the receipt is found only through its own org's route |
| `GET /v1/inbox`, `GET /v1/inbox/stats`, `POST /v1/inbox/{id}/requeue`, `POST /v1/inbox/{id}/cancel`, `DELETE /v1/inbox/{id}`, and the same under `/v1/orgs/{orgId}/inbox` | Admin (`:8081`) only | Admin credential (`admin_api_key` or a JWT with `admin_role`); with neither configured, loopback binds only |
| `GET /openapi.json`, `GET /docs`, `GET /v1/orgs/{orgId}/openapi.json`, `GET /v1/orgs/{orgId}/docs`, `GET /v1/state*`, `GET /v1/memories/*`, `GET /v1/flights`, `GET /v1/role-tasks/pending`, `GET /ring`, `GET /ui`, `/ui/login`, `/api/bootstrap`, `/api/stream` | Admin (`:8081`) when `--admin-port` is set; otherwise the public port (401, not 404) | `admin_api_key` (`Authorization: Bearer <key>`, `X-AutoOrg-Api-Key`, or the cookie from `POST /ui/login`) **or** verified OIDC/JWT Bearer token |
| `POST /api/role-tasks/{taskId}/resolve` | Admin (`:8081`) when `--admin-port` is set; otherwise the public port | Visualizer response for in-process `interactive` tasks. Requires the admin write credential below, then the same credential rule as `respond`. Deferred inbox tasks are completed with `POST /v1/role-tasks/{id}/respond` |
| `POST /v1/memories/{name}/curate`, `/api/dispatch`, `/api/memory/{name}/curate`, `/api/role-tasks/mode` | Admin (`:8081`) only | Admin write credential: `admin_api_key` (`Authorization: Bearer`, `X-AutoOrg-Api-Key`, or the `aorg_admin_session` cookie) **or** a verified JWT whose `roles`/`role` claim contains `admin_role` (default `aorg-admin`). The ingress HMAC is not accepted. With no admin key and no JWT issuer, writes are accepted only when every listener is bound to loopback. `/api/dispatch` applies the same anti-spoofing as ingress (`403` for internal roles/actors/agents, `__timer__`/`__reminder__`, and `task` responses) |

All visualizer `POST /api/*` endpoints also require `Content-Type: application/json` (`415` otherwise) and refuse cross-origin browser requests (`403` when `Origin` does not match the request host or `X-Forwarded-Host`, or `Sec-Fetch-Site` is not `same-origin`/`none`). This blocks cross-site form and no-preflight `fetch` requests against the default local UI.

### Split public and internal/admin ports (`--admin-port`)

Pass `--admin-port 8081` (or `AORG_ADMIN_PORT=8081`) in production so Kestrel listens on two ports:
- **`:8080` (public data plane):** accepts only `/healthz`, `/mcp` (when `[mcp_server]` is configured; see [Inbound MCP Server](/server/mcp)), `/v1/ingress/{target}/{msgType}`, `/ingress/{target}/{msgType}`, `GET /v1/inbox/rcpt_…` and `GET /v1/orgs/{orgId}/inbox/rcpt_…` (receipt reads), `/v1/role-tasks/{id}/respond`, `/v1/role-tasks/callback`, and the `/v1/orgs/{orgId}/` forms of ingress, respond, and callback. Every other path returns `404 Not Found` on `:8080` **only when `--admin-port` is set**. The check is deny-by-default and runs on the normalized path (case-insensitive, empty `//` segments and a trailing `/` ignored), so `/v1/flights/` or `//ring` are refused like `/v1/flights` and `/ring`. Without `--admin-port`, those routes stay on `:8080` and return 401 until the caller sends the admin key. A browser `Accept: text/html` request to `/` or `/ui` is redirected to `/ui/login`. `POST /ui/login` checks the admin API key and sets `aorg_admin_session`, an HttpOnly, SameSite=Lax cookie for 12 hours. The cookie is not marked Secure, because the Launch Stack ALB is HTTP. Clients that do not send `text/html` still receive 401 JSON. `GET /v1/state` is the actors of the replica that handled the request when the process is not in a cluster.
- **`:8081` (private admin/cluster plane):** serves peer-to-peer Rendezvous forwarding (`OrgClusterRouter` automatically targets `AdminPort` when set), state/memory inspection, curation, and the optional Visualizer UI. Point your external LoadBalancer/Ingress only at `:8080`, and point your headless peer Service (`myorg-headless`) at `:8081`.

### Kubernetes `NetworkPolicy` and TLS termination

Terminate TLS at your Ingress controller, Azure Application Gateway, or Azure API Management in front of `:8080`, and lock down internal peer ports (`8081`, Orleans `11111`/`30000`) to same-deployment pods:

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: myorg-cluster-isolation
spec:
  podSelector:
    matchLabels:
      app: myorg
  policyTypes: [Ingress]
  ingress:
    # Public data-plane port from your ingress controller / gateway namespace only
    - from:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: ingress-nginx
      ports:
        - protocol: TCP
          port: 8080
    # Internal Rendezvous (/internal/deliver) and Orleans silo ports from peer pods only
    - from:
        - podSelector:
            matchLabels:
              app: myorg
      ports:
        - protocol: TCP
          port: 8081
        - protocol: TCP
          port: 11111
        - protocol: TCP
          port: 30000
```
