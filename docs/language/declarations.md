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
    sla: 2h on_timeout -> default_reject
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
msg ApprovalGranted(order_id: Id, role: Str, payload_hash: Hash)
```

When an actor handles `ApprovalGranted`, declare `msg ApprovalGranted(<key_field>: Id, role: Str, payload_hash: Hash)` matching the actor's `keyed_by` field name.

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

Declares a pure host-implemented leaf function with an optional `ensures` postcondition.

```aorg
extern fn calc_refund(captured: Int, days_used: Int) -> Int
  ensures result >= 0 && result <= captured
```

- Inside `ensures`, `result` refers to the return value and all parameter names are in scope.
- During verification, `OrgModelChecker` explores candidate return values satisfying `ensures`.
- At runtime, `OrgStepKernel` evaluates `ensures` after invoking the host function; a violation rolls back the actor's copy-on-write state draft and returns `ContractViolation("ENSURES_VIOLATION")`.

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
  sla: 4h on_timeout -> default_reject
}

role VPFinance {
  sla: 30m on_timeout -> escalate(CFO)
}

role CFO {
  sla: 24h on_timeout -> default_reject
}
```

- Duration units: `s` (seconds), `m` (minutes), `h` (hours), `d` (days).
- Timeout actions: `default_reject` or `escalate(<TargetRole>)`.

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
