---
title: Verified Workflows as MCP Tools ([mcp_server])
description: Expose verified external ingress routes of an AutoOrg appliance as typed MCP tools over stateless Streamable HTTP at POST /mcp.
---

# Verified workflows as MCP tools (`[mcp_server]`)

::: tip Building organizations from an AI app?
This page exposes the workflows of an organization you already run. To let an AI app create and run organizations on your computer, see [Use aorg from your AI app](/ai-apps).
:::

`aorg-server` can expose chosen workflows of the org to existing agents (GitHub Copilot, Claude, VS Code, another AutoOrg org) as typed MCP tools. It is the inbound counterpart of [`aorg mcp import` and `backend = "mcp"` tools](/tool-libraries), which let an org *call* MCP servers; nothing about those changes.

Each tool is one external route that a `verify` block already declares as an `input` (`input Employee: ExpenseClaim -> ExpenseGateActor`). A tool call is a normal ingress request: it runs the spoof guard, the target check, route ACL preflight, durable inbox admission (dedup, lanes, retries), the actor's contracts, `ensures`, budgets and role tasks exactly as `POST /v1/ingress/{target}/{msgType}` does. The client never chooses the sender, the target, the envelope id or the correlation id, and it gets no access to raw `.aorg` tools, other messages or role-task responses. Irreversible tools still run only in the originating actor's post-commit outbox.

## Configure

```toml
[mcp_server]
token = "${AORG_MCP_TOKEN}"      # Bearer credential for MCP clients (>= 16 chars, not reused from [server])
# jwt_role = "aorg-mcp"          # or/also: accept a verified JWT with this role and a nonempty sub claim
# allowed_origins = ["http://localhost:6274"]   # browser Origins allowed to call /mcp (default: none)
wait_sec = 20                    # how long a call waits before answering with a receipt (0-300, default 20)
# enabled = false                # keep the config but turn the endpoint off

[mcp_server.tools.submit_expense_claim]   # MCP tool name: 1-64 of A-Z a-z 0-9 _ -
target = "ExpenseGateActor"
message = "ExpenseClaim"
sender = "Employee"                       # fixed identity of every call through this tool
title = "Submit expense claim"            # optional
description = "Submit an employee expense claim."   # optional
# destructive = false                     # MCP destructiveHint (default true)
```

Startup fails, and nothing is served, when:

- a tool's `sender: message -> target` is not an `input` of a `verify` block with at least one checked property, is refused by the ACL, names an internal role/actor/agent as sender, targets `External`, or uses a `File` message (use multipart HTTP ingress for files);
- `[ingress] inbox = "off"` (MCP needs receipts and dedup);
- `--proof-policy unsafe`, a `--bundle` without strict-formal admission, or `--role-tasks auto` is configured. Use a verified `--spec` for local development and keep human responses separate from the client;
- neither `token` nor `jwt_role` is set and the server requires ingress signatures or read credentials, or any listener is not loopback;
- `token` reuses a server or cluster credential, or `jwt_role` is set without a JWT issuer.

A `--watch` reload that removes a route also removes its tool. `[mcp_server]` is supported by the appliance (`--cluster none`, `rendezvous` and `orleans`); `--mode api` rejects it for now.

## Protocol

`POST /mcp` speaks MCP over stateless Streamable HTTP (protocol versions `2025-06-18`, `2025-03-26`, `2024-11-05`): `initialize`, `ping`, `tools/list` and `tools/call`, one JSON-RPC request per POST, answered with `application/json`. Notifications get `202`. There are no sessions and no server-to-client stream, so `GET`/`DELETE /mcp` return `405`. `/mcp` is on the public data plane (`:8080`) when `--admin-port` is set.

| Situation | Answer |
| :--- | :--- |
| Missing or wrong credential (the admin key is not accepted) | HTTP `401`, `WWW-Authenticate: Bearer` |
| `Origin` header not in `allowed_origins` | HTTP `403` |
| Unsupported `MCP-Protocol-Version`, batch, malformed JSON-RPC | HTTP `400` |
| Body over 1 MiB / not `application/json` | HTTP `413` / `415` |
| Unknown tool, non-object `arguments` | JSON-RPC `-32602` |
| Unknown method | JSON-RPC `-32601` |
| Arguments that do not match the message schema | Tool result, `isError: true`, `code: "invalid_arguments"` |

`tools/list` returns every configured tool with the message's JSON Schema as `inputSchema` (the same schema as `Msg_<Name>` in `/openapi.json`, plus an optional `idempotency_key`), and the built-in `autoorg_workflow_status` tool.

Every tool result carries `structuredContent` (and the same JSON as text):

| `status` | Meaning |
| :--- | :--- |
| `completed` | The entry finished and `outputs` lists every `emit … -> External` message of this call's own cascade (`outputs_complete: true`). Other requests that reuse its correlation id never appear |
| `awaiting_role_task` | The turn committed and the workflow is parked on a role task; `pending_role_tasks` lists `role`, `task`, `requested_at`, `expires_at`. Only that role can answer, through the usual role-task endpoints |
| `pending` | Admitted but not finished within `wait_sec` |
| `incomplete` | The entry finished but not all of its outputs could be confirmed (see `outputsComplete` under [Durable ingress inbox](/server/http-api#durable-ingress-inbox-ingress-inbox)); `outputs` may be partial and `outputs_complete` is `false` |
| `unknown` | The entry finished, but its outputs or pending role tasks could not be read right now (`code: "status_unavailable"`); call `autoorg_workflow_status` again |
| `failed` | Ended `failed`/`dead`/`cancelled` (ACL, contract, `ensures`, budget, internal error); `isError: true` with `code` and `error` |
| `rejected` | Refused before admission (`lane_full`, `scope_full`, `idempotency_conflict`, `invalid_payload`, …); `isError: true`, `retry_after_sec` when the inbox gave one |

Admitted calls also return `receipt_id` and `correlation_id`; `pending` and `awaiting_role_task` add a `next` hint. Call `autoorg_workflow_status` with `{ "receipt_id": "...", "wait_sec": 10 }` to follow the workflow until it completes; it reports outputs emitted after the role task completes too, because a deferred role task keeps the root envelope id of the request that parked it (also across SLA escalation, stalled-response recovery and Orleans), so the resumed cascade is still attributed to this call. Pending role tasks are likewise only the ones this call's cascade parked. The status tool only knows receipts that were admitted through `/mcp` by the same caller (the same token, the same JWT subject, or the loopback client when there are no credentials) and a tool that still exposes the route. This provenance is recorded durably with the inbox entry at admission, so envelope ids are irrelevant: an HTTP ingress request that picks an `mcp_…` envelope id stays HTTP work, and any other receipt reads as `unknown_receipt`. If an idempotency key maps to an envelope that plain HTTP ingress already admitted, the call is refused with `idempotency_conflict` rather than adopting that work.

Retries: send the same `idempotency_key` argument (or, if omitted, an `Idempotency-Key` header) with the same arguments to get the same receipt during inbox retention. Object member order does not matter. Keys must be nonblank strings of at most 200 characters and are scoped to the tool and authenticated caller. Without a key every call is a new envelope.

## End-to-end example

`examples/learning-curve/aorg.mcp.toml` exposes Level 02's verified expense route:

```bash
aorg-server --spec examples/learning-curve/02-human-gate.aorg \
  --bindings examples/learning-curve/aorg.mcp.toml --mock-tools

curl -sS http://127.0.0.1:8080/mcp -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"submit_expense_claim","arguments":{"claim_id":"C-9","amount_usd":300}}}'
# -> result.structuredContent: { "status": "awaiting_role_task", "receipt_id": "rcpt_…",
#      "pending_role_tasks": [{ "role": "FinanceLead", "task": "ApproveExpense", … }], "outputs": [], "next": "Call autoorg_workflow_status …" }

# FinanceLead responds through the role-task inbox (UI, signed respond, or JWT), never through MCP:
curl -sS http://127.0.0.1:8080/v1/role-tasks/pending
curl -sS -X POST http://127.0.0.1:8080/v1/role-tasks/<taskId>/respond -H 'Content-Type: application/json' \
  -d '{"response":{"approved":true},"principal":"cfo@corp"}'

curl -sS http://127.0.0.1:8080/mcp -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"autoorg_workflow_status","arguments":{"receipt_id":"rcpt_…"}}}'
# -> { "status": "completed", "outputs": [{ "sender": "ExpenseGateActor", "msgType": "ExpensePaid", "payload": { "claim_id": "C-9", "amount_usd": 300 } }] }
```

A claim of $50 or less answers `completed` with the `ExpensePaid` output in the same call.

## Client setup

VS Code / GitHub Copilot (`.vscode/mcp.json`):

```json
{
  "inputs": [{ "id": "aorg-token", "type": "promptString", "description": "aorg-server MCP token", "password": true }],
  "servers": {
    "expenses": {
      "type": "http",
      "url": "https://expenses.example.com/mcp",
      "headers": { "Authorization": "Bearer ${input:aorg-token}" }
    }
  }
}
```

Claude Code: `claude mcp add --transport http expenses https://expenses.example.com/mcp --header "Authorization: Bearer $AORG_MCP_TOKEN"`.

Another AutoOrg org: declare the binding, then let `aorg mcp import` generate the `.aorg` tool declaration from `tools/list` (see [CLI](/cli)):

```toml
[tools.Expenses]
backend = "mcp"
transport = "http"
url = "https://expenses.example.com/mcp"
header.Authorization = "Bearer ${AORG_MCP_TOKEN}"
```

```bash
aorg mcp import --bindings aorg.prod.toml --tool Expenses -o expenses.aorg
```

Because the exposed tools carry `destructiveHint`, they are imported as an irreversible tool, so the calling org only invokes them from its post-commit outbox. Its effect idempotency key travels as `Idempotency-Key`, so a retried call is applied once.

The binding's `url` must be the final address, because [redirects are errors](/server/bindings#redirects-are-errors).

Put TLS in front of `/mcp` as for ingress (see [Securing network endpoints in production](/server/clustering-and-security#securing-network-endpoints-in-production)). Leave `allowed_origins` empty unless a browser-based client needs it.
