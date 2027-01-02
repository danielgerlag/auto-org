---
title: Multi-Org Control Plane (--mode api)
description: Host, deploy, diff, upgrade, pause, resume, and retire multiple .aorg organizations on one horizontally scaled aorg-server control plane.
---

# Multi-org control-plane mode (`--mode api`)

Run one shared horizontally scalable `aorg-server` deployment that dynamically hosts and upgrades multiple `.aorg` organizations over REST and UI:

```bash
# Local file-backed multi-org control plane with live dashboard
aorg-server --mode api \
  --registry-dir ./org-registry \
  --bindings aorg.server.toml \
  --port 8080 --admin-port 8081 --ui

# Production clustered multi-org control plane backed by PostgreSQL + Rendezvous
aorg-server --mode api \
  --registry-postgres "$POSTGRES_CONN" \
  --bindings aorg.prod.toml \
  --cluster rendezvous \
  --cluster-secret "$AORG_CLUSTER_SECRET" \
  --host 0.0.0.0 \
  --port 8080 --admin-port 8081 --ui
```

A [storage plugin](/sdk/storage-plugins) that declares `SharedRegistry` can
supply the registry through the host actor binding or an explicit pair of
`--registry-provider` and `--registry-connection` options.

## Control-plane & data-plane endpoints

| Endpoint | Plane (with `--admin-port`) | Description |
| :--- | :--- | :--- |
| `GET /openapi.json` / `GET /docs` | Admin (`:8081`) | Control-plane OpenAPI 3.1.0 JSON and interactive API docs |
| `GET /v1/orgs/{orgId}/openapi.json` / `/docs` | Admin (`:8081`) | Per-org spec-aware OpenAPI 3.1.0 JSON (typed `.aorg` `msg` schemas) and interactive docs |
| `GET /v1/orgs` | Admin (`:8081`) | List all registered orgs (`orgId`, `status`, `generation`, `orgName`, `orgVersion`, hashes) |
| `GET /v1/orgs/{orgId}` | Admin (`:8081`) | Get a single org's current metadata and full deployment history |
| `POST /v1/orgs/{orgId}/deploy` | Admin (`:8081`) | Compile+verify `.aorg` (`{ "aorgSource": "...", "bindingsToml": "..." }`) or seal `.orgir.json` (`{ "bundleJson": "..." }`) and mount with `{orgId}::` isolation. `bindingsToml` cannot set host credentials (`admin_api_key`, `admin_role`, `oidc_*`, `jwt_*`); those return `422` |
| `POST /v1/orgs/{orgId}/diff` | Admin (`:8081`) | Classify a candidate `.aorg` / bundle against the active version (`NO_SEMANTIC_CHANGE`, `HOT_SWAP_SAFE`, `MIGRATION_SAFE`, `REDEPLOY_REQUIRED`) |
| `POST /v1/orgs/{orgId}/upgrade` | Admin (`:8081`) | Zero-downtime live upgrade (`policy: "migrate_in_place"` or `"drain_in_flight"`), bumping `generation` and notifying peers (`409` on incompatible contract) |
| `POST /v1/orgs/{orgId}/pause` / `resume` | Admin (`:8081`) | Pause (`503` on ingress, or `202` buffering with the inbox and `accept_while_paused`) or resume an org across the cluster |
| `DELETE /v1/orgs/{orgId}` | Admin (`:8081`) | Unmount and remove an org from the registry. Open inbox entries end `dead(org_deleted)` and the scope is purged. For [conservation deployments](/verification/unbounded-proofs#cross-actor-conservation), HTTP 202 with `inboxPurgePending: true` means the record was removed but inbox cleanup still needs to finish. |
| `POST /v1/orgs/{orgId}/ingress/{target}/{msgType}` | Public (`:8080`) | Per-org external ingress with version fencing, 1 MiB body limit (`413`), anti-spoofing (`403`), and `{orgId}::` Rendezvous forwarding |
| `GET /v1/orgs/{orgId}/inbox/{receiptId}` | Public (`:8080`) and Admin | Per-org inbox receipt (unless `[ingress] inbox = "off"`) |
| `GET /v1/orgs/{orgId}/inbox`, `/inbox/stats`, `POST .../inbox/{envelopeId}/requeue\|cancel`, `DELETE .../inbox/{envelopeId}` | Admin (`:8081`) | Per-org inbox administration |
| `POST /internal/orgs/{orgId}/deliver` | Admin (`:8081`) | Internal Rendezvous peer forwarding per org (`X-AutoOrg-Cluster-Secret`) |
| `GET /v1/orgs/{orgId}/state` / `/state/{actor}/{key}` | Admin (`:8081`) | Inspect namespaced actor state for a single org |
| `GET /v1/orgs/{orgId}/memories/{storeName}` & `POST .../curate` | Admin (`:8081`) | Inspect and curate quarantined memory entries for an org |
| `GET /v1/orgs/{orgId}/flights` | Admin (`:8081`) | Per-org flight log |
| `GET /v1/role-tasks/pending` / `GET /v1/orgs/{orgId}/role-tasks/pending` | Admin (`:8081`) | Cross-org aggregated or single-org Role Task Inbox |
| `POST /v1/orgs/{orgId}/role-tasks/{id}/respond` | Public (`:8080`) and Admin | Same credential rule as appliance `respond`, including the localhost-only exception when no role task credential is configured. An unsigned response is checked against the host `[server]` credentials only; a deployment's own `admin_api_key` or JWT settings never authorize it. A deployment's `role_task_hmac_secret` still verifies signed responses for that org |
| `POST /v1/orgs/{orgId}/role-tasks/callback` | Public (`:8080`) and Admin | Webhook callback for one org. Requires a valid `autoorg.role_task.v1` HMAC signature. `respond` takes the same signed decision |
| `GET /ui` / `GET /api/orgs/{orgId}/topology` | Admin (`:8081`) | Multi-org control-plane dashboard and live per-org topology/state JSON |

Control-plane mutations (`deploy`, `upgrade`, `pause`, `resume`, `DELETE`, and memory `curate`) require `admin_api_key` (`Authorization: Bearer` or `X-AutoOrg-Api-Key`) or a verified JWT whose role claims contain `admin_role` (default `aorg-admin`). A JWT without that role and the ingress HMAC are refused. With no admin key and no JWT issuer configured, mutations are accepted only when every listener is bound to `127.0.0.1`, `::1`, or `localhost`.

## Deploy & upgrade an org via REST

```bash
# Deploy a .aorg spec as tenant "acme-support"
curl -sS -X POST http://127.0.0.1:8081/v1/orgs/acme-support/deploy \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ADMIN_API_KEY" \
  -d "$(jq -Rs '{ aorgSource: . }' examples/learning-curve/01-hello-actor.aorg)"

# Fetch its dynamically generated, message-typed OpenAPI 3.1.0 spec
curl -sS http://127.0.0.1:8081/v1/orgs/acme-support/openapi.json \
  -H "Authorization: Bearer $ADMIN_API_KEY" | jq '.paths | keys'
```

## Convergence & tenant isolation

- **Strict tenant isolation (`NamespacedActorStateStore`).** Every org's actor rows, `json_dir` folders, `pg_advisory_lock` keys, and Rendezvous consistent-hash keys are prefixed with `{orgId}::`, so identical actor names and entity IDs across tenants never collide.
- **Zero-downtime cluster convergence (`specs/tla/MultiOrgControlPlane.tla`).** `PostgresOrgRegistryStore` persists bundles in `autoorg_orgs` and broadcasts changes via PostgreSQL `LISTEN/NOTIFY` (`autoorg_registry_events`), paired with a 5-second background poll reconciliation loop and pre-turn `generation` fencing (`EnsureOrgFreshAsync`) so dropped notifications never leave a replica on a stale bundle. The model also covers the inbox: no queued entry is claimed while its org is paused or deleted or against a stale generation, a paused backlog is never lost and drains in order on resume, and a deleted org's inbox is purged. Each deployment has an incarnation (`OrgDeploymentRecord.Incarnation`, assigned at first deploy, kept across upgrades, pause, and resume, new after delete and redeploy; records from before it existed keep the bare org id), and each mounted org's inbox is scoped to it: a redeploy always starts with an empty inbox, whenever the old incarnation's purge runs, and a purge on one replica can never touch an incarnation another replica deployed since. A deleted incarnation's mount is disposed first (its dispatcher stops and in-flight work is awaited), then its inbox is purged; a failed purge is retried by the 5-second reconciliation loop until it succeeds (the retry list is per replica and does not survive a restart).
- **Distributed budget & thread serialization.** `PostgresDistributedBudgetLedger` (`autoorg_budget_ledger` + `autoorg_budget_reservations` `SELECT ... FOR UPDATE`) enforces cross-pod cost ceilings with conservative lease expiry (`specs/tla/DistributedBudget.tla`), and `IAgentThreadStore.AcquireDistributedLockAsync` acquires a Postgres `pg_advisory_lock` (`autoorg:thread:<agent>:<key>`) before mutating shared `[thread_field]` history (`specs/tla/ThreadAndQuarantine.tla`).

See also [Durable ingress inbox in API mode](/server/http-api#durable-ingress-inbox-ingress-inbox) for per-org inbox scoping, generation fencing, pause/delete semantics, and `/healthz` aggregation.
