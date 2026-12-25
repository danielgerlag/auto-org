---
title: Deploying Custom SDK Apps
description: Production checklist for deploying custom .NET (MAF) and Python (LangGraph) applications that embed the AutoOrg runtime.
---

# Deploying Custom SDK Apps

If you embed the AutoOrg runtime directly inside a custom `.NET` ([.NET SDK (MAF)](/maf-guide)) or `Python` ([Python SDK (LangGraph)](/langgraph-guide)) service instead of hosting `aorg-server`, your application is responsible for packaging the verified bundle, configuring durable storage, handling async human approvals, and wiring multi-replica networking.

## 1. Ship a sealed `.orgir.json` bundle

Verify and seal your `.aorg` spec in CI rather than parsing raw `.aorg` at production boot:

```sh
aorg build path/to/org.aorg -o dist/org.orgir.json --sign-key "$SIGNING_KEY_PEM"
```

Ship `dist/org.orgir.json` and an environment-specific `bindings/aorg.prod.toml` with your container image. Keep `.aorg` identical across `dev`, `staging`, and `prod`, and load with `ProofPolicy.StrictFormal` (or `ProofPolicy.STRICT_FORMAL` in Python) plus your trusted public key so tampered or unverified bundles are rejected on startup.

## 2. Replace local storage backends

Local defaults (`in_memory`, `json_dir`, `json_kv`) only work inside a single process. In `bindings/aorg.prod.toml`, point every stateful store at a shared durable backend:

```toml
[actors]
backend = "postgres"
connection_string = "${POSTGRES_URL}"

[threads]
backend = "postgres"
connection_string = "${POSTGRES_URL}"

# Python LangGraph only: persist native interrupt() state across restarts and replicas
[checkpointer]
backend = "postgres"
connection_string = "${POSTGRES_URL}"
```

Keep secrets out of `.aorg` and `aorg.prod.toml` by using `${ENV_VAR}` expansion backed by your platform secret store, Managed Identity (Azure), IAM task role (AWS), or Workload Identity (GCP). See [Memory & Bindings](/memory) and [Persistence & Recovery](/persistence) for all supported backends.

## 3. Make human approvals asynchronous

Never hold an HTTP request open waiting for a human approver in production:

- **.NET (MAF):** Record parked role tasks in a durable store (such as PostgreSQL) and inject the signed `task` response when it arrives from your UI, Slack/Teams bot, or webhook.
- **Python (LangGraph):** Pass `role_task_handler=None` with a PostgreSQL `[checkpointer]`. `submit_external()` returns `__interrupt__` immediately; resume later with `engine.resume_role_task(correlation_id, response)`.

Always authenticate the approving user (OIDC/JWT role claim or signed webhook HMAC) and verify they hold the gate's `RoleName` before resuming the actor.

## 4. Forward `IdempotencyKey` on irreversible tools

For every `irreversible` tool, the runtime commits actor state first and flushes the call from the post-commit durable outbox with a deterministic `IdempotencyKey` (`ctx.IdempotencyKey` in .NET, `ctx["idempotency_key"]` in Python). Delivery is at least once. Forward that key to your payment, email, or external API, which must deduplicate retries.

## 5. Multi-replica clustering and network gotchas

Do not scale past 1 replica against `json_dir`, Azure Table Storage, or Cosmos DB without clustering, or actor state will diverge. For multi-replica services, choose one of two clustering modes:

### Option A: Rendezvous routing (`OrgClusterRouter`, .NET and Python)

- **Requirements:** Every pod needs its own routable IP (`POD_IP`), peer discovery via a **headless DNS service** (`clusterIP: None` in Kubernetes, AWS Cloud Map, or a static peer list), a shared PostgreSQL actor store, and a 2-second background stale-outbox reaper to finish `pending_outbox` items left behind if a peer pod is `SIGKILL`ed.
- **Expose `POST /internal/deliver`:** Authenticate it with a shared `X-AutoOrg-Cluster-Secret` (`AORG_CLUSTER_SECRET`).
- **Network gotchas:**
  - **Direct pod-to-pod IP routing is required:** Serverless hosts without direct peer IP addressing (such as Azure Container Apps or Cloud Run) cannot run Rendezvous. Use Kubernetes (AKS, EKS, GKE), ECS on a VPC, or VMs.
  - **No load balancer on `/internal/deliver`:** Peer forwarding must dial the owner pod's IP directly, never a round-robin service VIP.
  - **Isolate `/internal/deliver`:** Put it on a separate internal port behind a `NetworkPolicy` or Security Group, never on public ingress. Anyone holding the cluster secret can deliver internal actor messages and role-task responses.
  - **Direct PostgreSQL connection only:** Do not put a transaction-mode connection pooler (such as PgBouncer in transaction mode or RDS Proxy) in front of Postgres, because actor locks use session-level `pg_advisory_lock` and notifications use `LISTEN/NOTIFY`.

### Option B: Microsoft Orleans (`AutoOrg.Runtime.Orleans`, .NET)

- **Requirements:** Configure a shared membership, grain storage, and reminders store (PostgreSQL, Redis with AOF + `noeviction`, or Azure Table Storage). Silos discover each other through the membership table (no headless DNS needed).
- **Network gotchas:**
  - **Open TCP `11111` (silo-to-silo) and `30000` (gateway) between pods only:** Allow peer-to-peer traffic in VPC Security Groups or `NetworkPolicy`, and block both ports from the public internet.
  - **No NAT mismatch on `POD_IP`:** Each silo must advertise the exact IP that peers can reach over TCP `11111`.
  - **Use a `StatefulSet` with a `PodDisruptionBudget`:** Roll one silo at a time to avoid membership churn during deploys.

## 6. Optional: attach Mission Control UI

Custom SDK apps can serve the same Mission Control SPA (`/mission`) as `aorg-server`:

- **.NET (MAF):** Reference `AutoOrg.Visualizer` and use `AutoOrgVisualizerHost.BuildApp` or `MapVisualizerEndpoints` + `MissionHost.Map` ([.NET SDK Mission Control setup](/sdk/dotnet-hosting#_3-attach-mission-control-ui)).
- **Python (LangGraph):** Start `AutoOrgVisualizerServer(engine, host="127.0.0.1", port=5179, allow_anonymous_loopback=True)` for local use, or pass `authorize_read`/`authorize_write` ([Python SDK Mission Control setup](/sdk/python-hosting#_4-attach-mission-control-ui)).

Bind standalone visualizer listeners to loopback (`127.0.0.1`), or place `/mission` and `/api/*` behind HTTPS and administrator authentication (`AuthorizeRead` / `AuthorizeWrite` in .NET, `authorize_read` / `authorize_write` in Python). Without callbacks, both visualizers deny every request unless anonymous loopback access is explicitly enabled for local development.

## Related Docs

- [.NET SDK (MAF)](/maf-guide)
- [Python SDK (LangGraph)](/langgraph-guide)
- [Persistence & Recovery](/persistence)
- [No-Code Server Reference (`aorg-server`)](/server)
