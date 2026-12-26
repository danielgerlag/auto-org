---
name: auto-org-author
description: Author formally verifiable Autonomous Organization Language (.aorg) specifications. USE FOR designing multi-agent/actor organizations with System-1 neural judges, deterministic decisions, memory compartments, human roles, policies, durable reminders, and formal verification invariants.
---

# `auto-org` Authoring Skill (`.aorg` Grammar & Rules)

> **Core Principle:** *"Judges Assess, Agents Synthesize, Decisions Govern, Actors Execute. Prompting is Advice; Topology is Law."*

## Architectural Heuristics
1. **Separate Judgment from Authority:** Never bind an `irreversible` tool to an `agent`. Enforce `policy NoPayouts { deny agent(*) -> tool(Bank) }` and invoke it inside a deterministic `actor` (which executes it in the post-commit durable outbox).
2. **No Return Binding on Irreversible Tools:** Calling an `irreversible` tool inside an actor MUST be fire-and-forget (`call Tool.op(arg)`), NEVER `let r = call Tool.op(arg)` (statically rejected by `AORG012`).
3. **Avoid Parallel Fan-Out Races:** If an actor may receive messages before initialization completes, put `stash_until initialized` at the top of the handler so out-of-order messages replay cleanly instead of dropping.
4. **Quarantine Shared Learning:** Give worker `agent`s `propose` (not `write`) on shared `semantic` memories so unverified lessons stay staged until curated.
5. **Make Deadlines Explicit:** `role Manager` needs no SLA. For time-limited work use `role Manager sla 4h timeout expire` or `role Manager sla 4h timeout escalate(BackupRole)`. For actor-level schedules, use ephemeral `timer` only for best-effort pings and durable `reminder` for anything required by a `temporal` liveness proof.
6. **Complete Decisions:** `unique` must partition all inputs with zero overlap. For an ordered `first` table, prefer a final `else => ...`. Only `first` allows `else`. Begin each row on a new line, especially before `(` or unary `-`. A protocol delegate receives the same parameters unchanged; `vetoers` and `consult` are not automatically included in the approver set.
7. **Reuse Libraries Before Hand-Writing Tools:** Import pre-generated starter libraries from `libs/` (`playwright`, `stripe`, `google-ads`, `hubspot`, `github`) with `import "../../libs/<tool>/<tool>.aorg" as <alias>`, or generate one from any live MCP server with `aorg mcp import`. Any `policy` rules inside an aliased library automatically qualify their referenced tool names.

## Example Organization

Put any `import` directives before the `org` or `lib` header. Both headers apply to the rest of the file without outer braces.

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

## Optional Capabilities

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
- **Types:** Scalars `Id`, `Hash`, `Str`, `Int`, `Float`, `Bool`, `Role`, `File`, plus `Option<T>`, `List<T>`, `Set<T>`, and declared `enum`s.
- **Agent Capabilities:** Omit empty clauses. Use comma-separated lists (`memory G(read), H`, `tools T(op1, op2), U.lookup`, `skills S`, `emits M -> A | B, N -> C`). The final quoted string is the directive. Tool effects are `pure`, `readonly`, `sandboxed`, and `irreversible`.
- **Actor Modifiers:** `stateless actor` executes without actor-store persistence or locks (cannot declare `state`, `[key]`, `stash_until`, timers, or reminders; `AORG026`). `reentrant actor` or `reentrant on` releases the per-key lock across pre-commit `judge`/`call`/`extern` awaits and rebases on resume.
- **Handlers, Emit, `stash_until` & Fan-Out:** `on Claim { amount: usd } from Employee` binds an alias; `on m: Claim from Employee` binds the whole message. Match the exact sender in `from` (for multi-hop flows where `Router` forwards to `EnrichActor`, `EnrichActor` must declare `on e: RawEvent from Router`, not `from External`). Put `stash_until initialized` **inside** the `on ... { ... }` handler body (never at the actor top level). Always emit to actor/agent names without brackets: `emit Msg(id, x) -> TargetActor` (never `TargetActor[id]`, never `spawn` or `parallel`). For parallel fan-out, list comma-separated targets on one statement: `emit OrderCtx(id, x) -> CheckActor, SettleActor`. Local `action` bodies expand in the invoking turn (no recursion) and must be called with `do my_action(args)` (never bare `my_action(args)`).
- **Timers & Reminders:** Schedule `timer Ping after 1m` (ephemeral; may drop on crash) or `reminder Check after 1h every 2h` (durable; survives restarts and supports `temporal` liveness) with matching `on timer Ping` / `on reminder Check` handlers and `cancel timer` / `cancel reminder` (cannot use `stash_until` inside tick handlers; `AORG029`).
- **Decisions & State:** Nonempty `first` and `unique` tables with bare symbolic results infer a closed enum (`RouteResult` above); if rows return `Int`, `Str`, `Bool`, or `Float`, you MUST write an explicit return type (`decision Tier(x: Int) -> Int first { ... }`). Other modes include `collect`, `utility`, and `protocol(daci | signoff | consent | quorum_vote)`. Call decisions directly in expressions. Exhaustively `match` enum results. Infer state types only from unambiguous literals.
- **Agent Clauses:** Every `emits` entry MUST include `-> Target` (`emits Draft -> GateActor`, or `emits A -> X | Y, B -> Z`). Never put `emits` inside an `actor` declaration.
- **Tasks & Approvals:** Use `approval` for built-in `approved: Bool` and `authorizes when approved`. For a custom response use `task Review(id: Id) { prompt "Review" response { accepted: Bool } authorizes when accepted }`. Assign to one role or a set of roles. Bind all scalar arguments with `for Tool.op(...)` (only `Id`, `Str`, `Hash`, `Int`, `Bool` params; otherwise use `on_hash expr`). A response message (`on sig: ApproveClaim from Manager`) exposes ONLY `sig.role`, `sig.principal`, `sig.hash`, `sig.approved`, and declared response fields, NOT the approval's input parameters (save values like `pending` in actor `state` before `assign`). Handle expiry with `on timeout t: Review`.
- **Verify Blocks (`invariant`, `effect`, `temporal`):**
  - Actor invariants (use only actor `state` fields, never handler vars like `sig`): `for Gate { invariant Name: <expr> }`
  - Tool effect invariants (ONLY `irreversible tool` operations `Tool.op`, NEVER `emit` or message names): `effect Bank.pay from Gate { invariant Name: <expr>; at_most_once Name by id }`
  - Temporal liveness (uses `:` colon, NEVER `{ ... }` braces): `temporal AllSettle: eventually forall s in SettleActor: s.settled`
  - Keep `bounds` minimal to prevent `MaxMailboxes` overflow: one `Id` (`Id: {"ID1"}`), `max_world_inputs_per_key: 1`, `max_mailboxes: 4`, and small boundary sets for `Int` thresholds (e.g., `amount: {100, 900}`); `Str` fields default automatically.
- **Common Mistakes:**
  - `+=` only adds to a `Set`. For numbers write `total = total + n` (`AORG038`). Sets can't lose members; to track removal, keep one actor per item with a status field.
  - `if` is a statement, never a value: use `min`/`max`, a `decision`, or assign in each branch. An actor has exactly one key; combine two into one `Id` field.
  - `from` names one sender. When `assign` asks several roles, write one handler per role.
  - `approved_by(Role)` holds only in the turn that receives that role's answer, and only for the exact arguments bound with `for Tool.op(...)`. When two people must agree, prove each sign-off with actor `state` invariants and have the last answer trigger the tool.
  - A role without an `sla` still expires after the host's default time. Handle `on timeout` or the work can wait forever.
- **Starter Libraries (`libs/`):** When importing `libs/stripe/stripe.aorg` (`as stripe`) or `libs/github/github.aorg` (`as gh`), match exact signatures (e.g., `stripe.StripeIrreversible.create_refund(payment_intent, amount_cents, reason)` takes 3 args; `gh.GitHubIrreversible.delete_file(owner, repo, path, message, branch, sha)` takes 6 args). Remote `github:` / `https:` imports and skills are pinned into `aorg.lock` via `aorg fetch`.
- **Expressions, Judges & Permissions:** Supports `&&`, `||`, `!`, `implies`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `+`, `-` (checked), `in`, `subset_of`, `len`/`size`/`count`, `min`/`max`, `is_empty(x)`, `non_empty(x)`, and `if ... else if ... else`. `judge` outputs: `noul` is `Float` in `[0.0, 1.0]`, `choice` has `.value`/`.confidence`, `score` has `.score`/`.confidence`; enum comparisons use bare identifiers (`risk == High`). `group` modes: `read`, `append`, `propose`, `write`, `curate`. Enterprise blocks: `assurance`, `budget`, `domain ... from`, `conservation`, `learn`, `migrate`, `world`.

## Verification Checklist
1. Format: `aorg fmt file.aorg` (and `aorg fmt file.aorg --check` in CI).
2. Verify bounded safety, coverage, and vacuity: `aorg verify file.aorg --fail-on-vacuity` (add `--refine-domains` to harvest SMT boundary values, or `--emit-test <dir>` to export runnable counterexample tests).
3. Prove unbounded safety when an SMT solver is available: `aorg prove file.aorg` (use `--apply` to surface suggested strengthening lemmas).
4. Check invariant strength and policy impact: `aorg discover file.aorg`, `aorg mutate file.aorg`, and `aorg diff old.aorg new.aorg --impact`.
