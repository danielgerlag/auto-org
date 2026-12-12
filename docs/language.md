---
title: Language Reference
description: Complete .aorg DSL syntax and semantics reference.
---

# `.aorg` language reference

Every `.aorg` file defines a single `org` block containing strongly typed declarations for messages, tools, memories, judges, decisions, agents, actors, roles, and policies. Semicolons are omitted, and both blocks and set literals use `{ ... }`.

---

## 1. Types, enums, and messages (`enum`, `msg`)

Built-in scalar types: `Id`, `Hash`, `Str`, `Int`, `Float`, `Bool`, `Judgment`, and `Set<Role>`.

```aorg
enum RiskLevel { Low, High }

msg InboundIssue(task_id: Id, body: Str)
msg ApprovalGranted(task_id: Id, role: Str, payload_hash: Hash)
```

> Note: Declare `msg ApprovalGranted(<key_field>: Id, role: Str, payload_hash: Hash)` using the same `<key_field>` name as your actor's `keyed_by` field.

---

## 2. Typed tools and effect classes (`tool`)

Every external tool declares its side-effect class and typed `op` signatures:

| Effect class | Execution phase in `OrgStepKernel` | Allowed on `agent`? |
| :--- | :--- | :--- |
| `pure` / `read_only` | Pre-commit (safe to discard draft on rollback) | Yes |
| `sandboxed_mutating` | Pre-commit (isolated workspace / test container) | Yes |
| `external_irreversible` | Post-commit durable outbox only (deterministic `IdempotencyKey`) | Discouraged; block with `policy` |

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

Binding a return value from an `external_irreversible` tool (`let r = call PaymentApi.issue_refund(...)`) fails static analysis with `AORG012`. That prevents irreversible side effects from running before state commits.

---

## 3. Contract-checked leaf hooks (`extern fn ... ensures`)

For imperative math or host-side parsing that does not belong in `.aorg`, declare a typed `extern fn` with an `ensures` postcondition:

```aorg
extern fn calc_refund(captured: Int, days_used: Int) -> Int
  ensures result >= 0 && result <= captured
```

- **At verification time.** The verifier explores return values that satisfy `ensures`.
- **At runtime.** `OrgStepKernel` checks `ensures` against the Plane 3 return value before resuming the turn. If the check fails, the kernel returns `ContractViolation("ENSURES_VIOLATION")` and rolls back the copy-on-write state draft.

---

## 4. Compartmentalized memories (`memory`, `memory_group`)

Storage kinds: `kv`, `log`, `semantic`, `graph`, `artifact`.
Sensitivity classifications: `Public`, `Internal`, `Confidential`, `Restricted`.

```aorg
memory SupportPolicy : artifact { classification: Internal }
memory FaqLessons    : semantic { classification: Internal }
memory AuditLog      : log      { classification: Confidential }

memory_group SupportContext {
  SupportPolicy: read
  FaqLessons: read | propose    // Writes go to staging quarantine until curated
}
```

Permission modes: `read`, `append`, `propose`, `write`, `curate`.

---

## 5. System-1 neural judges (`judge`)

Non-generative decision models (`Microsoft Decision 1.1`, OpenAI Decisions API, TypeSafe Jev, or calibrated single-digit `logprobs`) answer questions in parallel and return calibrated probabilities:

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

## 6. Deterministic decisions (`decision`)

### Mode A: rule table (`by table(unique | first | collect)`) and `tunable`
```aorg
decision TriageRoute(j: Judgment) -> Str by table(first) {
  when j.prompt_injection >= tunable(0.60, 0.45..0.85) => "DropInjection"
  when true                                            => "Handle"
}
```

### Mode B: multi-objective utility (`by utility`)
```aorg
decision RankBrief(arr: Int, margin: Int, weeks: Int) -> Float by utility {
  require margin >= 65
  maximize + 0.60 * linear(arr, 0..1000) + 0.40 * linear(margin, 65..95) - 0.20 * linear(weeks, 1..52)
}
```
Violating any `require` constraint returns `-1.0`. Otherwise, the decision returns the weighted, clamped normalized score.

### Mode C: governance protocol (`by protocol(daci)`)
```aorg
decision ApproveDeal(high_val: Bool, custom_legal: Bool) -> Set<Role> by protocol(daci) {
  approvers: decide RequiredRoles(high_val, custom_legal)
  vetoers: {GeneralCounsel}
}
```

---

## 7. Agents, actors, roles, policies, and verification

```aorg
role Manager { sla: 4h on_timeout -> default_reject }

agent SupportAgent thread_by(session_id) { // Optional: omit `thread_by` for a fresh thread on each invocation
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
    stash_until initialized          // Defers out-of-order messages instead of dropping them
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
