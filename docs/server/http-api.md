---
title: HTTP API, Ingress & Durable Inbox
description: Spec-aware OpenAPI 3.1 endpoints, canonical HMAC ingress signing, multipart file attachments, admission control, durable ingress inbox with receipts, and role-task response examples for aorg-server.
---

# HTTP API, ingress & durable inbox

Every `aorg-server` instance serves a live, **spec-aware OpenAPI 3.1.0** document at **`GET /openapi.json`** and an interactive API reference at **`GET /docs`** (admin-port only when `--admin-port` is configured; gated by `admin_api_key` or OIDC JWT when read auth is enabled). In addition to the platform endpoints below, `/openapi.json` dynamically generates typed JSON Schemas (`Msg_<Name>`, `IngressEnvelope_<Name>`) and typed `POST /v1/ingress/{Target}/{MsgType}` routes for every `msg` declared in the active `.aorg` spec, updating automatically after `--watch` hot-reloads.

## Endpoints

| Endpoint | Description |
| :--- | :--- |
| `GET /openapi.json` | Spec-aware OpenAPI 3.1.0 JSON (platform endpoints + typed schemas for every `.aorg` `msg`) |
| `POST /v1/verify` | Verify `aorgSource`. Excessive nesting returns HTTP 400 with `ok: false`, `stage: "parse"` and an error message. |
| `GET /docs` | Interactive API reference UI backed by `/openapi.json` (includes offline fallback renderer) |
| `GET /healthz` | Health, active org name/version, `contractSha256`, `lawSha256`, cluster mode, pod identity, and `ingress: { inflight, maxInflight, maxWaitersPerKey, inbox: { enabled, depth, oldestAgeSec, dead, handedOff, dispatcherRunning, dispatching, cascading } }` (the inbox fields only when it is on) |
| `GET /ring` | Live Rendezvous or Orleans silo membership ring |
| `POST /v1/ingress/{target}/{msgType}` (alias: `/ingress/{target}/{msgType}`) | Submit an external message envelope (`correlationId`, `sender`, `envelopeId`, `payload`). Accepts `X-Sender`, `X-Correlation-Id`, and `X-Idempotency-Key`/`Idempotency-Key` header fallbacks. Enforces 1 MiB body cap (`413`), `X-AutoOrg-Signature` HMAC (`401`), anti-spoofing (`403`), target must be a declared actor or agent and not `External` (`404`), `[ingress]` admission control (`429`), and contract/ACL/`ensures` (`422`) |
| `POST /internal/deliver` | Internal Rendezvous peer forwarding endpoint (mounted only when `--cluster rendezvous`; authenticated via `X-AutoOrg-Cluster-Secret`). `--cluster rendezvous` refuses to start without `--cluster-secret` / `AORG_CLUSTER_SECRET` unless the server is bound to `127.0.0.1`, `::1`, or `localhost` |
| `GET /v1/state` / `GET /v1/state/{actor}/{key}` | Inspect persisted actor state (loads fresh state on distributed stores or Orleans grains). Orleans per-actor responses include `pendingOutbox` and `deadOutbox` metadata. See [Failed deliveries on Orleans](#failed-deliveries-on-orleans). |
| `POST /v1/state/{actor}/{key}/outbox/...` | Orleans only (admin credential). Operations on the failed deliveries of one actor. See [Failed deliveries on Orleans](#failed-deliveries-on-orleans) |
| `GET /v1/outbox/retrying`, `GET /v1/outbox/dead` and their operations | Failed outbox deliveries of all actors, except on Orleans (admin credential). See [Failed outbox deliveries](#failed-outbox-deliveries) |
| `GET /v1/memories/{storeName}` | Inspect canonical and quarantined staged entries |
| `POST /v1/memories/{storeName}/curate` | Promote or discard quarantined staged entries (`{ "action": "promote" \| "discard", "index": 0 }`). Requires the admin credential (see the [Endpoint security matrix](/server/clustering-and-security#endpoint-security-matrix)) |
| `GET /v1/role-tasks/pending` | Page through parked `interactive`, `webhook`, or `deferred` role tasks (including typed `schema`, `contextArgs`, and SLA metadata). The single-org and aggregate endpoints accept `limit` (default 100, range 1–500) and `offset` (default 0) and return both plus `total` and `pending`. The aggregate groups tasks by org ID. Refresh from offset zero after changing the inbox. |
| `POST /v1/role-tasks/{taskId}/respond` | Submit a typed `response` object for a parked role task. Requires `signatureHex` (`autoorg.role_task.v1`) when `role_task_hmac_secret` is set, a verified JWT for the role when an OIDC issuer or `jwt_hmac_secret` is set, or `admin_api_key` when neither is set. With none of those configured, the call is accepted only when every listener is bound to localhost; otherwise it returns 401. |
| `POST /v1/role-tasks/callback` | Webhook role task callback. Requires a valid `autoorg.role_task.v1` HMAC signature in the body. The signed name is `principal` or `principalId`, here and on `respond` |
| `GET /v1/flights` | Flight log of recent turns, tool calls, and decisions |
| `GET /v1/inbox/{receiptId}` | Inbox receipt (unless `[ingress] inbox = "off"`). See [Durable ingress inbox](#durable-ingress-inbox-ingress-inbox) |
| `GET /v1/inbox`, `GET /v1/inbox/stats`, `POST /v1/inbox/{envelopeId}/requeue`, `POST /v1/inbox/{envelopeId}/cancel`, `DELETE /v1/inbox/{envelopeId}` | Inbox administration (admin credential, admin port) |
| `POST /mcp` | MCP (Streamable HTTP) service for the verified routes listed in `[mcp_server]` (only when configured). See [Verified workflows as MCP tools](/server/mcp) |
| `GET /ui` | Embedded live SVG Visualizer UI (when `--ui` is enabled) |

---

## Failed outbox deliveries

A [failed delivery](/persistence#failed-deliveries) is repeated by itself for up to 23 hours, and then needs a person. These endpoints need the admin credential. Orleans has [its own](#failed-deliveries-on-orleans). A Python `OrgHttpIngressServer` serves the same routes without the `/v1` prefix.

| Route | Effect |
| :--- | :--- |
| `GET /v1/outbox/retrying` | Batches that failed and will be tried again |
| `POST /v1/outbox/retrying/{batchId}/retry` | Try it now, within about 2 seconds, and start the waits again from the shortest |
| `POST /v1/outbox/retrying/{batchId}/stop` | Stop trying. The batch becomes dead |
| `GET /v1/outbox/dead` | Batches that need a person |
| `POST /v1/outbox/dead/{batchId}/requeue` | Try it again. `409` with `code: "confirmation_required"` when the receiver may have forgotten the idempotency key. Check whether the call took effect, then add `?confirm=true` |
| `POST /v1/outbox/dead/{batchId}/confirm-call` | The call it stopped at took effect after all. It counts as done and isn't made again, and the rest of the batch is delivered. `409` with `code: "no_failed_call"` when the batch stopped at something other than a tool call, or the call was never sent, for example because its budget refused it |
| `DELETE /v1/outbox/dead/{batchId}` | Discard what it stopped at and everything after that in the batch, such as the messages that report the result. Later tool calls of the same actor instance can then go on |

While an attempt is running, `retry` and `stop` answer `409` with `code: "delivering"`, because it can still succeed.

To act only on what you saw, add `?version=` with the `version` from the list to any of these operations. If another effect of the batch is failing by then, or it was given up or sent again, the answer is `409` with `code: "changed"`.

Both lists contain `actorName`, `key`, `batchId`, `version`, `correlationId`, `effect` (what failed, such as `Bank.transfer`), `attempts`, `lastError`, `firstFailedAtUtc`, `nextAttemptAtUtc`, `givesUpAtUtc` and `needsConfirmation`. A failure that doesn't look temporary can end the attempts before `givesUpAtUtc`.

### Failed deliveries on Orleans

Each grain keeps its own outbox, so you need the actor and its key. `GET /v1/state/{actor}/{key}` lists the items in `pendingOutbox` and `deadOutbox`. An item that failed has `attempts`, `lastError` and `firstFailedAtUtc`. One that will be tried again also has `nextAttemptAtUtc` and `givesUpAtUtc`.

| Endpoint | Description |
| :--- | :--- |
| `POST /v1/state/{actor}/{key}/outbox/retrying/{itemId}/retry` | Try it now, and start the waits again from the shortest |
| `POST /v1/state/{actor}/{key}/outbox/retrying/{itemId}/stop` | Stop trying. The item and the rest of its turn become dead |
| `POST /v1/state/{actor}/{key}/outbox/dead/{itemId}/release` | Allow later tool turns to overtake the failed turn without retrying it. Use the `heldToolItemId` returned by the state endpoint. The items remain dead and a future requeue joins the tail. Returns 409 for a known item that does not hold the queue and 404 for an unknown item. |
| `POST /v1/state/{actor}/{key}/outbox/dead/{itemId}/requeue` | Queue it again, with the rest of its turn. A held turn resumes before later tool turns. `itemId` is any dead item of that turn. When one of them has `needsConfirmation`, first check that the call didn't take effect. Then add `?confirm=true` |

Each answers `200` with the number of changed `items`, `404` for an unknown item, or `409` with the same `code` as the routes above.

## Ingress responses

Every host (appliance, Orleans and API mode) runs the same ingress steps and answers with the same bodies. These differences are intentional:

- **API mode:** once the org is found and accepts ingress, responses carry its `orgId`, including refusals (`400`, `401`, `403`, unknown target `404`, `413`, `415`). Successful responses add `generation`.
- **Orleans with `[ingress] inbox = "off"`:** the `200` body adds `outcome`. For an actor target it has no `externalOutputs`, because the grain delivers its outbox on its own turn.
- **Orleans, stopped actor:** an actor whose stored bundle doesn't meet the proof policy answers `409` with `code: "bundle_rejected"` until it is migrated. With the inbox on, the entry is retried and then dead-lettered (`500`); requeue it after the migration. See [A grain whose stored bundle is refused](/sdk/dotnet-hosting#a-grain-whose-stored-bundle-is-refused).

On `200`, `202`, `500` and `503` responses to a request that was admitted, `X-AutoOrg-Ingress-Pod` names the pod that took it.

Malformed or duplicate JSON, a non-object `payload`, non-string envelope fields (`sender`, `correlationId`, `envelopeId`), and missing or invalid declared message fields return `400` with `code: "invalid_payload"` before routing or durable admission. Missing fields are errors unless declared optional (`?` or `Option<T>`); explicit `null` is accepted only for optional fields. Multipart ingress merges file parts into `payload` before checking required fields, so required `File`/`List<File>` fields can be supplied as parts and an absent `payload` in the envelope is allowed.

---

## Ingress request signing

When `[server] ingress_hmac_secret` is set, every ingress request (`/v1/ingress/...`, `/ingress/...`, `/v1/orgs/{orgId}/ingress/...`) must carry `X-AutoOrg-Timestamp` and `X-AutoOrg-Signature`. A body-only signature or a request without a timestamp returns 401. The .NET runtime is the reference for this format, and the Python runtime uses the same bytes.

```text
timestamp = Unix epoch seconds, decimal ASCII (X-AutoOrg-Timestamp); |now - timestamp| <= ingress_max_skew_sec (default 300)
LP(f1..fn) = join(";", for each f: "<UTF-8 byte length of f>:<f>")
canonical  = UTF8( LP(METHOD, path, sender, correlationId, idempotencyKey, timestamp) + "\n" ) || rawBody
X-AutoOrg-Signature = "sha256=" + lowercase_hex( HMAC-SHA256( UTF8(ingress_hmac_secret), canonical ) )
```

| Field | Value |
| :--- | :--- |
| `METHOD` | HTTP method in upper case (`POST`) |
| `path` | Request path as received, without scheme, host, or query string (`/v1/ingress/ExpenseActor/ClaimSubmitted`) |
| `sender` | Body `sender`, else the `X-Sender` header, else `External` |
| `correlationId` | Body `correlationId`, else the `X-Correlation-Id` header, else empty |
| `idempotencyKey` | Body `envelopeId`, else `X-Idempotency-Key`, else `Idempotency-Key`, else empty |
| `timestamp` | The exact `X-AutoOrg-Timestamp` header value |
| `rawBody` | The exact request body bytes |

Example: `POST /v1/ingress/Gate/Claim`, sender `Employee`, correlation `corr-1`, idempotency key `idem1`, timestamp `1700000000`, body `{"x":1}` signs the bytes `4:POST;22:/v1/ingress/Gate/Claim;8:Employee;6:corr-1;5:idem1;10:1700000000` + newline + `{"x":1}`. `ingress_require_timestamp` is accepted for compatibility and no longer changes anything, because the timestamp is always required.

**Envelope id of a keyless signed request.** When the request carries no `envelopeId`, `X-Idempotency-Key`, or `Idempotency-Key`, the server derives the envelope id from the signed fields, so a replay inside the skew window is applied once:

```text
envelopeId = "ing_" + first 32 chars of lowercase_hex( SHA-256( UTF8( LP("autoorg.ingress_env.v1", scope, METHOD, path, sender, correlationId, timestamp, lowercase_hex(SHA-256(rawBody))) ) ) )
```

`scope` is the org name in appliance mode and the `orgId` in API mode; `correlationId` is the signed value (empty when the caller sent none, even though the server then mints one). Two deliberate identical requests in the same second therefore count as one; send an idempotency key to tell them apart. Without `ingress_hmac_secret` the server mints a random id. The standalone hosts (`OrgHttpIngressHost`, Python `OrgHttpIngressServer`) apply the same rule with the org name as `scope`.

---

## File attachments (`[files]`, `/v1/files`, `multipart/form-data`)

Messages, role tasks, tools, and extern functions may declare `File`, `File?`/`Option<File>`, and `List<File>` fields. Raw file bytes are stored out-of-band in a configured `IFileStore` / `FileStore` (`[files]`), while envelopes and actor state carry immutable `OrgFile` descriptors (`{ id, sha256, media_type, filename, size_bytes }`):

```toml
[files]
backend = "local"                 # "in_memory" (default) | "local" | "s3" | "gcs" | "azure_blob"
path = "./.aorg-files"
max_bytes = 26214400              # 25 MiB per uploaded file (413 when exceeded)
max_model_bytes = 10485760        # 10 MiB per file inlined to multimodal model turns
ttl_hours = 24
allowed_media_types = ["application/pdf", "image/*", "text/*"]
```

- **Out-of-band upload & download:**
  - `POST /v1/files` (or `/v1/orgs/{orgId}/files` in API mode) accepts either a raw binary stream (`Content-Type` + optional `X-Filename` / `?filename=...`) or `multipart/form-data` and returns `201 Created` with the `OrgFile` descriptor.
  - `GET /v1/files/{fileId}` (or `/v1/orgs/{orgId}/files/{fileId}`) streams bytes back with `Content-Type`, `ETag: "<sha256>"`, and `X-Content-Type-Options: nosniff`.
  - Uploads above `max_bytes` return `413` with `code: "file_too_large"`, including bodies above Kestrel's default 30 MB limit. Raising `max_bytes` above 30 MB also permits larger uploads.
  - An S3 bucket is checked at startup; failures are logged as warnings without preventing the server from starting. S3 failures (including missing buckets, invalid credentials, and denied access) return `503` with `code: "store_unavailable"` on upload and download when detected before the response starts; only a missing file in an available bucket returns `404`. A failure after download headers are sent cannot change the HTTP status.
- **Single-request multipart ingress:** `POST /v1/ingress/{target}/{msgType}` (and `/v1/orgs/{orgId}/ingress/{target}/{msgType}`) also accepts `multipart/form-data` with an `envelope` JSON part (still capped at 1 MiB) plus file parts named after `File` / `List<File>` fields; files are streamed into `[files]` and their descriptors merged into `payload` before delivery.
- **Agent multimodal grounding & creation:** Agents receiving `File`/`List<File>` fields automatically receive native provider blocks (images/PDFs via M.E.AI `DataContent`, Bedrock Converse `image`/`document`, Vertex `inline_data`, OpenAI/Foundry `image_url`/`file`) and inline UTF-8 text for text media types. Agents that emit messages containing `File` fields automatically gain a built-in `create_file(filename, media_type, content)` tool for UTF-8 text outputs, and emitted `File` handles are pinned to the correlation's known files.

---

## Ingress admission control (`[ingress]`, `429`)

An ingress request on the synchronous path (`[ingress] inbox = "off"`) runs its target's turn, and usually the synchronous cascade behind it, before it replies. Two optional `[ingress]` keys bound that work. Both default to `0` (unbounded).

| Key | Scope | When exceeded |
| :--- | :--- | :--- |
| `max_inflight` | Public ingress requests executing at once, per org per process | `429` with `code: "ingress_saturated"`. The engine is not touched |
| `max_waiters_per_key` | Ingress requests already queued behind one busy stateful actor key, or one threaded agent thread | `429` with `code: "key_saturated"` |

- Admission runs after the size, signature, anti-spoofing, and target checks, so those failures keep their `413`/`401`/`403`/`404`.
- The `429` body is `{ "ok": false, "code", "error", "correlationId" }` (plus `orgId` in API mode). `Retry-After` is in seconds: `ceil(ewma)` for `ingress_saturated` and `ceil(waiters × ewma)` for `key_saturated`, where `ewma` is the moving average of recent ingress request durations for that org, clamped to [1, 300]. It is `1` before any request has finished.
- Only the first envelope of a public ingress request counts. Emits, outbox deliveries, timers, reminders, approvals, and `/internal/*` peer hops are never shed. Stateless actors and agents without `[thread_field]` have no per-key lock, so only `max_inflight` applies to them.
- **Rendezvous:** the key cap is enforced on the pod that owns the key. The ingress pod forwards the root with `ingressRoot: true`, and the owner's `429` comes back to the caller as the same `429`.
- **Orleans:** grain mailboxes are not observable, so `--cluster orleans` applies only `max_inflight`.
- **API mode:** set `[ingress]` in the server's `--bindings` file. Each mounted org gets its own counters with those limits; deployed bindings that contain `[ingress]` are rejected. `/healthz` reports `inflight` summed across mounted orgs.
- The standalone hosts apply the same limits from the engine's bindings. `OrgHttpIngressHost` holds the in-flight slot until the submit finishes, even after its `202`.
- With the durable inbox on (the default), these two keys no longer apply to ingress; the inbox's lane and scope depth limits do.

---

## Durable ingress inbox (`[ingress] inbox`)

The inbox is **on by default** (`inbox = "auto"`): every public ingress request is first written to a durable, per-org inbox and then run by a leased dispatcher. The inbox store follows `[actors]`, so it is exactly as durable as actor state: `in_memory`, `json_dir` (under `<path>/_inbox/`), `postgres`, `azure_table`, or `cosmos` ([Persistence & Recovery](/persistence#durable-ingress-inbox-iinboxstore)). Supported hosts: the fabric appliance (`--cluster none` and `rendezvous`), `--mode api` (see "Inbox in API mode" below), `--cluster orleans` (grain-backed, see "Inbox on Orleans" below), the standalone `OrgHttpIngressHost` / Python `OrgHttpIngressServer`, and the visualizer's dispatch (see "Visualizer" below).
- `inbox = "off"` is the escape hatch: requests run on the synchronous path, with the `max_inflight` / `max_waiters_per_key` limits above.
- `inbox = "on"` is like `"auto"` but fails at startup when `[actors]` names a plugin backend that registered no inbox store. With `"auto"` such a backend logs a warning and keeps the synchronous path.

**How an entry flows.**
1. **Admit.** The usual checks run first (size, HMAC, anti-spoofing, target `404`), then route preflight (`422` when the sender may not send that message to that target). The entry is written to a *lane*, the engine's own serialization key: `actor` + key for a stateful actor, `thread` + thread key for a threaded agent, and a lane of its own for stateless actors and other agents. The lane function and its golden vectors are in `tests/fixtures/ingress/lane-vectors.json`.
2. **Dispatch.** Any pod leases the *head* of a lane, never a later entry, so each key runs one entry at a time in admission order while different keys run in parallel. Work runs on a lease-linked token, never the HTTP request, so a client disconnect does not cancel it.
3. **Hand off.** The lane is released at the durable receiver point: a stateful actor's commit (or a duplicate/guard/stash outcome), or, for agents and stateless actors, the end of the local cascade. The committed batch is then delivered on a cascade pool; the stale-batch reaper (always running with the inbox) finishes it after a crash. `lane_release = "completed"` holds the lane until the whole cascade drains.
4. **Retry.** Retryable failures re-queue the head with full-jitter exponential backoff (`retry_backoff_sec`), keeping the lane blocked. After `max_attempts` the entry is dead-lettered: `on_poison = "skip"` lets the lane continue, `"block_lane"` parks it until an admin requeues or deletes the entry. Route, contract, `ensures`, and budget violations fail at once without retry. Redelivery always reuses the envelope id, so a stateful actor returns `duplicate_ignored`; agents are at-least-once under lease takeover.
5. **Shutdown.** The dispatcher stops claiming, lets running entries finish for a few seconds, then releases their leases so another pod can take them immediately.

A later stateful turn can commit while its tool batch waits for an earlier write. A receipt with `outputsComplete = false` can indicate work left for recovery even with `lane_release = "completed"`. A duplicate receipt confirms that the input was seen. Check the pending outbox before treating its external effects as delivered.

**Responses** (`POST /v1/ingress/{target}/{msgType}`, request format unchanged):

| Situation | Status | Body / headers |
| :--- | :--- | :--- |
| Finished within the wait | `200` | Today's body (`ok, correlationId, envelopeId, ingressPod, externalOutputs`) plus `receiptId`, `status`, `outcome` |
| Admitted, not finished (async, or the wait expired) | `202` | `{ ok, accepted, receiptId, status, correlationId, envelopeId, lanePosition }` + `Location: /v1/inbox/{receiptId}` + `Retry-After` |
| Same envelope id, same body | `200`/`202` by status | Same receipt, `X-AutoOrg-Idempotent-Replay: true` |
| Invalid supplied fields (including an unknown or incorrectly capitalized enum member, blank `Id` or out-of-range `Int`) or blank correlation ID | `400` | `code: "invalid_payload"` |
| Same envelope id, different body | `409` | `code: "idempotency_conflict"` |
| Lane full (`max_lane_depth`, exact) | `429` | `code: "lane_full"`, `Retry-After` |
| Inbox full (`max_depth`, soft), store unavailable, shutting down | `503` | `code: "scope_full" \| "inbox_unavailable" \| "store_unavailable" \| "shutting_down"`, `Retry-After` |
| Wait or response read failed after durable admission | `202` | Same `202` receipt body + `Location` + `Retry-After` so callers poll `GET /v1/inbox/{receiptId}` for the real outcome |
| Finished `failed` within the wait | `422` (ACL, contract, `ensures`, budget), `404` (target removed by an upgrade) | `{ ok: false, code: <outcome>, error, receiptId, status, outcome }` |
| Dead-lettered within the wait | `500` (`404` with `code: "org_deleted"` when an API-mode org was deleted) | Same shape, `code: "internal_error"`, `error: "Internal server error."` |

Transient store errors (such as PostgreSQL `53300` connection exhaustion, pool timeouts, or process-local pool saturation) across `/v1/ingress/*`, `/v1/role-tasks/pending`, `/v1/role-tasks/{id}/respond`, and `/v1/state*` map to structured `503` with `code: "store_unavailable"` and `Retry-After` rather than an empty-body `500`. `POST /v1/role-tasks/{id}/respond` also returns `applied: true | false` so callers know whether the response took effect (even if post-apply cleanup of the pending row hits a transient store error).

On Windows, backups, virus scanners and editors can briefly keep a file of the host open, which stops it from being replaced, and from being read if it was opened exclusively. The file stores (`json_dir`, `local`, the org registry) try again for up to one second. If the file is still open, nothing is written. The error names the file, and the .NET server answers `503` with `code: "store_unavailable"`.

Errors from route, contract, `ensures`, budget, and removed targets are returned as is. Internal failures (exceptions behind retries and dead letters) read `"Internal server error."` in responses and receipts, as on the synchronous path; the admin listing keeps the detail.

The wait: `mode = "sync"` with `sync_wait_sec = 0` (the defaults) waits until the entry completes, so existing clients keep getting `200`. A positive `sync_wait_sec` caps the wait; set it below your load balancer's idle timeout to get `202` instead of a gateway timeout (see "Behind a load balancer" below). `mode = "async"` answers `202` right after the durable write. Per request, `Prefer: respond-async` answers at once and `Prefer: wait=N` waits up to `N` seconds (capped at `max_prefer_wait_sec`); the response carries `Preference-Applied`. `Prefer` is not signed: it changes only response timing.

`require_idempotency_key = true` returns `400 idempotency_key_required` when a request has no `envelopeId`/`Idempotency-Key`.

**Receipts.** `GET /v1/inbox/{receiptId}` returns `{ receiptId, status, outcome, correlationId, envelopeId, target, msgType, attempts, admittedAt, handedOffAt, completedAt, lastError, lanePosition, externalOutputs, outputsComplete }`. `Prefer: wait=N` long-polls while the entry is open; open receipts carry `Retry-After`.
- The receipt id (`rcpt_` + 32 hex chars) is the capability. It is 128 bits of `HMAC-SHA256(scope secret, LP("autoorg.inbox_receipt.v1", scope, envelopeId))`, so it is unguessable yet stable: a duplicate submission gets the same receipt. Only its SHA-256 is stored. The scope secret is random and kept by the inbox store.
- With `ingress_hmac_secret` set the GET must also be signed like an ingress request, over `(GET, path, sender, correlationId, idempotencyKey, timestamp)` with an empty body, or carry the read credential (`admin_api_key` or a JWT). Unknown or expired receipts return `404`.
- `externalOutputs` come from a durable output log fed by the awaited `DeliverExternalOutput` hook, so they are complete across rendezvous pods. Each output is tagged with the inbox entry whose cascade emitted it (the root envelope id flows through the local cascade and across rendezvous hops as `inboxRootEnvelopeId`), and a receipt or synchronous `200` returns only its own entry's outputs: another client reusing the same `correlationId` never sees them. `outputsComplete` is `false` when the entry finished without this delivery finishing its cascade: a sweep completed it after a crash (entries in `handed_off` longer than `max(5 min, 10 × lease_sec)` whose cascade worker stopped renewing its lease), a batch was delivered by another deliverer, a redelivered root's first delivery still had batches pending, or the correlation has outputs that no entry can claim (delivered by the stale-batch reaper without an inbox root).

**Admin endpoints** (admin credential; admin port only): `GET /v1/inbox?status=&cursor=&limit=`, `GET /v1/inbox/stats` (depth, oldest age, dead and handed-off counts, deepest lanes, live lane count, dispatcher state), `POST /v1/inbox/{envelopeId}/requeue` (dead only; a lane-blocking head retries in place, others re-join the lane tail), `POST /v1/inbox/{envelopeId}/cancel` (queued only), `DELETE /v1/inbox/{envelopeId}` (terminal only; unblocks a `block_lane` lane).

**Configuration** (all optional; validated at startup):

```toml
[ingress]
inbox = "auto"                   # "auto" (default) | "on" | "off"
mode = "sync"                    # "sync" | "async"
sync_wait_sec = 0                # 0 = wait until completed; behind a load balancer, set it below the idle timeout
max_prefer_wait_sec = 60
lane_release = "handoff"         # "handoff" | "completed"
max_lane_depth = 1000            # exact, per lane -> 429
max_depth = 100000               # per org, soft (Postgres/Table/Cosmos: cached count) -> 503
dispatch_concurrency = 16        # lane heads in flight per pod
cascade_concurrency = 64         # post-handoff cascades per pod; claiming pauses while full
lease_sec = 30                   # renewed every lease_sec / 3
max_attempts = 8
retry_backoff_sec = [1, 300]     # [min, max], exponential with full jitter
on_poison = "skip"               # "skip" | "block_lane"
dedup_retention_hours = 24       # terminal entries keep deduping for this long
dead_retention_hours = 168
require_idempotency_key = false
accept_while_paused = false      # API mode: true buffers a paused org's requests (202) until it resumes

[ingress.targets.SomeTarget]     # optional per-target override
max_concurrency = 4              # claims skip this target while 4 of its entries run on this pod
```

`lane_concurrency > 1` is supported for `reentrant actor` targets (deterministically striping envelopes across `N` sub-lanes by `SHA-256(envelopeId) % N` so duplicates still map to the same sub-lane) and is rejected for non-reentrant actors and agents. CLI and environment overrides `--ingress-inbox off|on|auto` (`AORG_INGRESS_INBOX`) and `--ingress-mode sync|async` (`AORG_INGRESS_MODE`) override `[ingress].inbox` and `[ingress].mode` without editing `aorg.toml`. Set `exact_depth = true` in `[ingress]` when multi-tenant `--mode api` deployments need exact `max_depth` quota enforcement (`in_memory`, `json_dir`, `sqlite`, and `postgres` via a per-scope transaction advisory lock; rejected on partitioned document stores `azure_table` and `cosmos`).

The standalone `OrgHttpIngressHost` takes the same binding (`inboxBinding:`; null means the defaults, so the inbox is on) and an optional store; without one it uses a bounded in-memory inbox. Python `OrgHttpIngressServer` takes `inbox_binding=` / `inbox_store=` (or follows the engine's bindings) and also exposes `POST /internal/deliver` (enabled only when `cluster_secret=` is configured and authenticated via `X-AutoOrg-Cluster-Secret`) wired to `engine.deliver_forwarded` for rendezvous cluster forwarding. Both answer `202` with `Location: /inbox/{receiptId}` unless the client sends `Prefer: wait=N` (capped at `max_prefer_wait_sec`); `mode` and `sync_wait_sec` apply to `aorg-server` only. `Preference-Applied` echoes `wait=N` or `respond-async`. Both serve `GET /inbox/{receiptId}`. Pass `new IngressBindingEntry(Inbox: "off")` (Python: `[ingress] inbox = "off"`) for the synchronous path.

**Standalone vs `aorg-server` body format.** The standalone hosts (`OrgHttpIngressHost`, Python `OrgHttpIngressServer`) intentionally keep taking the raw JSON payload as the HTTP body with identity in headers (`X-AutoOrg-Sender`, `X-AutoOrg-Correlation-Id`, `Idempotency-Key`) for zero-wrapper webhook ergonomics, while `aorg-server` takes an explicit envelope body (`{ sender, target, msgType, payload, correlationId, envelopeId }`) suited for multi-target API gateways. Both paths validate the exact same canonical HMAC and admit identical `OrgEnvelope` records.

**Exact output lineage (`rootEnvelopeId`).** `OrgEnvelope` carries an optional `rootEnvelopeId` field propagated across actor outboxes, approval grants, stashed replays, agent emits, cluster `/internal/deliver` hops, and Orleans grain calls. Receipts and synchronous `200` responses attribute `externalOutputs` per root request—including outputs produced on peer pods or recovered by the stale-batch reaper.

**Orleans lane release.** For stateful roots with `lane_release = "handoff"` (the default), `OrleansIngressExecutor` commits the receiver first. If work remains, the lane records `handed_off` and starts `FlushPendingOutboxAsync`. A budget refusal, a denied memory write or another dead-lettered effect during this flush leaves the root committed, parks the rest of the turn and completes the receipt with `outputsComplete = false`. With `lane_release = "completed"`, the lane awaits the grain delivery call. The grain can still flush asynchronously after that call returns.

**Behind a load balancer.** With the default `sync_wait_sec = 0` a slow cascade keeps the HTTP request open until it finishes, and a proxy may cut it with a `504` while the work carries on. Set `sync_wait_sec` below the shortest idle or request timeout between the client and the pod; the request then gets `202` and a receipt to poll. The `aorg deploy` templates set `sync_wait_sec = 25`; see the deploy guides for each platform's limit ([AWS](/deploy-aws), [Azure](/deploy-azure), [Google Cloud](/deploy-gcp), [Kubernetes](/deploy-kubernetes)).

**Visualizer.** With the inbox on, the UI's dispatch (`POST /api/dispatch` on `/ui` and in `aorg viz`, and the Python `AutoOrgVisualizerServer`) is admitted like any ingress request: it gets a lane, envelope-id dedup, and the depth limits. It still answers `202` at once with `{ correlationId, envelopeId, receiptId, status, lanePosition }` and reports progress over SSE (`run_started`, then `run_completed` with `ok`, `status`, `outcome`, `receiptId`). Route and limit refusals answer `422`/`429`/`503` and send `run_completed` with `ok: false`. An `ingress_queue` event (`{ depth, oldestAge, dead, lanes }`) is sent whenever the queue depth or oldest age changes; the UI shows it in the header.

**Behavior changes (the inbox is on by default).** Upgrading from a release with the synchronous path:
1. **Overload returns `429`/`503`** instead of waiting without bound: `429 lane_full` past `max_lane_depth` (1000) entries for one key, `503 scope_full` past `max_depth` (100000) per org, both with `Retry-After`. `503 inbox_unavailable` when the store cannot be written; the body says only "The inbox store is unavailable." and the exception goes to the log, trace (`org.ingress.admit`), and flight recorder (`INGRESS_STORE_ERROR`).
2. **A disconnected client no longer cancels processing.** The entry runs to completion; poll its receipt.
3. **Unknown and `External` targets return `404`** before anything is stored (unchanged since phase 0).
4. **Per-key FIFO** orders admission and dispatch on a single ingress lane. In standalone MAF and LangGraph, a separate [outbox rule](/persistence#tool-delivery-order) orders irreversible tool calls by commit for each stateful actor instance. Reentrant turns may commit in a different order from admission. Stateless messages have independent lanes.
5. **About three small store writes per request** (admit, hand off, complete). On an idle lane the admitting pod dispatches inline. Negligible in memory, milliseconds on Postgres, Table, and Cosmos.
6. **Standalone hosts' `202` means "durably queued"**: `OrgHttpIngressHost` and Python `OrgHttpIngressServer` answer `202` + receipt as soon as the entry is admitted (no more 150 ms race), and wait for the terminal result only on `Prefer: wait=N`.
7. **Response bodies gain `receiptId`, `status`, and `outcome`**; the `200` body otherwise stays the same. Internal errors keep reading "Internal server error.".
8. **Behind a load balancer**, set `sync_wait_sec` (see above); the deploy templates do.

`inbox = "off"` restores the previous behavior. During a rolling upgrade old pods execute directly while new pods queue; correctness holds through actor locks and envelope dedup, and per-key FIFO holds once every pod runs the new version. New inbox tables, containers, and lanes are created at startup.

**Rendezvous.** Any pod dispatches any lane; actor turns are forwarded to the key's owner as before. Forwarded deliveries that only need the owner's commit (`receiverCommitOnly`) now return at that commit, report the outcome in `X-AutoOrg-Outcome`, and the owner delivers its own committed batch right away on its cascade pool instead of leaving it to the reaper. An entry is completed only once its cascade really drained, on whichever pod runs it:
- **`lane_release = "completed"`:** the root and every cascade hop are forwarded with `awaitCascade: true`, so each owner answers only after its own cascade (including hops it forwards on) drained. The lane is held, and the next entry waits, until then.
- **`lane_release = "handoff"` with a shared (`postgres`) inbox store:** a root owned by another pod is forwarded at receiver commit with `inboxRoot: true` (every hop of an inbox cascade also carries `inboxRootEnvelopeId` for output attribution), so the lane is released at the owner's commit. The ingress pod leaves the entry `handed_off`; the owner drains the cascade and then completes the shared entry with `outputsComplete = true`. A sync request keeps waiting for that completion. If the owner crashes, the handed-off sweep completes the entry with `outputsComplete = false`.
- **`lane_release = "handoff"` with a per-pod store (`in_memory`, `json_dir`):** the owner cannot reach the ingress pod's entries, so a forwarded root is awaited like `"completed"` (the lane is held until the owner's cascade drained).
- A local root's cascade is delivered with `awaitCascade: true` too, so hops forwarded to other pods finish before the entry completes.

Awaited forwards are bounded by `cluster_forward_timeout_sec`; set it above your longest cascade when the inbox runs on a rendezvous cluster. Outputs emitted on other pods reach a receipt only through a shared store, so use `postgres`, `azure_table`, or `cosmos` for clustered inboxes.

**Inbox in API mode (`--mode api`).** `[ingress]` is host-level: it comes from the server's `--bindings` file only, and deployed bindings that contain it are rejected (`422`). Every mounted org gets its own inbox and dispatcher, keyed by `orgId` on one store per `[actors]` backend (`NamespacedInboxStore` pins every operation to the org's scope), and disposed with the mount.
- Submissions use `POST /v1/orgs/{orgId}/ingress/{target}/{msgType}` with the appliance's response contract; bodies also carry `orgId` and `generation`. Receipts are `GET /v1/orgs/{orgId}/inbox/{receiptId}` (`Location` points there) with the same capability, signature, and read-credential rules; a receipt is found only through its own org's route. The admin endpoints live under `/v1/orgs/{orgId}/inbox` on the admin port.
- **Generation fencing.** Before every claim batch the dispatcher re-reads the registry record (`ClaimFenceAsync`). A newer generation, a status change, or a deletion skips the claim and re-mounts the org in the background, so no entry is claimed against a stale bundle even when a NOTIFY was dropped. Each entry is also preflighted again against the current bundle when it runs: a target an upgrade removed ends `failed(target_removed)` (`404`).
- **Pause.** A paused org's dispatcher stops claiming; entries already running finish. With `accept_while_paused = false` (default) ingress answers `503` as before. With `true` the request is admitted and answered `202` at once (sync callers too, because nothing drains while paused). `resume` drains the backlog in lane order.
- **Delete.** Open entries end `dead(org_deleted)` and the org's whole scope (entries, lanes, outputs, receipt secret) is purged, on every pod that had it mounted, after that pod's mount (dispatcher and engine) has stopped; a failed purge is retried by the reconciliation loop. The scope belongs to the deployment incarnation, so a new org deployed under the same id starts empty even before the old purge succeeds, and a late purge never touches it. Waiters on the deleting pod get `404` with `code: "org_deleted"`. A pod purges only after re-reading the registry under the org's mount lock and finding no record; the 5 s reconciliation never purges from its (possibly stale) org list alone, so an org deployed during a pass keeps its inbox.
- **Rendezvous.** `/internal/orgs/{orgId}/deliver` has the appliance's forwarded-root semantics (`awaitCascade`, `receiverCommitOnly`, `inboxRoot`): `lane_release = "completed"` waits for the owner's whole cascade, `"handoff"` with a shared `postgres` store lets the owner complete the entry, and per-pod stores wait.
- `/healthz` reports `ingress.inbox` summed across mounted orgs (`depth`, `dead`, the largest `oldestAgeSec`, running and paused dispatchers).

**Inbox on Orleans (`--cluster orleans`).** The store is a set of grains in the `AutoOrgStore` provider instead of `[actors]`, behind the same admission, response, receipt, and admin contract:
- `IIngressReceiptGrain` (`{scope}|{envelopeId}`) admits idempotently by body hash (`409` on a different body) and keeps the entry, payload included, and its status; it persists the entry before the lane admits it, and a retried submission of a still-queued entry completes the lane step. A reminder purges it after `dedup_retention_hours` (`dead_retention_hours` for dead entries). A small index grain maps receipt hashes to envelope ids.
- `IIngressLaneGrain` (`{scope}|{laneKey}`) holds the lane's FIFO, without payloads (so its state does not grow with payload size), and enforces `max_lane_depth` exactly. Its single activation stands in for the lane lease: it drains its own head through `OrleansOrgRouter.DeliverAsync`, retries with the same backoff and `max_attempts`/`on_poison` rules, and a durable reminder resumes the drain after a silo loss. Heads run under a per-silo capacity: at most `dispatch_concurrency` at once, and at most `[ingress.targets.X] max_concurrency` for target X; a lane waiting for a slot keeps its head. The lane waits `orleans_response_timeout_sec` (default 30 s) at a time for a head's result; a head still running after that stays leased and in place, and is never retried or overtaken while it runs. A finished head leaves the lane only after its receipt grain has durably recorded the final status (retried, and resumed by the reminder), and a cancelled entry stays as a marker until its receipt acknowledges the cancellation (the lane records it itself otherwise), so a receipt never stays non-terminal. It is `[Reentrant]` (admissions never wait behind a drain) with a local lock around state writes (a failed write restores the previous state), and placed on the admitting silo.
- A per-scope stats grain gives admission a soft `max_depth` (cached about once a second). It persists which lanes hold entries, so stats, the admin list, and `max_depth` survive its deactivation (lanes report their depths again). There is no grain per org on the request path.
- Agent targets still run in the silo's engine; lanes still apply to them, and an agent whose budget refuses the entry fails it (`422`, `budget_exceeded`). `External` emits from actor grains are appended to the output log in `DispatchOutboxItemAsync`, so receipts and sync `200` bodies list them. Each correlation's output grain has a retention reminder that prunes records older than `dedup_retention_hours` and clears the grain's state once its log is empty.
- **Lane release and `outputsComplete`.** In handoff mode, a stateful root's receipt reflects the result of its deferred flush. In completed mode, the ingress executor conservatively reports incomplete outputs whenever the cascade can reach a stateful actor. The grain's interleaving timer can still be processing descendant work at that point.
- The admin list returns open entries (from the lanes) and dead ones; other terminal receipts stay readable by receipt id until retention but are not listed. Stats are soft (`handedOff` is always 0).

---

## Request & response examples

**Submit an external ingress message (`POST /v1/ingress/{target}/{msgType}`):**

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/ExpenseActor/ClaimSubmitted \
  -H "Content-Type: application/json" \
  -H "X-Sender: Employee" \
  -H "X-Idempotency-Key: claim-42-attempt-1" \
  -d '{
    "correlationId": "CLAIM-42",
    "payload": { "claim_id": "CLAIM-42", "amount_usd": 300 }
  }'
```

```json
{
  "ok": true,
  "correlationId": "CLAIM-42",
  "envelopeId": "claim-42-attempt-1",
  "ingressPod": "127.0.0.1",
  "externalOutputs": [
    { "sender": "ExpenseActor", "msgType": "ClaimDecided", "payload": { "claim_id": "CLAIM-42", "approved": true } }
  ]
}
```

- **Status codes:** `200` accepted; `400` malformed JSON; `401` invalid/missing HMAC signature or stale `X-AutoOrg-Timestamp`; `403` spoofed internal actor/agent/role/`__timer__`/`__reminder__` sender or forbidden `task` response message; `413` request body > 1 MiB; `422` schema/ACL/`ensures` violation; `503` org paused (`--mode api`).
- **Egress webhooks (`[server].egress_webhook_url`):** Dispatched post-commit as canonical snake_case JSON (`{ "org", "correlation_id", "sender", "msg_type", "payload", "timestamp" }`) with `X-AutoOrg-Signature: sha256=<hex>` when `egress_hmac_secret` is set and up to 3 exponential-backoff retries (shared by both Fabric and Orleans modes). A redirect counts as a failed attempt and is not followed.

**Respond to a parked role task (`POST /v1/role-tasks/{taskId}/respond`):**

With an OIDC issuer or `jwt_hmac_secret` configured, send a bearer token for the task's role:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/role-tasks/rt_123/respond \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ENTRA_JWT" \
  -d '{ "response": { "approved": true }, "reason": "Verified receipt" }'
# -> { "resolved": true }
```

With only `admin_api_key` configured (no `role_task_hmac_secret` and no JWT issuer), send that key. `X-AutoOrg-Api-Key` and the `aorg_admin_session` cookie from `POST /ui/login` are equivalent:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/role-tasks/rt_123/respond \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ADMIN_API_KEY" \
  -d '{ "response": { "approved": true }, "reason": "Verified receipt" }'
# -> { "resolved": true }
```

With `role_task_hmac_secret` configured, the body includes `principal`, `response`, and `signatureHex` from `SignedRoleTaskVerifier`. A missing or invalid signature returns 403 (and an invalid response payload returns 400).

Sign responses for one task. Add `expiresAt` (Unix seconds) to the body and sign with `SignedRoleTaskVerifier.SignTask`, which covers the length-prefixed tuple `("autoorg.role_task.v1", org, correlationId, actorName, actorKey, roleName, taskName, boundHash, taskId, principal, responseSha256, expiresAt)` where `responseSha256` is the canonical SHA-256 of the validated response payload (`autoorg.role_task_response.v1`). `taskId` and `actorKey` come from the pending listing; a callback that names its task also sends them in the body. Such a signature answers that task only and is refused after `expiresAt`. Every resolved response's signature is recorded until its `expiresAt`, and reusing it returns 409, so a captured signature cannot resolve another task. The respond, callback, and Live Visualizer `POST /api/role-tasks/{taskId}/resolve` endpoints share this check; the task addressed in the URL supplies `taskId` and `actorKey`, so a signature for one task cannot resolve another. With `[actors] backend = "postgres"` the record is the shared `autoorg_consumed_role_task_signatures` table, so replay protection survives restarts and spans replicas. Other actor backends keep it in process memory: a restart forgets used signatures, and each replica tracks its own. Prefer short `expiresAt` windows there. Webhook mode lists each task under its own `taskId`; a callback that only names a `correlationId` resolves when exactly one pending task in it matches and returns 409 when several do.

`--cluster orleans` serves the same `GET /v1/role-tasks/pending` and `POST /v1/role-tasks/{taskId}/respond` with the same credential rules. A grain's `assign` parks the task in a cluster-wide inbox grain (`OrgRoleTaskGrain`, stored in the Orleans `AutoOrgStore` provider), and a validated response delivers the typed `task` response to the gated actor grain. If that actor is stopped by the proof policy, the answer is `409` with `code: "bundle_rejected"`: the response is recorded and applied once the actor is migrated. `--role-tasks auto` responds to each task as soon as it is parked; `webhook` is rejected at startup when the spec has `task` declarations.

**Curate quarantined memory proposals (`POST /v1/memories/{storeName}/curate`):**

```bash
curl -sS -X POST http://127.0.0.1:8081/v1/memories/FaqLessons/curate \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer $ADMIN_TOKEN" \
  -d '{ "action": "promote", "index": 0 }'
# -> { "ok": true, "storeName": "FaqLessons", "action": "promote", "promoted": 1 }
```
