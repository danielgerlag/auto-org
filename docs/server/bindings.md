---
title: Declarative Bindings & WebAssembly Externs
description: Bind storage, HTTP/MCP/CLI tools, HTTP and sandboxed WebAssembly externs, ingress security, webhook egress, and role-task rules in aorg.toml for aorg-server.
---

# Declarative bindings & WebAssembly `extern`s

Bind tools, `extern`s, storage, ingress security, webhook egress, and human role-task rules entirely in `aorg.<env>.toml` without writing C# or Python host code (see [Tool Libraries & MCP Import](/tool-libraries) for pre-generated starter libraries and `aorg mcp import`). Model and judge providers live in the same file: `[foundry]`, `[bedrock]`, `[openrouter]`, or `[vertex]` plus `provider` on each tier. A Bedrock-only appliance needs the task role described in [Amazon Bedrock](/bedrock) and does not need `FOUNDRY_ENDPOINT`.

## Declarative TOML bindings (`aorg.<env>.toml`)

```toml
[actors]
backend = "postgres"
# Prefer separate fields when the password may contain ';' or '='.
# NpgsqlConnectionStringBuilder quotes them. A full connection_string still works.
host = "${PG_HOST}"
port = 5432
database = "${PG_DATABASE}"
username = "${PG_USER}"
password = "${PG_PASSWORD}"
# password_file = "/var/run/secrets/db/password"   # re-read for new connections
# password_refresh_sec = 60
ssl_mode = "Require"
trust_server_certificate = true
# connection_string = "${POSTGRES_CONN}"          # alternative: one Npgsql/libpq string or URI

[memories.OrderLog]
backend = "postgres_log"
host = "${PG_HOST}"
database = "${PG_DATABASE}"
username = "${PG_USER}"
password = "${PG_PASSWORD}"

# Declarative HTTP tool (also supports backend = "mcp" and backend = "cli")
# Sends POST JSON { tool, op, correlationId, caller, idempotencyKey, args }
# with Idempotency-Key and X-AutoOrg-Correlation-Id headers
[tools.PayoutApi]
backend = "http"
url = "https://payments.internal/v1"
header.Authorization = "Bearer ${PAYMENTS_TOKEN}"
# Optional per-op path mapping (defaults to POST {url}/{opName}):
# map.pay = "/payouts/execute"

# Declarative Streamable HTTP MCP tool (supports custom auth headers, Mcp-Session-Id, and op->tool mapping)
# [tools.GitHubMcp]
# backend = "mcp"
# transport = "http"
# url = "https://mcp.internal/github"
# header.Authorization = "Bearer ${MCP_TOKEN}"
# map.open_pr = "create_pull_request"

# Declarative HTTP extern (returns JSON {"result": <scalar>}; .aorg ensures rollback still enforced!)
[externs.calc_discount]
backend = "http"
url = "https://pricing.internal/externs/calc_discount"
timeout_sec = 10

[server]
# 1. Data-plane ingress HMAC. Every signed request needs X-AutoOrg-Timestamp and the
#    canonical signature described in "Ingress request signing" (/server/http-api#ingress-request-signing).
ingress_hmac_secret = "${INGRESS_HMAC_SECRET}"
ingress_max_skew_sec = 300             # replay window for X-AutoOrg-Timestamp

# 2. Signed webhook egress
egress_webhook_url = "https://webhooks.internal/autoorg-events"
egress_hmac_secret = "${EGRESS_HMAC_SECRET}"

# 3. Read/admin endpoint auth (Bearer API key and/or Microsoft Entra ID OIDC JWT)
#    Any verified JWT can read. Admin writes (deploy/upgrade/pause/resume/delete, memory
#    curation, visualizer writes) need admin_api_key or a JWT whose roles include admin_role.
admin_api_key = "${ADMIN_API_KEY}"
admin_role = "aorg-admin"              # default
oidc_authority = "https://login.microsoftonline.com/${AZURE_TENANT_ID}/v2.0"
oidc_audience = "api://${AUTOORG_APP_ID}"
# Or for self-hosted HS256 JWTs:
# jwt_hmac_secret = "${JWT_HMAC_SECRET}"
# jwt_issuer = "https://idp.internal"
# jwt_audience = "api://aorg-server"

# 4. Role task responses
#    role_task_hmac_secret verifies signatureHex on respond and on the webhook callback.
#    oidc_authority / jwt_hmac_secret verifies a bearer token for the task's role.
#    When none of those is set, respond is open only if every listener is bound to localhost.
role_task_mode = "deferred"            # "interactive" | "auto" | "deferred" | "webhook"
role_task_hmac_secret = "${ROLE_TASK_HMAC_SECRET}"
role_principal.FinanceLead = "*@finance.corp"

# 5. Cluster timeouts (optional; each must be > 0)
cluster_forward_timeout_sec = 15       # rendezvous peer forward HTTP timeout (default 15; API mode reads the host --bindings)
# orleans_response_timeout_sec = 30    # Orleans grain call ResponseTimeout; unset keeps the Orleans default

# Ingress admission control (optional; integers >= 0, 0 = unbounded, the default). See /server/http-api#ingress-admission-control-ingress-429.
[ingress]
max_inflight = 0                       # public ingress requests executing at once, per org per process (inbox = "off" only)
max_waiters_per_key = 0                # ingress requests queued behind one busy actor key or threaded agent thread (inbox = "off" only)
# Durable inbox (on by default). See /server/http-api#durable-ingress-inbox-ingress-inbox.
# inbox = "auto"                       # "auto" (default; the store follows [actors]) | "on" | "off" (synchronous path)
# sync_wait_sec = 25                   # behind a load balancer: answer 202 + receipt before its idle timeout
```

See also:
- [HTTP API, Ingress & Durable Inbox](/server/http-api) for `[files]` and full `[ingress]` options.
- [Verified Workflows as MCP Tools](/server/mcp) for `[mcp_server]` inbound gateway bindings.
- [Memory & Bindings](/memory) and [Persistence & Recovery](/persistence) for all store backends.

---

## Sandboxed WebAssembly `extern` (`backend = "wasm"`)

Bind `.aorg` `extern` declarations to deterministic WebAssembly modules executed in-process inside a zero-capability, fuel-limited `Wasmtime` sandbox — no network hop, no filesystem/socket access, and full `.aorg` `ensures` postcondition rollback:

```toml
[externs.calc_discount]
backend = "wasm"
module = "./wasm/discount.wasm"
export = "calc_discount"   # optional; defaults to the extern name
fuel = 50000               # instruction fuel ceiling (aborts infinite loops cleanly)
```

Each invocation runs in a fresh `Wasmtime.Store` with zero WASI/host imports and strict fuel metering. If the WASM export returns a value that violates the `.aorg` `ensures` clause, `OrgStepKernel` rolls back the actor turn and returns `422 ENSURES_VIOLATION` with zero side effects.
