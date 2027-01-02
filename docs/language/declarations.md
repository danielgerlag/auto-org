---
title: Core Declarations
description: Complete syntax and semantics for import, lib, enum, msg, tool, extern, memory, group, skill, role, and policy in .aorg.
---

# Core declarations

This page covers the foundational declarations that define an organization's contracts, capabilities, memory boundaries, human authorities, and static policies.

## Imports and libraries (`import`, `lib`)

Reusable libraries declare a file-scoped `lib` header and can export enums, messages, tools, externs, judges, decisions, roles, tasks (including approvals), policies, and skills.

```aorg
// shared/controls.aorg
lib SharedControls version "1.0.0"

role SecurityLead sla 2h timeout expire

policy StrictTaint {
  deny classification(Restricted) ~> external
}
```

Import libraries at the top of an `org` (or another `lib`) file before the header. Provide an optional `as Alias` to namespace all imported declarations as `Alias.<Name>`:

```aorg
import "./shared/controls.aorg" as Ctrl
import "github:org/aorg-libs/common.aorg@v1.2.0"

org MyOrg version "1.0.0"

// Refer to Ctrl.SecurityLead, Ctrl.StrictTaint, etc.
```

- Local relative paths resolve against the importing file's directory.
- Remote `github:` and `https://` imports must be fetched and pinned offline with `aorg fetch <spec.aorg>` into `aorg.lock` before `aorg verify` or `aorg build`.
- Cyclic imports raise a parse error.
- References inside an aliased library (types such as `Risk`, roles, decisions) are qualified along with the declarations, so a lib decision typed `Risk` becomes `Ctrl.Risk`. Type annotations accept qualified names, for example `level: Ctrl.Risk`. Any `policy` rules inside an aliased library also qualify their referenced tool names automatically.

See [Tool Libraries & MCP Import](/tool-libraries) for pre-generated starter libraries (`libs/`), `aorg mcp import`, and authoring reusable CLI/HTTP libraries.

---

## Enums (`enum`)

Declares a closed symbolic domain. Enum values participate in decision-table exhaustiveness (`AORG010`/`AORG011`) and model-checking bounds.

```aorg
enum RiskLevel { Low, Medium, High }
enum ApprovalOutcome { Approved, Rejected }
```

---

## Messages (`msg`)

Declares a strongly typed immutable message envelope. Messages are part of `contract_sha256` and project directly into Plane 2 C# records and Python dataclasses via `aorg contracts`.

```aorg
msg OrderSubmitted(order_id: Id, amount: Int, risk: Float)
msg OrderApproved(order_id: Id, amount: Int)
```

## Tasks and approvals (`task`, `approval`)

Use `task` for a structured response. The prompt describes the work; parameters supply context. Include `authorizes when` if a qualifying response should grant authority for a bound effect.

```aorg
task ReviewOrder(order_id: Id, amount_usd: Int) {
  prompt "Choose the outcome and explain any rejection."
  response {
    outcome: ApprovalOutcome
    optional reason: Str = ""
  }
  authorizes when outcome == Approved
}

```

`approval` supplies `approved: Bool` and `authorizes when approved` automatically. Write extra response fields directly in its body. Both forms support optional fields with defaults and use the same role-task response path. Response fields cannot reuse `role`, `principal`, `hash`, or the key field of an actor that assigns the task or handles its response. Actor keys cannot shadow the envelope metadata for these deliveries. Responses and timeouts restore canonical scalar keys such as `Int` and `Bool` before the handler reads them; an opaque routing key remains text. Here is a complete approval gate:

```aorg
org OrderReview version "1.0.0"

msg ChargeRequested(order_id: Id, amount: Int)
role Manager sla 4h timeout expire
approval ApproveOrder(order_id: Id, amount_usd: Int) {
  prompt "Approve this high-value order?"
  optional reason: Str = ""
}
irreversible tool PaymentApi {
  charge(order_id: Id, amount: Int) -> Str
}

actor ChargeGate[order_id: Id] {
  state { pending = 0 closed = false }

  on ChargeRequested { amount } from Client {
    require !closed && pending == 0 && amount > 0
    pending = amount
    assign ApproveOrder(order_id, amount) -> Manager for PaymentApi.charge(order_id, amount)
  }

  on r: ApproveOrder from Manager {
    require !closed && pending > 0
    closed = true
    if r.approved { call PaymentApi.charge(order_id, pending) }
  }
}

verify PaymentSafety {
  input Client: ChargeRequested -> ChargeGate
  effect PaymentApi.charge from ChargeGate {
    invariant ApprovedCharge: approved_by(Manager)
    at_most_once SingleCharge by order_id
  }
}
```

The target can be one role or a role set such as `{Manager, FinanceLead}`. `for` binds the full operation and evaluated arguments; it does not execute the operation. For an explicit digest use `on_hash expr` instead. Handle the later response with `on r: ApproveOrder from Manager`, and expiry with `on timeout t: ApproveOrder`. See [committed effect contracts](/verification/model-checking#committed-effect-contracts).

---

## Tools (`tool`)

Declares an external capability boundary, its side-effect class, its operations, and an optional per-call USD cost used by formal budget verification (`OrgModelChecker`) and as the default runtime cost when TOML `[tools.<Name>].cost_usd_per_call` is omitted.

```aorg
sandboxed tool WorkspaceSandbox {
  read_code(path: Str) -> Str
  write_code(path: Str, content: Str) -> Str
  compute_hash() -> Hash
  cost_usd: 0.01
}

irreversible tool ShippingApi {
  dispatch_shipment(order_id: Id) -> Str
  cost_usd: 0.04
}
```

Put the effect class before `tool`. Each operation starts with its name and a parameter list, even if empty. An omitted return type defaults to `Str`. `cost_usd` applies to each call to the tool.

### Effect classes

| Effect class | Execution phase | Return binding in actor (`let x = call ...`) | Policy guidance |
| :--- | :--- | :---: | :--- |
| `pure` | Pre-commit (no side effects) | Allowed | Safe on agents and actors |
| `readonly` | Pre-commit (external read) | Allowed | Safe on agents and actors |
| `sandboxed` | Pre-commit (isolated container/workspace) | Allowed | Safe on agents and actors |
| `irreversible` | Post-commit durable outbox only | Forbidden (`AORG012`) | Block on agents with `policy`; gate via actor |

For pre-generated MCP/CLI tool libraries and generating tool blocks from live MCP servers, see [Tool Libraries & MCP Import](/tool-libraries).

### Checked results

When an actor binds a result with `let x = call T.op(...)` or `let x = extern f(...)`, both runtimes check that it holds a value of the declared return type before the turn reads it. A result that doesn't fit rolls the turn back with a `RETURN_TYPE_VIOLATION` contract violation, so the assumptions of `aorg verify` and `aorg prove` hold at runtime.

| Declared type | Accepted result |
| :--- | :--- |
| `Int`, `Int64` | A whole number in range. `7.0` is accepted as `7`; `1.5` and `"7"` are rejected. |
| `Float`, `Double`, `Decimal` | A finite number. |
| `Bool` | `true` or `false`. |
| `enum` | The name of a declared member. A host enum value is read as its name. |
| `Str`, `Id`, `Hash`, `Role` | Text. A number or boolean becomes its invariant text, and an object or list becomes compact JSON. |
| `List<T>`, `Set<T>` | A collection whose elements each fit `T`. A JSON array written as text is also accepted. |
| `T?`, `Option<T>` | Null, or a value that fits `T`. Null is rejected for every other type above. |

Results of other types pass through unchanged, and `aorg prove` reports obligations that read them as `UNSUPPORTED`.

`cli` and `mcp` bindings return text, so the runtime first reads that text as the declared type: `false` becomes a boolean, `42` a number, and `[1, 2]` a list. Text that doesn't spell such a value is rejected. A custom adapter whose results are always text opts in with `IOrgToolAdapter.ReturnsText` (.NET) or a `returns_text = True` attribute (Python).

A `call` without `let` discards its result, which is then checked only for `Int` and `File`. Results of tools that agents call go to the model and are not checked this way.

---

## Extern functions (`extern`)

Declares a host-implemented leaf function with an optional `ensures` postcondition:

```aorg
extern calc_prorated_refund(captured_usd: Int, days_used: Int) -> Int
  ensures result >= 0 && result <= captured_usd
```

Called inside an actor handler:

```aorg
let refund = extern calc_prorated_refund(req.captured_usd, req.days_used)
```

### Verification and runtime semantics

- **Verification time (`aorg verify`).** The model checker never runs your C# or Python code. Instead, it explores candidate return values that satisfy `ensures` (where `result` binds the return value and all parameters are in scope), proving invariants for any conforming host implementation.
- **Runtime (`OrgStepKernel`).** The kernel suspends the turn with a pre-commit `InvokeExternFnEffect`, calls your host dispatcher, [checks the returned value](#checked-results) against the declared type, and evaluates `ensures` on it before resuming. If `ensures` fails, the kernel discards the copy-on-write state draft and returns `ContractViolation("ENSURES_VIOLATION")` with zero state mutated and zero outbox side effects fired.
- **Bundle hashes.** The signature (name, parameters, return type) is hashed into `contract_sha256`; the `ensures` expression is hashed into `law_sha256`.

### Async I/O and pre-commit rules

| Runtime | Host interface | Async I/O support |
| :--- | :--- | :--- |
| `.NET 10` (MAF & Orleans) | `IOrgExternDispatcher.InvokeAsync(...) -> Task<object?>` | Native `async`/`await` supported (awaited before turn commit). |
| `Python 3.12` (LangGraph) | `externs={"fn_name": Callable[[dict], Any]}` | Synchronous callable inside LangGraph's `dispatch_node` (blocking I/O works; bare `async def` is not awaited). |

Because `extern` executes **pre-commit** (before durable actor state or the post-commit outbox is written), a turn that later fails a `require` guard, violates `ensures`, or crashes before commit can be retried. Follow two rules:

1. **Read-only and idempotent only.** Async or sync read-only lookups (exchange rates, pricing tables, policy lookups, parsing, math) are safe. Never perform irreversible mutations inside an `extern`.
2. **Use `tool` when you do not need `ensures`.** Declare `readonly` or `irreversible` `tool`s for standard external API calls so they participate in `cost_usd` budget accounting, telemetry spans, declarative TOML/MCP/CLI bindings, and visualizer edges.

### Host wiring snippets

```csharp
// .NET 10: async read-only lookup behind `extern ... ensures`
sealed class ProrationExternDispatcher : IOrgExternDispatcher
{
    public async Task<object?> InvokeAsync(
        string externName, OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        int captured = Convert.ToInt32(args["captured_usd"]);
        int daysUsed = Convert.ToInt32(args["days_used"]);
        await Task.Delay(25, ct); // Simulated async policy/rate lookup
        return Math.Max(0, captured - daysUsed * 10);
    }
}
```

```python
# Python 3.12: synchronous callable passed to AutoOrgLangGraphEngine
def calc_prorated_refund(args: dict) -> int:
    captured = int(args["captured_usd"])
    days_used = int(args["days_used"])
    return max(0, captured - days_used * 10)

engine = AutoOrgLangGraphEngine(
    bundle, bindings_path,
    externs={"calc_prorated_refund": calc_prorated_refund},
)
```

See the full runnable offline `.NET` and `Python` example in `examples/ExternContractGate/`.

---

## Memory and memory groups (`memory`, `group`)

### Memory stores

```aorg
memory SupportPolicy: artifact Internal
memory FaqLessons: semantic Internal
memory AuditLog: log Confidential
memory CustomerPii: kv Restricted
```

- **Kinds**: `kv`, `log`, `semantic`, `graph`, `artifact`.
- **Classifications**: `Public`, `Internal`, `Confidential`, `Restricted`.

### Memory groups

Agents and actors access shared stores through named groups. Bind one or more with `memory SupportContext, GovernanceOps` inside the agent or actor body:

```aorg
group SupportContext {
  SupportPolicy: read
  FaqLessons: read | propose
}

group GovernanceOps {
  FaqLessons: read | curate
  AuditLog: read | append
}
```

| Permission | Meaning |
| :--- | :--- |
| `read` | Read canonical entries (or semantic search for `semantic` stores). |
| `append` | Append immutable entries to a `log` store via `append <Mem>(<expr>)`. |
| `propose` | Stage candidate entries into the quarantine queue without mutating canonical memory. |
| `write` | Mutate canonical entries directly (use sparingly; prefer `propose` for LLM agents). |
| `curate` | Promote or reject quarantined proposals via `curate <Mem>(<expr>)` (checked by `AORG021`). |

---

## Skills (`skill`)

Attaches versioned markdown instructions (`SKILL.md` or `.md`) to agents. Remote skills are pinned in `aorg.lock` via `aorg fetch` or `aorg skill add`.

```aorg
skill CodeReviewChecklist {
  source: "./skills/code-review.md"
  description: "Checklist for security and correctness review"
}

skill RemoteGuidelines {
  source: "github:org/agent-skills/triage/SKILL.md@main"
}
```

Static analyzer check `AORG017` warns if resolved skill text contains suspicious prompt-injection patterns.

---

## Roles (`role`)

Declares an external authority, optionally with an SLA duration and deterministic timeout action.

```aorg
role Manager sla 4h timeout expire
role VPFinance sla 30m timeout escalate(CFO)
role CFO
```

- Duration units: `s` (seconds), `m` (minutes), `h` (hours), `d` (days).
- Timeout actions: `expire` or `escalate(<TargetRole>)`.

---

## Policies (`policy`)

Static firewall rules enforced by `StaticAnalyzer` at compile time and by the runtime harness when constructing agent capability shells.

```aorg
policy EnterpriseControls {
  deny agent(*) -> tool(PaymentApi)
  deny classification(Restricted) ~> external
}
```

- `deny agent(*) -> tool(<ToolName>)`: Prevents any agent from binding `<ToolName>` (`AORG001`).
- `deny classification(<Class>) ~> external`: Transitively prevents `<Class>` data from reaching `External` or an `irreversible` tool bound on an agent across untrusted agent-to-agent `emits` (accepted by the recipient's `receives` ACL) or shared writable (`write`) memory channels without passing through a declassifying `actor` (`AORG003`). Quarantined `propose` grants and actor-only `append` grants do not propagate agent taint.
