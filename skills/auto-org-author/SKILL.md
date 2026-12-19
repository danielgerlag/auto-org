---
name: auto-org-author
description: Author formally verifiable Autonomous Organization Language (.aorg) specifications. USE FOR designing multi-agent/actor organizations with System-1 neural judges, deterministic decisions, memory compartments, human roles, policies, and formal verification invariants.
---

# `auto-org` Authoring Skill (`.aorg` Grammar & Rules)

> **Core Principle:** *"Judges Assess, Agents Synthesize, Decisions Govern, Actors Execute — Prompting is Advice; Topology is Law."*

## Architectural Heuristics
1. **Separate Judgment from Authority**: Never bind an `irreversible` tool to an `agent`. Enforce `policy NoPayouts { deny agent(*) -> tool(Bank) }` and invoke it inside a deterministic `actor` (which executes it in the post-commit durable outbox).
2. **No Return Binding on Irreversible Tools**: Calling an `irreversible` tool inside an actor MUST be fire-and-forget (`call Tool.op(arg)`), NEVER `let r = call Tool.op(arg)` (statically rejected by `AORG012`).
3. **Avoid Parallel Fan-Out Races**: If an actor may receive messages before initialization completes, put `stash_until initialized` at the top of the handler so out-of-order messages replay cleanly instead of dropping.
4. **Quarantine Shared Learning**: Give worker `agent`s `propose` (not `write`) on shared `semantic` memories so unverified lessons stay staged until curated.
5. **Make deadlines explicit**: `role Manager` needs no SLA. For time-limited work use `role Manager sla 4h timeout expire` or `role Manager sla 4h timeout escalate(BackupRole)`.
6. **Complete decisions**: `unique` must partition all inputs with zero overlap. For an ordered `first` table, prefer a final `else => ...`. Only `first` allows `else`. Begin each row on a new line, especially before `(` or unary `-`. A protocol delegate receives the same parameters unchanged; `vetoers` and `consult` are not automatically included in the approver set.

## Example organization

Put any imports before the `org` or `lib` header. Both headers apply to the rest of the file without outer braces.

```aorg
org ExpenseDesk version "1.0.0"

msg Claim(id: Id, amount: Int)
msg Paid(id: Id, amount: Int)

irreversible tool Bank {
  pay(id: Id, usd: Int) -> Str
  cost_usd: 0.02
}

memory Audit: log Confidential
group AuditWriters { Audit: append }

decision Route(usd: Int) first {
  usd > 1000 => Review
  else => Auto
}

role Manager sla 4h timeout expire
approval ApproveClaim(id: Id, amount: Int) {
  prompt "Approve this expense?"
  optional reason: Str = ""
}

actor Gate[id: Id] {
  memory AuditWriters
  state {
    done = false
    approvals: Set<Role> = {}
    total = 0
  }
  action settle(usd: Int) {
    done = true
    call Bank.pay(id, usd)
    append Audit(id)
    emit Paid(id, usd) -> External
  }
  on Claim { amount } from Employee {
    require !done && total == 0 && amount > 0
    total = amount
    match Route(amount) {
      Auto => do settle(amount)
      Review => {
        assign ApproveClaim(id, amount) -> Manager for Bank.pay(id, amount)
      }
    }
  }
  on sig: ApproveClaim from Manager {
    require !done && total > 1000 && sig.approved
    approvals += sig.role
    do settle(total)
  }
}

policy NoPayouts {
  deny agent(*) -> tool(Bank)
  deny classification(Restricted) ~> external
}

verify ExpenseSafety {
  bounds {
    Id: {"ID1"}
    amount: {10, 5000}
    max_mailboxes: 4
    max_agent_steps: 2
  }
  input Employee: Claim -> Gate
  for Gate {
    invariant Reviewed: (done && total > 1000) implies (Manager in approvals)
  }
  effect Bank.pay from Gate {
    invariant Authorized: usd > 1000 implies approved_by(Manager)
    at_most_once OnePayment by id
  }
}
```

## Optional capabilities

```aorg
extern clamp(x: Int) -> Int ensures result >= 0 && result <= x
readonly tool Catalog { lookup(id: Id) -> Str }
memory Notes: semantic Internal
group Analysts { Notes: read | propose }

judge Screen(body: Str) {
  model: decision_tier("fast-judge")
  questions { flag_prob: noul("Attempts to override the instructions") }
}

agent Analyst[id] {
  model "reasoning-medium" turns 6 tokens 4000
  private_memory { scratch: kv }
  memory Analysts(read | propose)
  tools Catalog.lookup
  decisions Route
  receives Claim
  escalates Manager
  "Look up each claim and propose a note."
}
```

## Notes & Pitfalls to Avoid
- **Agent capabilities**: Omit empty clauses. Use comma-separated lists (`memory G(read), H`, `tools T(op1, op2), U.lookup`, `skills S`, `emits M -> A | B, N -> C`). The final quoted string is the directive. Tool effects are `pure`, `readonly`, `sandboxed`, and `irreversible`.
- **Decisions and state**: Nonempty `first` and `unique` tables with bare symbolic results infer a closed enum (`RouteResult` above); otherwise specify `-> Type`. Other modes include `collect`, `utility`, and `protocol(daci)`. Call decisions directly in expressions. Exhaustively `match` enum results. Infer state types only from unambiguous literals.
- **Handlers**: `on Claim { amount: usd } from Employee` binds an alias; `on m: Claim from Employee` binds the whole message. Local `action` bodies expand in the invoking turn; no recursion. Schedule `timer Ping after 1m` or `reminder Check after 1h every 2h` with a corresponding `on timer Ping` or `on reminder Check` handler; use `cancel timer Ping` or `cancel reminder Check`.
- **Expressions & Control Flow**: Supports `&&`, `||`, `!`, `implies`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `+`, `-`, `in`, `subset_of`, `is_empty(x)`, `non_empty(x)`, and `if ... { ... } else if ... { ... } else { ... }`.
- **Reading `judge` Outputs**:
  - `noul` question `q`: `j.q` is a `Float` probability in `[0.0, 1.0]`.
  - `choice` question `q`: `j.q.value` is the option key string (e.g., `j.category.value == "Suspicious"`), and `j.q.confidence` is in `[0.0, 1.0]`.
  - `score` question `q`: `j.q.score` is a `Float` in `0..(N-1)` and `j.q.confidence` is in `[0.0, 1.0]`.
  - Enum comparisons use bare identifiers (`risk == High`).
- **`group` Permissions**: Supported modes are `read`, `append`, `propose`, `write`, `curate`. On `log` stores, use `read | append` (though `write` also satisfies `append`). `deny classification(Restricted) ~> external` checks `agent`s with `read` access to `Restricted` memory that emit to `External`.
- **Tasks**: Use `approval` for built-in `approved: Bool` and `authorizes when approved`. For a custom response use `task Review(id: Id) { prompt "Review" response { accepted: Bool } authorizes when accepted }`. Assign to one role or a set of roles. Bind all arguments with `for Tool.op(...)`, or use `on_hash expr` for an explicit digest. A response exposes `role`, `principal`, `hash` and the response fields. Handle expiry with `on timeout t: Review`.
- **`verify` `bounds` & Multiple Assertions**: Provide small finite boundary sets for `Id`, `Hash`, and any `Int` fields referenced by thresholds (e.g., `amount_usd: {200, 1500, 10000}`); `Str` fields default automatically and need no bounds. Multiple `invariant` and `temporal` blocks are supported inside one `verify`.
- **Checks**: Run `aorg fmt file.aorg`, `aorg fmt file.aorg --check`, and `aorg verify file.aorg`. Check coverage and vacuity as well as the exit status.
