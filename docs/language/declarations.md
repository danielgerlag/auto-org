---
title: Core Declarations
description: Complete syntax and semantics for import, lib, enum, msg, tool, extern fn, memory, memory_group, skill, role, and policy in .aorg.
---

# Core declarations

This page covers the foundational declarations that define an organization's contracts, capabilities, memory boundaries, human authorities, and static policies.

## Imports and libraries (`import`, `lib`)

Reusable libraries declare a `lib` header and can export `enum`, `msg`, `tool`, `extern fn`, `judge`, `decision`, `role`, `policy`, and `skill` definitions.

```aorg
// shared/controls.aorg
lib SharedControls version "1.0.0" {
  role SecurityLead {
    sla: 2h on_timeout -> expire
  }

  policy StrictTaint {
    deny classification(Restricted) ~> external
  }
}
```

Import libraries at the top of an `org` (or another `lib`) file before the header. Provide an optional `as Alias` to namespace all imported declarations as `Alias.<Name>`:

```aorg
import "./shared/controls.aorg" as Ctrl
import "github:org/aorg-libs/common.aorg@v1.2.0"

org MyOrg version "1.0.0" {
  // Refer to Ctrl.SecurityLead, Ctrl.StrictTaint, etc.
}
```

- Local relative paths resolve against the importing file's directory.
- Remote `github:` and `https://` imports must be fetched and pinned offline with `aorg fetch <spec.aorg>` into `aorg.lock` before `aorg verify` or `aorg build`.
- Cyclic imports raise a parse error.
- References inside an aliased library (types such as `Risk`, roles, decisions) are qualified along with the declarations, so a lib decision typed `Risk` becomes `Ctrl.Risk`. Type annotations accept qualified names, for example `level: Ctrl.Risk`.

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
role_task ApproveOrder(order_id: Id, amount_usd: Int) {
  prompt: "Review and approve high-value order"
  response {
    approved: Bool
    optional reason: Str = ""
  }
  authorizes when approved
}
```

Use `role_task` to define any typed work item assigned to a `role` — binary sign-offs (`Bool`), multiple-choice decisions (`enum`), open-ended questions (`Str`), or structured multi-field forms (with optional fields `optional name: T = <default>`). Include `authorizes when <expr>` when the task authorizes an `approved_by(...)` effect contract.

---

## Tools (`tool`)

Declares an external capability boundary, its side-effect class, its operations, and an optional per-call USD cost used by formal budget verification (`OrgModelChecker`) and as the default runtime cost when TOML `[tools.<Name>].cost_usd_per_call` is omitted.

```aorg
// Typed op signatures (recommended for agents and Plane 2 interface generation)
tool WorkspaceSandbox {
  effect: sandboxed_mutating
  cost_usd: 0.01
  op read_code(path: Str) -> Str
  op write_code(path: Str, content: Str) -> Str
  op compute_hash() -> Hash
}

// Compact ops shorthand (defaults each op to untyped args -> Str)
tool ShippingApi {
  effect: external_irreversible
  cost_usd: 0.04
  ops: [dispatch_shipment]
}
```

### Effect classes

| Effect class | Execution phase | Return binding in actor (`let x = call ...`) | Policy guidance |
| :--- | :--- | :---: | :--- |
| `pure` | Pre-commit (no side effects) | Allowed | Safe on agents and actors |
| `read_only` | Pre-commit (external read) | Allowed | Safe on agents and actors |
| `sandboxed_mutating` | Pre-commit (isolated container/workspace) | Allowed | Safe on agents and actors |
| `external_irreversible` | Post-commit durable outbox only | Forbidden (`AORG012`) | Block on agents with `policy`; gate via actor |

---

## Extern functions (`extern fn`)

Declares a host-implemented leaf function with an optional `ensures` postcondition:

```aorg
extern fn calc_prorated_refund(captured_usd: Int, days_used: Int) -> Int
  ensures result >= 0 && result <= captured_usd
```

Called inside an actor handler:

```aorg
let refund = extern calc_prorated_refund(req.captured_usd, req.days_used)
```

### Verification and runtime semantics

- **Verification time (`aorg verify`).** The model checker never runs your C# or Python code. Instead, it explores candidate return values that satisfy `ensures` (where `result` binds the return value and all parameters are in scope), proving invariants for any conforming host implementation.
- **Runtime (`OrgStepKernel`).** The kernel suspends the turn with a pre-commit `InvokeExternFnEffect`, calls your host dispatcher, and evaluates `ensures` on the returned value before resuming. If `ensures` fails, the kernel discards the copy-on-write state draft and returns `ContractViolation("ENSURES_VIOLATION")` with zero state mutated and zero outbox side effects fired.
- **Bundle hashes.** The signature (name, parameters, return type) is hashed into `contract_sha256`; the `ensures` expression is hashed into `law_sha256`.

### Async I/O and pre-commit rules

| Runtime | Host interface | Async I/O support |
| :--- | :--- | :--- |
| `.NET 10` (MAF & Orleans) | `IOrgExternDispatcher.InvokeAsync(...) -> Task<object?>` | Native `async`/`await` supported (awaited before turn commit). |
| `Python 3.12` (LangGraph) | `externs={"fn_name": Callable[[dict], Any]}` | Synchronous callable inside LangGraph's `dispatch_node` (blocking I/O works; bare `async def` is not awaited). |

Because `extern fn` executes **pre-commit** (before durable actor state or the post-commit outbox is written), a turn that later fails a `require` guard, violates `ensures`, or crashes before commit can be retried. Follow two rules:

1. **Read-only and idempotent only.** Async or sync read-only lookups (exchange rates, pricing tables, policy lookups, parsing, math) are safe. Never perform irreversible mutations inside an `extern fn`.
2. **Use `tool` when you do not need `ensures`.** Declare `read_only` or `external_irreversible` `tool`s for standard external API calls so they participate in `cost_usd` budget accounting, telemetry spans, declarative TOML/MCP/CLI bindings, and visualizer edges.

### Host wiring snippets

```csharp
// .NET 10: async read-only lookup behind `extern fn ... ensures`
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

## Memory and memory groups (`memory`, `memory_group`)

### Memory stores

```aorg
memory SupportPolicy : artifact { classification: Internal }
memory FaqLessons    : semantic { classification: Internal }
memory AuditLog      : log      { classification: Confidential }
memory CustomerPii   : kv       { classification: Restricted }
```

- **Kinds**: `kv`, `log`, `semantic`, `graph`, `artifact`.
- **Classifications**: `Public`, `Internal`, `Confidential`, `Restricted`.

### Memory groups

Principals (`agent` and `actor`) never access `memory` directly; they bind one or more `memory_group`s:

```aorg
memory_group SupportContext {
  SupportPolicy: read
  FaqLessons: read | propose
}

memory_group GovernanceOps {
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

Declares a human governance authority with an SLA duration and deterministic timeout action.

```aorg
role Manager {
  sla: 4h on_timeout -> expire
}

role VPFinance {
  sla: 30m on_timeout -> escalate(CFO)
}

role CFO {
  sla: 24h on_timeout -> expire
}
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
- `deny classification(<Class>) ~> external`: Prevents any agent that can read `<Class>` memory from emitting messages directly to `External` without passing through a declassifying actor (`AORG003`).
