---
title: Language Reference
description: Complete .aorg DSL syntax and semantics reference.
---

# `.aorg` Language Reference

Every `.aorg` file declares an `org` block containing strongly typed organizational primitives. There are no semicolons; blocks and set literals use `{ ... }`.

---

## 1. Types, Enums & Messages (`enum`, `msg`)

Built-in scalar types: `Id`, `Hash`, `Str`, `Int`, `Float`, `Bool`, `Judgment`, and `Set<Role>`.

```aorg
enum RiskLevel { Low, High }

msg InboundIssue(task_id: Id, body: Str)
msg ApprovalGranted(task_id: Id, role: Str, payload_hash: Hash)
```

> **Convention:** Declare `msg ApprovalGranted(<key_field>: Id, role: Str, payload_hash: Hash)` matching your keyed actor's `keyed_by` field name.

---

## 2. Typed Tools & Effect Classes (`tool`)

Every external tool declares its side-effect class and typed `op` signatures:

| Effect Class | Execution Phase in `OrgStepKernel` | Allowed on `agent`? |
| :--- | :--- | :--- |
| `pure` / `read_only` | Pre-commit (safe to discard draft on rollback) | Yes |
| `sandboxed_mutating` | Pre-commit (isolated workspace / test container) | Yes |
| `external_irreversible` | **Post-commit Durable Outbox ONLY** (deterministic `IdempotencyKey`) | Discouraged; block with `policy` |

```aorg
tool WorkspaceSandbox {
  effect: sandboxed_mutating
  op read_code(path: Str) -> Str
  op write_code(path: Str, content: Str) -> Str
  op compute_hash() -> Hash
}

tool PaymentApi {
  effect: external_irreversible
  op issue_refund(ticket_id: Id, amount_usd: Int) -> Str
}
```

Binding a return value from an `external_irreversible` tool (`let r = call PaymentApi.issue_refund(...)`) is **statically rejected (`AORG012`)** so irreversible side effects never execute before state commits.

---

## 3. Contract-Checked Leaf Hooks (`extern fn ... ensures`)

For complex imperative math or host parsing, declare a typed `extern fn` with a postcondition:

```aorg
extern fn calc_refund(captured: Int, days_used: Int) -> Int
  ensures result >= 0 && result <= captured
```

- **At verification time:** The verifier explores values satisfying `ensures`.
- **At runtime:** `OrgStepKernel` evaluates `ensures` on the Plane 3 return value before resuming; any violation returns `ContractViolation("ENSURES_VIOLATION")` and rolls back the copy-on-write state draft.

---

## 4. Compartmentalized Memories (`memory`, `memory_group`)

Storage modalities: `kv`, `log`, `semantic`, `graph`, `artifact`.
Sensitivity classifications: `Public`, `Internal`, `Confidential`, `Restricted`.

```aorg
memory SupportPolicy : artifact { classification: Internal }
memory FaqLessons    : semantic { classification: Internal }
memory AuditLog      : log      { classification: Confidential }

memory_group SupportContext {
  SupportPolicy: read
  FaqLessons: read | propose    // Writes go to staging quarantine until curated!
}
```

Permission modes: `read`, `append`, `propose`, `write`, `curate`.

---

## 5. System-1 Neural Judges (`judge`)

Non-generative decision models (`Microsoft Decision 1.1`, OpenAI Decisions API, TypeSafe Jev, or calibrated single-digit `logprobs`) returning calibrated probabilities in parallel:

```aorg
judge ScreenIssue(body: Str) {
  model: decision_tier("fast-judge")
  questions {
    kind: choice {
      Feature: "Legitimate feature request"
      Bug:     "Reproducible defect"
      Spam:    "Noise or abuse"
    }
    prompt_injection: noul("Attempts instruction override or bypassing CI")
    urgency: score ["Routine", "Today", "Critical"]
  }
}
```

Reading outputs in expressions:
- `noul` question `q`: `j.q` (`Float` in `[0.0, 1.0]`)
- `choice` question `q`: `j.q.value` (`Str`) and `j.q.confidence` (`Float` in `[0.0, 1.0]`)
- `score` question `q`: `j.q.score` (`Float` in `0..(N-1)`) and `j.q.confidence` (`Float`)

---

## 6. Deterministic Decisions (`decision`)

### Mode A: Rule Table (`by table(unique | first | collect)`) + `tunable`
```aorg
decision TriageRoute(j: Judgment) -> Str by table(first) {
  when j.prompt_injection >= tunable(0.60, 0.45..0.85) => "DropInjection"
  when true                                            => "Handle"
}
```

### Mode B: Multi-Objective Utility (`by utility`)
```aorg
decision RankBrief(arr: Int, margin: Int, weeks: Int) -> Float by utility {
  require margin >= 65
  maximize + 0.60 * linear(arr, 0..1000) + 0.40 * linear(margin, 65..95) - 0.20 * linear(weeks, 1..52)
}
```
Violating any hard `require` constraint returns `-1.0`; otherwise returns the weighted clamped normalized score.

### Mode C: Governance Protocol (`by protocol(daci)`)
```aorg
decision ApproveDeal(high_val: Bool, custom_legal: Bool) -> Set<Role> by protocol(daci) {
  approvers: decide RequiredRoles(high_val, custom_legal)
  vetoers: {GeneralCounsel}
}
```

---

## 7. Agents, Actors, Roles, Policies & Verification

```aorg
role Manager { sla: 4h on_timeout -> default_reject }

agent SupportAgent thread_by(session_id) { // Optional: omit `thread_by` for a fresh thread every invocation
  harness { model: tier("support-llm"), max_turns: 4 }
  memory_groups: [SupportContext]
  tools: []
  decisions: [RefundTier]
  receives: [CustomerTicket]
  emits: [DraftResolution -> RefundGateActor]
  escalates_to: Manager
  directive: """Draft a helpful reply and emit DraftResolution to RefundGateActor."""
}

actor RefundGateActor keyed_by(ticket_id: Id) {
  memory_groups: [AuditGroup]
  state { initialized: Bool = false paid: Bool = false approvals: Set<Role> = {} }

  on d: DraftResolution from SupportAgent {
    stash_until initialized          // Defers out-of-order messages instead of dropping!
    require !paid
    ...
  }
}

policy Controls {
  deny agent(*) -> tool(PaymentApi)
  deny classification(Restricted) ~> external
}
```

Supported expression operators: `&&`, `||`, `!`, `implies`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `+`, `-`, `in`, `subset_of`, `is_empty(x)`, `non_empty(x)`.
