---
title: Declarative Bindings & WebAssembly Externs
description: Bind storage, HTTP/MCP/CLI tools, HTTP and sandboxed WebAssembly externs, ingress security, webhook egress, and role-task rules in aorg.toml for aorg-server.
---

# Declarative bindings & WebAssembly `extern`s

Bind tools, `extern`s, storage, ingress security, webhook egress, and human role-task rules entirely in `aorg.<env>.toml` without writing C# or Python host code (see [Tool Libraries & MCP Import](/tool-libraries) for pre-generated starter libraries and `aorg mcp import`). Model and judge providers live in the same file: `[foundry]`, `[bedrock]`, `[openrouter]`, or `[vertex]` plus `provider` on each tier. A Bedrock-only appliance needs the task role described in [Amazon Bedrock](/bedrock) and does not need `FOUNDRY_ENDPOINT`.

## Declarative TOML bindings (`aorg.<env>.toml`)

`aorg-server --bindings <path>` refuses invalid TOML before starting and exits nonzero; the error includes the file and, for syntax errors, the line and column. Unknown keys in fixed sections (such as `[server]`, `[tools.<name>]` and `[actors]` with a built-in backend) are errors too. Model-provider sections and plugin/backend option bags remain extensible. For example, `[actors] backend = "json_dir"` accepts `path`; `pathh` is an error instead of silently using the default actor directory.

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

### Redirects are errors

Set every `url` to its final address. A redirect could take configured headers, tool arguments and idempotency keys to another server, or turn a `POST` into a `GET`, so these requests never follow one:

- **HTTP tools, HTTP MCP tools and HTTP externs.** The call fails with an error that names the tool or extern and the status code, for example `HTTP tool 'PayoutApi.pay' returned HTTP 307: redirects are not followed`. The redirect's address is left out because it can be a signed URL. Some MCP servers redirect `/mcp` to `/mcp/`; bind the address they redirect to.
- **Egress and role task webhooks, Rendezvous peer forwarding, and the ACA, Daytona, E2B and Kubernetes router sandbox APIs.** A redirect is handled like any other failed request.

An irreversible tool call that is redirected stays in the outbox and is retried with the same idempotency key, up to `failure_max_attempts`. Then its batch is [dead-lettered](/persistence#failed-deliveries). Fix the `url` before you requeue it.

In .NET you can pass your own `HttpClient` to `HttpToolAdapter`, `HttpExternDispatcher`, `OrgClusterRouter` and `WebhookEgressDispatcher.PostAsync`. They can't see or change whether that client follows redirects, so create it with `NoRedirectHttp.CreateClient()` or set `AllowAutoRedirect = false` on its handler.

See also:
- [HTTP API, Ingress & Durable Inbox](/server/http-api) for `[files]` and full `[ingress]` options.
- [Verified Workflows as MCP Tools](/server/mcp) for `[mcp_server]` inbound gateway bindings.
- [Memory & Bindings](/memory) and [Persistence & Recovery](/persistence) for all store backends.

---

## Listen to another app (`[events.*]`)

::: info
Only organizations [created from an AI app](/ai-apps) can listen, on a computer or on a [hosted server](/ai-apps-remote). Every other host refuses to start with this section, so it is never ignored.
:::

`[events.<name>]` turns what is new in an MCP server into one of the organization's messages. The server tells about it with an `event`, or aorg reads a `tool` or `resource` on a timer. The table is for the timer. [Below](#when-the-server-tells-by-itself) is what differs for an `event`.

| Setting | Meaning |
| :--- | :--- |
| `url`, `header.<name>` | The MCP server's address, and headers for it. It has to be connected with `connect_tool` first |
| `command`, `args`, `env.<name>` | A program on this computer instead of a `url`. aorg starts it for each check. Not on a hosted server |
| `tool`, `with.<name>` | The tool to call, and its arguments: text, a number, `true`, `false`, a list, or an object such as `{ type = "open" }`, on one line |
| `resource` | The address of a resource to read instead of a `tool`. If the server tells when a resource changes, aorg reads it right then too |
| `every` | How often: `1m` to `7d`. Default `5m` |
| `items` | Path of the list in the result. Not needed when the result is a list or contains only one |
| `id` | Path in an item of what makes it new. Without it, an item is new when anything in it changes |
| `message`, `sender`, `target` | The message to send. It must match an `input` in a `verify` block. `target` is needed only when several parts take it |
| `map.<field>` | Path in an item for each field of the message, such as `author.name` or `tags[0]`. `$item` is the whole item as JSON |
| `ignore.<path>` | Skips items with exactly this value, such as what the organization wrote itself |
| `max_per_hour` | Stops listening when more would be sent, 1 to 1,000. Default `120` |
| `backfill` | `true` also sends what is there at the first check |

For a result that isn't a list, use `$result` and optionally `$previous`. `$result` is the data as JSON when the tool returns any, and its text otherwise:

```toml
[events.status_page]
url = "https://mcp.example.com"
tool = "get_status"
every = "1h"
message = "StatusChanged"
sender = "Source"
map.text = "$result"
map.previous = "$previous"
```

### When the server tells by itself

A server that supports the [MCP Events extension](https://modelcontextprotocol.io/extensions/events/overview) tells about its events as they happen. Name one with `event`, in place of `tool`, `every`, `items` and `id`:

```toml
[events.new_item]
url = "https://mcp.example.com"
event = "item.created"
with.project = "website"
message = "ItemAppeared"
sender = "Source"
map.item_id = "data.item_id"
map.title = "data.title"
```

Paths start from the event, which has `eventId`, `timestamp` and `data`. `$item` is the whole event as JSON. `header.`, `env.`, `with.`, `ignore.`, `target` and `max_per_hour` work as they do for a timer.

aorg keeps a connection open, or asks as often as the server wants if it doesn't offer that. A program on this computer keeps running for as long as the organization listens. After a restart or a lost connection aorg continues where it was. If the server lost some events by then, or keeps no past events at all, `show_org` and the **Connections** page say so.

A mapped field that the event's schema doesn't list is refused only if the schema says that there is nothing else, with `additionalProperties: false`. Otherwise the approval page warns about it. An event without a field that its message requires is skipped, with the reason. If the server stops offering an event, or changes it so that a mapped field is ruled out, listening stops with that reason and starts again when it fits. On a [hosted server](/ai-apps-remote) an event of more than 256 KB is asked for instead of told, and if the server doesn't offer that, listening stops there with that reason. aorg can't receive events that a server only sends to a web address (webhooks). Read a tool or resource on a timer instead.

The extension is in beta and can still change. aorg follows its version of December 2026.

### Details

A text field takes any value: a number becomes its digits, and an object or a list becomes JSON. An item that lacks a required field is skipped with a reason, and the others are still sent.

On a timer, aorg remembers an item until it hasn't been listed for 30 days, or until there are more than 20,000 to remember and it is the oldest that is no longer listed. Changing where it reads, its arguments, `items` or `id` starts over from what is there then. If a result repeats a secret you stored, the organization gets `[secret]` instead. aorg saves its place only after the message is stored, so a crash can't lose one, and a repeated check can't send one twice. It reads one result per check and doesn't follow further pages. If a result shares nothing with the one before, `show_org` says that some items may have been missed: check more often, or narrow the list with `with.<name>`.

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
