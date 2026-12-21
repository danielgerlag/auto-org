---
title: LangGraph (Python 3.12) Integration Guide
description: Step-by-step tutorial for compiling OrgBundles, wiring Python tools, handling native LangGraph interrupt() human gates, and running multi-provider agents in Python.
---

# LangGraph (`Python 3.12`) integration guide

This guide walks through running a `.aorg` organization in Python 3.12 and LangGraph (`src/langgraph/`) using the exact same verified `OrgBundle` (`*.orgir.json`) and `bindings/aorg.<env>.toml` as the `.NET` runtime.

> **Do I need `.NET 10` to use `autoorg-langgraph`?**
> - **To run a pre-compiled `*.orgir.json` bundle** (including every example in `examples/*/langgraph/`): **No**—Python 3.12 and `pip install --pre autoorg-langgraph` are all you need.
> - **To edit `.aorg` specs and recompile bundles** (`aorg verify` / `aorg build` / `aorg contracts`): **Yes**—the `aorg` compiler CLI is a `.NET 10` tool (`dotnet tool install -g AutoOrg.Cli --prerelease`). Python never parses `.aorg` syntax directly.

> **Working reference apps.** Start offline with `examples/ExternContractGate/langgraph` or `examples/SelfTuningFraudDesk/langgraph`, or try live LLM apps like `examples/SimpleSupportDesk/langgraph`, `examples/RememberingChatBot/langgraph`, `examples/MemoryCompartments/langgraph`, and `examples/MiniSoftwareFactory/langgraph`.

---

## 1. Compile the verified `OrgBundle` and Python contracts (when authoring `.aorg`)

Skip this step if you are running a shipped `*.orgir.json` bundle. When you write or edit a `.aorg` file, the `aorg` CLI (`dotnet tool install -g AutoOrg.Cli --prerelease`) verifies it once and emits a self-contained `*.orgir.json` bundle plus optional typed Python contracts (`contracts.py`):

```bash
# 1. Verify & build the proof-carrying Plane 1 OrgBundle
aorg build examples/SimpleSupportDesk/desk.aorg \
  -o examples/SimpleSupportDesk/langgraph/desk.orgir.json

# 2. Emit optional zero-logic Python TypedDicts, Protocols & name constants
aorg contracts examples/SimpleSupportDesk/desk.aorg \
  --lang python \
  -o examples/SimpleSupportDesk/langgraph/contracts.py
```

---

## 2. Install `autoorg-langgraph`

Install from PyPI:

```bash
pip install --pre autoorg-langgraph

# Optional: include LangChain Deep Agents (`provider = "deepagents"`)
pip install --pre "autoorg-langgraph[deepagents]"
```

To use Claude or GPT models through your Copilot account, see
[GitHub Copilot models](/copilot). No extra Python package is required.

Or install from source when working inside this repository:

```bash
cd src/langgraph
python3.12 -m venv .venv
.venv/bin/pip install -e ../python/autoorg-core -e ".[dev,deepagents]"

# Verify golden .NET conformance vectors + Z3 SMT proofs pass locally
.venv/bin/pytest -v
```

---

## 3. Wire your Python tools (`tools={...}`)

Register every `tool` declared in `.aorg` as a callable `(op: str, ctx: dict, args: dict) -> Any`:

- `op`: exact operation name from `.aorg` (for example, `"issue_refund"`)
- `ctx`: `{"correlation_id": ..., "caller_principal": ..., "idempotency_key": ...}`. For `irreversible` tools flushed from the post-commit outbox, `PythonOrgStepKernel` generates `ctx["idempotency_key"]` deterministically.
- `args`: typed dict matching the `.aorg` operation parameters.

```python
import httpx

def payment_api_tool(op: str, ctx: dict, args: dict) -> str:
    if op != "issue_refund":
        raise ValueError(f"Unsupported op: {op}")

    resp = httpx.post(
        "https://api.stripe.com/v1/refunds",
        headers={"Idempotency-Key": ctx["idempotency_key"]},
        json={"ticket_id": args["ticket_id"], "amount_cents": args["amount_usd"] * 100},
        timeout=15.0,
    )
    resp.raise_for_status()
    return f"Refunded ${args['amount_usd']} for {args['ticket_id']}"
```

---

## 4. Run `AutoOrgLangGraphEngine` end-to-end

`AutoOrgLangGraphEngine` connects five components:
1. `PythonOrgStepKernel`, matching `.NET` state transitions, `stash_until`, `ensures`, and outbox semantics.
2. An outer LangGraph `StateGraph` (`dispatch` and `human_gate`) using native `interrupt()` and `Command(resume=...)`.
3. An inner `LangGraphAgentRunner` compiling each `.aorg` agent as a LangGraph `StateGraph` across configured providers (Foundry, Amazon Bedrock, Google Vertex AI, OpenRouter, GitHub Copilot, and Deep Agents).
4. `RoutingJudgeDriver` dispatching `judge` evaluations to the configured provider driver (`FoundryJudgeDriver`, `BedrockJudgeDriver`, `VertexJudgeDriver`, `OpenRouterJudgeDriver`) using `bindings/aorg.<env>.toml` (see [Runtimes Overview](/runtimes)).
5. `ScopedMemoryBroker` and `JsonDirThreadStore`, reading the same `bindings/aorg.<env>.toml`.

```python
from pathlib import Path
from autoorg import AutoOrgLangGraphEngine
from contracts import CustomerTicket, SimpleSupportDeskNames

here = Path(__file__).parent

def manager_role_task_handler(req: dict) -> dict:
    # Called when LangGraph pauses at native interrupt(req)
    print(f"Role task {req['task']} assigned to {req['role']} for hash={req['bound_hash']}")
    return {
        "response": {"approved": True, "reason": f"Approved {req['correlation_id']}"},
        "principal": "manager@example.com",
        "reason": f"Approved {req['correlation_id']}",
    }

engine = AutoOrgLangGraphEngine.from_files(
    bundle_path=here / "desk.orgir.json",
    bindings_path=here.parent / "bindings" / "aorg.dev.toml",
    tools={"PaymentApi": payment_api_tool},
    role_task_handler=manager_role_task_handler,
)

# Submit external message (Ingress)
ticket: CustomerTicket = {"ticket_id": "T-250", "body": "3-day outage, please refund $250"}
engine.submit_external(
    correlation_id="T-250",
    external_sender="Customer",
    target=SimpleSupportDeskNames.Actors.RefundGateActor,
    msg_type=SimpleSupportDeskNames.Messages.CustomerTicket,
    payload=dict(ticket),
)

# Read Egress (`emit ... -> External`)
for ev in engine.get_external_outputs("T-250"):
    print(ev["msg_type"], ev["payload"])
```

---

## 5. Async pause and resume over HTTP (FastAPI and native `interrupt()`)

When a role fulfills a task hours later, omit `role_task_handler`. `engine.submit_external()` returns `__interrupt__` at the gate. Use `engine.pending_role_task_requests(ticket_id)` to inspect outstanding tasks and `engine.resume_role_task()` to respond on a later HTTP request:

Install `fastapi`, `uvicorn`, and `autoorg-langgraph[postgres]`. Add this to `bindings/aorg.prod.toml` and set `POSTGRES_URL` to your PostgreSQL connection string:

```toml
[checkpointer]
backend = "postgres"
connection_string = "${POSTGRES_URL}"
```

Let the engine create, initialize, and close its checkpointer from those bindings. `PostgresSaver.from_conn_string(...)` returns a context manager, not a checkpointer you can pass directly to the engine.

```python
from contextlib import asynccontextmanager
from fastapi import FastAPI
from autoorg import AutoOrgLangGraphEngine

@asynccontextmanager
async def lifespan(app: FastAPI):
    with AutoOrgLangGraphEngine.from_files(
        bundle_path="desk.orgir.json",
        bindings_path="../bindings/aorg.prod.toml",
        tools={"PaymentApi": payment_api_tool},
        role_task_handler=None,
    ) as engine:
        app.state.engine = engine
        yield

app = FastAPI(lifespan=lifespan)

@app.post("/api/tickets")
def submit_ticket(ticket_id: str, body: str):
    engine = app.state.engine
    result = engine.submit_external(
        ticket_id, "Customer", "RefundGateActor", "CustomerTicket",
        {"ticket_id": ticket_id, "body": body},
    )
    if "__interrupt__" in result:
        return {"status": "awaiting_role_task", "interrupt": result["__interrupt__"]}
    return {"status": "completed", "outputs": engine.get_external_outputs(ticket_id)}

@app.post("/api/role-tasks/{ticket_id}")
def respond_role_task(ticket_id: str, approved: bool, principal: str, reason: str = ""):
    engine = app.state.engine
    engine.resume_role_task(ticket_id, {"response": {"approved": approved, "reason": reason}, "principal": principal, "reason": reason})
    return {"status": "resumed", "outputs": engine.get_external_outputs(ticket_id)}
```

The approval endpoint above shows the resume mechanism only. Before exposing it, authenticate the caller and authorize `principal` for the pending role; never trust a public query parameter as proof of approval.

---

## 6. Inspect memory, threads, and flight telemetry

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
    print(f"{ev['event_kind']} | {ev['principal']} | {ev['detail']}")
```

---

## 7. Use LangChain Deep Agents (`provider = "deepagents"`)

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

## 8. Multi-replica clustering, routing, and AI agent state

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

When `cluster_actor_forwarder` is set, `AutoOrgLangGraphEngine` releases `_upgrade_lock` before network forwarding, scopes LangGraph's in-memory checkpointer `thread_id` per envelope so re-entrant `Pod A -> Pod B -> Pod A` hops never collide, and holds clearing `pending_outbox` (atomically via `jsonb_set`) until remote `emit` calls succeed. See `infra/scale-test/python-host/server.py` for a complete clustered host.

**Ingress admission control.** `[ingress] max_inflight` and `max_waiters_per_key` (both default `0`, unbounded) are read into `engine.ingress_admission`. `OrgHttpIngressServer` applies them and returns `429` with `Retry-After`. A custom host should wrap each public request in `with engine.ingress_admission.admit():`, call `engine.submit_external(..., ingress_root=True)`, and map `IngressBackpressureError` to `429` with `Retry-After: exc.retry_after_sec`. Pass `ingressRoot` from `/internal/deliver` bodies to `submit_external(ingress_root=...)` so the owner pod enforces the key cap; `route_or_forward` raises `IngressBackpressureError` when the owner sheds the request. See `docs/server.md` ("Ingress admission control").

### Durable ingress inbox

The durable inbox is on by default (`[ingress] inbox = "auto"`; `"off"` keeps the synchronous path). `OrgHttpIngressServer` admits each request to the inbox before any actor runs and, like .NET `OrgHttpIngressHost`, answers `202` with a `receiptId` and `Location: /inbox/{receiptId}` at once; with `Prefer: wait=N` (capped at `max_prefer_wait_sec`) it waits up to `N` seconds for the terminal result (`200` with today's body plus `receiptId`, `status` and `outcome`). `[ingress] mode` and `sync_wait_sec` apply to `aorg-server` only. A store outage answers `503` `inbox_unavailable` with a fixed message; the exception is logged, never returned. Conflicting replays answer `409`, full lanes `429` and a full inbox `503`, each with `Retry-After`. The inbox store follows `[actors]` (`in_memory`, `json_dir`, `sqlite`, `postgres`, `azure_table`, `cosmos`); entries, lanes, receipt ids, the Postgres `autoorg_inbox_*` tables and the Azure Table / Cosmos documents are identical to the .NET runtime, so Python and .NET replicas can share one inbox. `AutoOrgVisualizerServer` dispatches through the same inbox and streams an `ingress_queue` event with its depth. The contract, keys and status codes are in `docs/server.md` ("Durable ingress inbox") and `docs/persistence.md` ("Durable ingress inbox").

```python
import os
from autoorg_core.ingress import OrgHttpIngressServer

# [ingress]                      # optional: the inbox is on by default
# max_prefer_wait_sec = 60       # cap for a client's Prefer: wait=N
# lane_release = "handoff"       # or "completed": hold the lane until the whole cascade drained
server = OrgHttpIngressServer(engine, port=8080, admin_token=os.environ["AORG_ADMIN_TOKEN"])
server.start()
```

- **Dispatch.** An `IngressDispatcher` thread claims ready lane heads (`dispatch_concurrency`), renews each lease every `lease_sec/3`, and calls `engine.submit_external_with_handoff(envelope)`. That returns at the durable receiver point: a stateful actor's commit with its outbox batch in `handoff.pending`, or the end of the local drain for agents and stateless actors. The lane then moves on and `engine.deliver_pending(handoff)` runs the cascade. Transport and store failures retry with full-jitter backoff; route, contract, `ensures` and budget failures fail at once; after `max_attempts` the entry is dead-lettered (`on_poison`). Approval gates that park on `interrupt()` during dispatch are registered with the server, so `GET /approvals/pending` lists them as before.
- **Receipts.** `GET /inbox/{receiptId}` (with `Prefer: wait=N`) returns status, outcome, lane position and the correlation's outputs. With `ingress_hmac_secret` set, sign the GET (empty body) or send the admin token.
- **Admin.** `GET /inbox`, `GET /inbox/stats`, `POST /inbox/{envelopeId}/requeue|cancel` and `DELETE /inbox/{envelopeId}` require `Authorization: Bearer <admin_token>`; without `admin_token` they always answer `401`.
- **Custom hosts.** `inbox = engine.create_ingress_inbox()` builds the inbox from the bindings; call `inbox.start()`, `inbox.admit(IngressSubmission(...))`, `inbox.wait_for_terminal(...)` and `inbox.close()` on shutdown, which releases unfinished leases so another replica takes over.
- **Clusters.** The forwarder receives `await_cascade` and `inbox_root` in the envelope dict and `route_or_forward(..., on_outcome=...)` reports the owner's `X-AutoOrg-Outcome`; pass it to `engine.report_forwarded_outcome(envelope_id, outcome, executed_pod)`. With `lane_release = "handoff"` and a shared (`postgres`) store, the owner answers at its commit and completes the entry once its cascade drained (`engine.deliver_forwarded(envelope, inbox=...)` implements the owner side). With `lane_release = "completed"` or a per-pod store, every forwarded hop answers only after the owner's whole cascade.

### How AI agents move across pods

- **Stateless agents** (no `[thread_field]`) execute on whichever pod dispatches the turn, sharing `[memories.*]` through Postgres, Cosmos DB, Foundry, or `git_memory_graph`.
- **Stateful agents (`[key_field]`)** persist conversation history externally via `[threads]` (`postgres`, `azure_table`, or `cosmos`), so subsequent turns transparently resume on whichever pod handles them.
- **Concurrent same-key turns:** Agents run on the calling pod. The PostgreSQL thread store serializes each `(AgentName, threadKey)` across pods and [fences writes](./persistence.md) on the lock session. For stores without distributed coordination, route each thread to a single writer.

## 9. Attach Mission Control UI

`AutoOrgVisualizerServer` serves the same [Mission Control](/server#mission-control) SPA at `/mission` directly against an `AutoOrgLangGraphEngine`, with live SSE updates (`/api/stream`), Map, State, Flights, and interactive Inbox approvals wired to LangGraph `interrupt()` checkpoints.

```python
from autoorg import AutoOrgVisualizerServer

# Start Mission Control on a background thread alongside your app (for example, FastAPI/Uvicorn)
viz = AutoOrgVisualizerServer(engine, host="127.0.0.1", port=5179)
viz.start()
# Open http://127.0.0.1:5179/mission

# On shutdown:
viz.stop()
```

You can also use it as a context manager (`with AutoOrgVisualizerServer(engine, port=5179) as viz: ...`) or launch it directly from a compiled bundle on the command line:

```sh
python -m autoorg.visualizer dist/org.orgir.json \
  --bindings bindings/aorg.dev.toml \
  --port 5179
```

To aggregate multiple Python SDK apps, .NET SDK apps, or `aorg-server` hosts in a single read-only Fleet view, run `aorg ui --connect http://127.0.0.1:5179 --connect http://127.0.0.1:8080`.

---

## 10. Run custom tools inside a portable sandbox

When `[sandboxes]` is configured in `bindings/aorg.<env>.toml` (`local_dir`, `docker`, `k8s_agent_sandbox`, `aca_sandbox`, `e2b`, or `daytona`), `engine.sandboxes` exposes the sandbox manager to your Python tool functions:

```python
if engine.sandboxes is not None:
    profiles = engine.sandboxes.cfg.get("profiles") or {}
    profile_name = "builder"
    profile_cfg = profiles[profile_name]

    # Inside your tool handler(op, ctx, args):
    sandbox, _, _, _ = engine.sandboxes.acquire(
        "GitWorkspace", ctx["correlation_id"], profile_name, profile_cfg
    )
    res = sandbox.exec("pytest -q", working_directory="/workspace/repo")
```

For declarative `backend = "cli"` tools, set `sandbox_profile = "<name>"` in `[tools.<Name>]` so the runtime routes calls into the sandbox automatically. See [Portable Agent Sandboxes](/sandboxes) for egress rules and zero-secret credential injection.

### Custom thread compaction

To override declarative `[threads.compaction]` (`prune_tools`, `sliding_window`, `summarize`, `max_tool_result_chars`), pass `compactor=...` when constructing `AutoOrgLangGraphEngine`.

---

## Full API Reference

See the auto-generated [Python SDK API Reference](/api/) for every public class and function in [`autoorg-core`](/api/python/autoorg-core) and [`autoorg-langgraph`](/api/python/autoorg-langgraph).
