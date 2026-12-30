---
title: Python SDK — Deep Agents, Clustering & Mission Control
description: Inspect memory and flight logs, enable LangChain Deep Agents, scale across pods with OrgClusterRouter + durable ingress inbox, and attach Mission Control UI.
---

# Python SDK: Deep Agents, Clustering & Mission Control

## 1. Inspect memory, threads, and flight telemetry

`AutoOrgLangGraphEngine` exposes runtime inspection hooks matching `.NET`:

```python
# Private & shared memory inspection
triage_notes = engine.memory.read_private("TriageAgent", "TriageAgent", "triage_notes")
quarantined  = engine.memory.peek_staged("IncidentKnowledge")
audit_valid  = engine.memory.get_shared_backend("IncidentAuditLog").verify_hash_chain()

# Persisted conversation thread keys (`agent Chat[session_id]`)
thread_keys = engine.threads.list_keys("ChatAgent")

# Structured flight log (every JUDGE_EVAL, AGENT_RUN, ACTOR_TURN, OUTBOX_IRREVERSIBLE_CALL)
for ev in engine.flight_log:
    print(f"{ev['eventKind']} | {ev['principal']} | {ev['latencyMs']}ms | {ev['costUsd']} | {ev['detail']}")
```

Event names and fields are the same as in .NET. See [Flight events](/runtime-target-spec#flight-events).

A failed model call records `AGENT_ERROR` instead of raising from `submit_external`. The agent's `escalates` role is notified with `AGENT_ERROR_ESCALATE`. A transient failure still raises, and its outbox batch retries, when an actor sent the message and the agent had not yet called a tool or emitted anything. See [Model failures](/runtime-target-spec#model-failures).

---

## 2. Use LangChain Deep Agents (`provider = "deepagents"`)

Install the optional extra once:

```bash
pip install -e "src/langgraph[deepagents]"
```

Switch any `.aorg` model tier to `provider = "deepagents"` in `bindings/aorg.<env>.toml`, with no `.aorg` or Python code changes:

```toml
[foundry]
endpoint = "${FOUNDRY_ENDPOINT}"

[models.tiers."builder-llm"]
provider = "deepagents"          # executes via LangGraph `create_deep_agent(...)`
backend_provider = "foundry"     # reuses [foundry] endpoint and credentials (or "bedrock", "openrouter", "vertex", "anthropic", "google_genai")
deployment = "gpt-6.2-sol"       # replace with your deployed reasoning/chat model name
protocol = "responses"
# reasoning_effort = "medium"
# allow_builtin_tools = ["write_todos"]  # default: planning scratchpad only; host FS/shell/subagent tools are denied!
```

> **Tier fallback:** If a spec references a logical tier name that is not explicitly bound, both runtimes fall back in order: exact name → `"*"` → `"default"` → `"default-llm"` (for `[models.tiers.*]`) or `"default-judge"` (for `[judges.decision_tiers.*]`).

> **Capability jailing and formal guarantees.** `deepagents_driver.py` locks down `create_deep_agent(...)` so `.aorg`'s verified invariants hold:
> - Uses an ephemeral in-memory `StateBackend()` and denies host filesystem reads and writes (`FilesystemPermission(..., mode="deny")`) unless opted in via `allow_builtin_tools`.
> - Filters the model's visible tool list in `AgentMiddleware.wrap_model_call` and re-checks every call in `wrap_tool_call`, exposing only the agent's `.aorg`-bound tools, typed `emit_*` routes, and `allow_builtin_tools`.
> - Enforces `.aorg` `turns` and `tokens` inside `wrap_model_call`, notifying the role named by `escalates` on exhaustion.
> - Injects `.aorg`'s `aorg.lock`-pinned `SKILL.md` skills and scoped memories into `system_prompt`.

For Bedrock on the normal LangGraph loop, set `provider = "bedrock"` and `protocol = "converse"` instead of `deepagents`. Judges use `mode = "constrained_token"`. Install `autoorg-langgraph[bedrock]` and see [Amazon Bedrock](/bedrock) for region, credential chain, and IAM.

For Gemini on Vertex AI, set `provider = "vertex"` (`protocol = "generate_content"` is the default). Judges use `mode = "constrained_token"`. Install `autoorg-langgraph[vertex]` and see [Google Vertex AI](/vertex) for project, location, Application Default Credentials, and IAM.

---

## 3. Multi-replica clustering, routing, and AI agent state

The engine selects LangGraph checkpoint threads for each correlation ID (`ticket_id`, `task_id`, `session_id`). Actor state lives separately in the actor store, keyed by actor name and entity key. In one process, the engine serializes turns for each key, including a singleton shared across correlations. Across replicas, use a shared actor store with distributed locking.

### Multi-pod clustering with `OrgClusterRouter` + PostgreSQL

To scale `AutoOrgLangGraphEngine` horizontally across multiple Kubernetes pods behind a load balancer:

1. Bind `[actors]` to `postgres` (`PostgresActorStateStore` sets `is_distributed = True`, acquires a session `pg_advisory_lock` per `(actor, key)`, and reloads fresh state via `load_one` on every turn).
2. Attach `OrgClusterRouter` to `engine.cluster_actor_forwarder` so every `(actor, key)` (including `__singleton__` actors) routes deterministically via SHA-256 Rendezvous hashing over a Kubernetes Headless Service (`POST /internal/deliver`).
3. Run a 2-second background daemon thread calling `engine.recover_stale_distributed_outboxes(min_age_seconds=3.0)` so any outbox interrupted by a pod `SIGKILL` is completed idempotently by a surviving pod.

```python
import os, threading, time
from autoorg import AutoOrgLangGraphEngine, OrgClusterRouter
from autoorg_core.bindings import server_timeout_sec

router = OrgClusterRouter(
    self_peer_id=pod_ip,
    self_base_url=f"http://{pod_ip}:8080",
    headless_dns_host="autoorg-python-headless.autoorg-scale.svc.cluster.local",
    peer_port=8080,
    cluster_secret=os.environ.get("AORG_CLUSTER_SECRET"),  # sent as X-AutoOrg-Cluster-Secret, like .NET
    forward_timeout_sec=server_timeout_sec(engine.bindings, "cluster_forward_timeout_sec"),  # default 15
)

def forward_actor(actor_name: str, key: str, env: dict) -> bool:
    forwarded, _ = router.route_or_forward(actor_name, key, env, ingress_pod=current_ingress_pod)
    return forwarded

engine.cluster_actor_forwarder = forward_actor

def outbox_reaper() -> None:
    while True:
        time.sleep(2.0)
        engine.recover_stale_distributed_outboxes(min_age_seconds=3.0)

threading.Thread(target=outbox_reaper, daemon=True).start()
```

When `cluster_actor_forwarder` is set, `AutoOrgLangGraphEngine` releases its bundle-upgrade lock before network forwarding, scopes LangGraph's in-memory checkpointer `thread_id` per envelope so re-entrant `Pod A -> Pod B -> Pod A` hops never collide, and holds clearing `pending_outbox` (atomically via `jsonb_set`) until remote `emit` calls succeed. See `infra/scale-test/python-host/server.py` for a complete clustered host.

**Ingress admission control.** `[ingress] max_inflight` and `max_waiters_per_key` (both default `0`, unbounded) are read into `engine.ingress_admission`. `OrgHttpIngressServer` applies them and returns `429` with `Retry-After`. A custom host should wrap each public request in `with engine.ingress_admission.admit():`, call `engine.submit_external(..., ingress_root=True)`, and map `IngressBackpressureError` to `429` with `Retry-After: exc.retry_after_sec`. Pass `ingressRoot` from `/internal/deliver` bodies to `submit_external(ingress_root=...)` so the owner pod enforces the key cap; `route_or_forward` raises `IngressBackpressureError` when the owner sheds the request. See [No-Code Server](/server) ("Ingress admission control").

### Durable ingress inbox

The durable inbox is on by default (`[ingress] inbox = "auto"`; `"off"` keeps the synchronous path). `OrgHttpIngressServer` admits each request to the inbox before any actor runs and, like .NET `OrgHttpIngressHost`, answers `202` with a `receiptId` and `Location: /inbox/{receiptId}` at once; with `Prefer: wait=N` (capped at `max_prefer_wait_sec`) it waits up to `N` seconds for the terminal result (`200` with today's body plus `receiptId`, `status` and `outcome`). `[ingress] mode` and `sync_wait_sec` apply to `aorg-server` only. A store outage answers `503` `inbox_unavailable` with a fixed message; the exception is logged, never returned. Conflicting replays answer `409`, full lanes `429` and a full inbox `503`, each with `Retry-After`. The inbox store follows `[actors]` (`in_memory`, `json_dir`, `sqlite`, `postgres`, `azure_table`, `cosmos`); entries, lanes, receipt ids, the Postgres `autoorg_inbox_*` tables and the Azure Table / Cosmos documents are identical to the .NET runtime, so Python and .NET replicas can share one inbox. `AutoOrgVisualizerServer` dispatches through the same inbox and streams an `ingress_queue` event with its depth.

```python
import os
from autoorg_core.ingress import OrgHttpIngressServer

# [ingress]                      # optional: the inbox is on by default
# max_prefer_wait_sec = 60       # cap for a client's Prefer: wait=N
# lane_release = "handoff"       # or "completed": hold the lane until the whole cascade drained
server = OrgHttpIngressServer(engine, port=8080, admin_token=os.environ["AORG_ADMIN_TOKEN"])
server.start()
```

### How AI agents move across pods

- **Stateless agents** (no `[thread_field]`) execute on whichever pod dispatches the turn, sharing `[memories.*]` through Postgres, Cosmos DB, Foundry, or `git_memory_graph`.
- **Stateful agents (`[key_field]`)** persist conversation history externally via `[threads]` (`postgres`, `azure_table`, or `cosmos`), so subsequent turns transparently resume on whichever pod handles them.
- **Concurrent same-key turns:** Agents run on the calling pod. The PostgreSQL thread store serializes each `(AgentName, threadKey)` across pods and [fences writes](/persistence) on the lock session. For stores without distributed coordination, route each thread to a single writer.

---

## 4. Attach Mission Control UI

`AutoOrgVisualizerServer` serves the same [Mission Control](/server#mission-control) SPA at `/mission` directly against an `AutoOrgLangGraphEngine`, with live SSE updates (`/api/stream`), Map, State, Flights, and interactive Inbox approvals wired to LangGraph `interrupt()` checkpoints.

```python
from autoorg import AutoOrgVisualizerServer

# Start Mission Control on a background thread alongside your app (for example, FastAPI/Uvicorn)
# allow_anonymous_loopback=True is for local development only; see access control below.
viz = AutoOrgVisualizerServer(engine, host="127.0.0.1", port=5179, allow_anonymous_loopback=True)
viz.start()
# Open http://127.0.0.1:5179/mission

# On shutdown:
viz.stop()
```

You can also use it as a context manager (`with AutoOrgVisualizerServer(engine, port=5179, allow_anonymous_loopback=True) as viz: ...`) or launch it directly from a compiled bundle on the command line:

```sh
python -m autoorg.visualizer dist/org.orgir.json \
  --bindings bindings/aorg.dev.toml \
  --port 5179
```

Every route is authorized. `authorize_read(handler)` gates `GET` routes (UI, Mission Control, bootstrap, SSE, sandboxes) and `authorize_write(handler, raw_body)` gates `POST` and `DELETE` routes. When a callback is omitted, the route is denied with `401`. `allow_anonymous_loopback=True` (which `python -m autoorg.visualizer` sets) opts in to anonymous *direct loopback* access for local development: the peer address is loopback, the `Host` header is `localhost`, `127.0.0.1` or `[::1]`, and no `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host` or `X-Real-IP` header is present. Writes must be `application/json` (sandbox routes excepted) and cross-site browser writes are always rejected. A local TCP port forward or a reverse proxy that strips forwarding headers is indistinguishable from direct access, so do not enable it behind one. This matches the .NET visualizer.

To aggregate multiple Python SDK apps, .NET SDK apps, or `aorg-server` hosts in a single read-only Fleet view, run `aorg ui --connect http://127.0.0.1:5179 --connect http://127.0.0.1:8080`.
