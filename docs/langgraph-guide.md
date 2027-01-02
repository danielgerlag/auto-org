---
title: LangGraph (Python 3.12) Integration Guide
description: Step-by-step tutorial for compiling OrgBundles, wiring Python tools, handling native LangGraph interrupt() human gates, and running multi-provider agents in Python.
---

# LangGraph (`Python 3.12`) integration guide

This guide walks through running a `.aorg` organization in Python 3.12 and LangGraph (`src/langgraph/`) using the exact same verified `OrgBundle` (`*.orgir.json`) and `bindings/aorg.<env>.toml` as the `.NET` runtime.

> **Do I need `.NET 10` to use `autoorg-langgraph`?**
> - **To run a pre-compiled `*.orgir.json` bundle** (including every example in `examples/*/langgraph/`): **No**—Python 3.12 and `pip install --pre autoorg-langgraph` are all you need.
> - **To edit `.aorg` specs and recompile bundles** (`aorg verify` / `aorg build` / `aorg contracts`): **You need the `aorg` CLI.** Python does not parse `.aorg` syntax directly. A package manager or standalone release installs the CLI without the .NET SDK. The NuGet global tool and a source build require the .NET 10 SDK. See [Installing](/installing).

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
3. An inner `AgentTurnRunner` compiling each `.aorg` agent as a LangGraph `StateGraph` across configured providers (Foundry, Amazon Bedrock, Google Vertex AI, OpenRouter, GitHub Copilot, and Deep Agents).
4. `RoutingJudgeDriver` dispatching `judge` evaluations to the `ModelDriver` of the configured provider (Foundry, Amazon Bedrock, Google Vertex AI, or OpenRouter) using `bindings/aorg.<env>.toml` (see [Runtimes Overview](/runtimes)).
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
    msg_type="CustomerTicket",
    payload=dict(ticket),
)

# Read Egress (`emit ... -> External`)
for ev in engine.get_external_outputs("T-250"):
    print(ev["msg_type"], ev["payload"])
```

Pass a nonblank string for `correlation_id` and a mapping for `payload`.
The engine checks supplied fields before dispatch and raises
`OrgValueTypeError` for invalid field values. Use the exact spelling of
an enum member and a nonblank string for each `Id`. A boolean cannot stand
in for a number. An extern declared to return `Int` must return an integer
value. Use an optional return type to allow `None`.

Concurrent submissions can share a `correlation_id`; overlapping deliveries
use separate LangGraph threads so one cannot overwrite another's queue.
Use distinct `envelope_id` values for distinct inputs. The same ID is deduplicated
at a stateful actor. Retries retain an irreversible tool's idempotency key so
the tool can deduplicate an ambiguous first attempt.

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

The default in-memory checkpointer does not survive a restart. Use a persistent
checkpointer to resume parked role tasks across restarts; configure durable
`[actors]` storage separately to recover committed outboxes with
`engine.recover_pending_outboxes()`.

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

If an answer fails schema validation, `resume_role_task()` raises `ValueError` and leaves
the gate open. Retry with a corrected answer and the same correlation ID.
After `engine.close()`, both `submit_external()` and `resume_role_task()` raise
`RuntimeError`. Use a new engine for further requests.

The approval endpoint above shows the resume mechanism only. Before exposing it, authenticate the caller and authorize `principal` for the pending role; never trust a public query parameter as proof of approval.

---

## Next steps

- **[Deep Agents, Clustering & Mission Control](/sdk/python-hosting):** Inspect telemetry, enable LangChain Deep Agents, cluster across Kubernetes pods with `OrgClusterRouter` and the durable inbox, and attach Mission Control UI.
- **[Sandboxes & Custom Plugins](/sdk/python-extensibility):** Run Python tools inside portable sandboxes, attach custom thread compactors, and register custom memory/actor/thread/file backends.
- **[Python SDK API Reference](/api/):** Auto-generated reference for `autoorg-core` and `autoorg-langgraph`.
