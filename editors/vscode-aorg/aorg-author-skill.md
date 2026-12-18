---
name: auto-org-author
description: Author formally verifiable Autonomous Organization Language (.aorg) specifications. USE FOR designing multi-agent/actor organizations with System-1 neural judges, deterministic decisions, memory compartments, human roles, policies, and formal verification invariants.
---

# `auto-org` Authoring Skill (`.aorg` v0.2 Grammar & Rules)

> **Core Principle:** *"Judges Assess, Agents Synthesize, Decisions Govern, Actors Execute — Prompting is Advice; Topology is Law."*

## Architectural Heuristics
1. **Separate Judgment from Authority**: Never bind an `external_irreversible` tool to an `agent`. Always enforce `policy { deny agent(*) -> tool(<IrreversibleTool>) }` and invoke it inside a deterministic `actor` (which executes it in the post-commit durable Outbox).
2. **No Return Binding on Irreversible Tools**: Calling an `external_irreversible` tool inside an actor MUST be fire-and-forget (`call Tool.op(arg)`), NEVER `let r = call Tool.op(arg)` (statically rejected by `AORG012`).
3. **Avoid Parallel Fan-Out Races**: If an actor may receive messages before initialization completes, put `stash_until initialized` at the top of the handler so out-of-order messages replay cleanly instead of dropping.
4. **Quarantine Shared Learning**: Give worker `agent`s `propose` (not `write`) on shared `semantic` memories so unverified lessons stay staged until curated.
5. **Every `role` Declares an SLA**: Always specify `sla: <N>h on_timeout -> expire` or `escalate(<BackupRole>)`.
6. **Complete & Non-Overlapping Decisions**: `table(unique)` must partition 100% of inputs with zero overlap; `table(first)` must end with `when true => ...`.

## Exact `.aorg` Surface Grammar

```aorg
org <OrgName> version "0.1.0" {
  enum <EnumName> { ValA, ValB }
  msg <MsgName>(field1: Id, field2: Str, amount: Int, flag: Bool)

  // Typed external tools (effect: pure | read_only | sandboxed_mutating | external_irreversible)
  tool <ToolName> {
    effect: external_irreversible
    op <op_name>(arg1: Id, arg2: Int) -> Str
  }

  // Optional pure host hook verified by runtime `ensures`
  extern fn <fn_name>(x: Int) -> Int ensures result >= 0 && result <= x

  // Shared memories (kind: kv | log | semantic | graph | artifact; classification: Public | Internal | Confidential | Restricted)
  memory <MemName> : artifact { classification: Internal }
  memory_group <GroupName> {
    <MemName>: read | propose
  }

  // System-1 Neural Judge (question kinds: noul("..."), choice { Key: "desc" }, score ["L0", "L1"])
  judge <JudgeName>(input: Str) {
    model: decision_tier("fast-judge")
    questions {
      flag_prob: noul("Boolean proposition evaluated as calibrated [0..1] probability")
      category: choice { OptA: "Description A", OptB: "Description B" }
    }
  }

  // Pure Deterministic Decisions: table(unique | first | collect), utility, or protocol(daci)
  decision <DecName>(j: Judgment) -> Str by table(first) {
    when j.flag_prob >= tunable(0.65, 0.50..0.85) => "Block"
    when true                                     => "Allow"
  }

  decision <ScoreName>(a: Int, b: Int) -> Float by utility {
    require b >= 10
    maximize + 0.70 * linear(a, 0..1000) - 0.30 * linear(b, 0..100)
  }

  decision <GovName>(x: Bool) -> Set<Role> by protocol(daci) {
    approvers: {Officer}
    vetoers: {Officer}
  }

  role <RoleName> {
    sla: 4h on_timeout -> expire
  }

  role_task ApproveAction(id_field: Id, amount: Int) {
    prompt: "Review and approve action"
    response {
      approved: Bool
      optional reason: Str = ""
    }
    authorizes when approved
  }

  agent <AgentName> thread_by(id_field) {
    harness { model: tier("reasoning-medium"), max_turns: 6 }
    memory_groups: [<GroupName>]
    tools: []
    decisions: [<DecName>]
    receives: [<MsgIn>]
    emits: [<MsgOut> -> <TargetActor>]
    escalates_to: <RoleName>
    directive: """Concise role goal."""
  }

  actor <ActorName> keyed_by(id_field: Id) {
    memory_groups: [<AuditGroup>]
    state {
      done: Bool = false
      approvals: Set<Role> = {}
      total: Int = 0
    }
    on m: <MsgIn> from <Source1> | <Source2> {
      require !done
      // Or: stash_until initialized
      let j = judge <JudgeName>(m.field2)
      let route = decide <DecName>(j)
      let computed = extern <fn_name>(m.amount)
      if route == "Allow" {
        done = true
        total = computed
        call <ToolName>.<op_name>(id_field, total)
        append <AuditMem>(id_field)
        emit <MsgOut>(id_field, total) -> External
      } else {
        assign ApproveAction(id_field, pending_amount) -> {<RoleName>} on_hash id_field
      }
    }
    on sig: ApproveAction from <RoleName> {
      require !done && sig.approved
      approvals += sig.role
      done = true
    }
  }

  policy <PolicyName> {
    deny agent(*) -> tool(<IrreversibleTool>)
    deny classification(Restricted) ~> external
  }

  verify <VerifyName> {
    bounds {
      Id: {"ID1"}
      amount: {10, 5000}
      MaxMailboxes: {4}
      MaxAgentSteps: {2}
    }
    world_emit <ExternalSender> : <MsgIn> -> <ActorName>

    invariant <InvName>:
      always forall a in <ActorName>:
        (a.done && a.total > 1000) implies (<RoleName> in a.approvals)
  }
}
```

## Notes & Pitfalls to Avoid
- **Expressions & Control Flow**: Supports `&&`, `||`, `!`, `implies`, `==`, `!=`, `<`, `<=`, `>`, `>=`, `+`, `-`, `in`, `subset_of`, `is_empty(x)`, `non_empty(x)`, and `if ... { ... } else if ... { ... } else { ... }`.
- **Reading `judge` Outputs**:
  - `noul` question `q`: `j.q` is a `Float` probability in `[0.0, 1.0]`.
  - `choice` question `q`: `j.q.value` is the option key string (e.g., `j.category.value == "Suspicious"`), and `j.q.confidence` is in `[0.0, 1.0]`.
  - `score` question `q`: `j.q.score` is a `Float` in `0..(N-1)` and `j.q.confidence` is in `[0.0, 1.0]`.
  - Enum comparisons use bare identifiers (`risk == High`).
- **`memory_group` Permissions**: Supported modes are `read`, `append`, `propose`, `write`, `curate`. On `log` stores, use `read | append` (though `write` also satisfies `append`). `deny classification(Restricted) ~> external` checks `agent`s with `read` access to `Restricted` memory that emit to `External`.
- **`role_task` & `assign`**: Declare `role_task <TaskName>(ctx...) { prompt: "..." response { ... } [authorizes when <expr>] }` for binary sign-offs (`Bool`), multiple-choice decisions (`enum`), open-ended questions (`Str`), or structured multi-field forms (`optional field: T = <default>`). Assign via `assign <TaskName>(args...) -> {<Role>} [on_hash <expr>]` and handle responses with `on r: <TaskName> from <Role>` (`r.role`, `r.principal`, `r.hash`, plus all response fields) and optional `on timeout [t:] <TaskName>`. `approvals += r.role` adds the role symbol to `Set<Role>`.
- **`thread_by` Agent Sessions**: Add `thread_by(<field>)` to an `agent` declaration to persist and resume multi-turn conversation state keyed by `<field>` across messages (for example, when an actor asks a `role` a clarifying question via `role_task` and routes the answer back to the same agent session).
- **`verify` `bounds` & Multiple Assertions**: Provide small finite boundary sets for `Id`, `Hash`, and any `Int` fields referenced by thresholds (e.g., `amount_usd: {200, 1500, 10000}`); `Str` fields default automatically and need no bounds. Multiple `invariant`, `effect`, and `temporal` blocks are supported inside one `verify`.
- No semicolons; use braces `{ ... }` for blocks and set literals `{RoleA, RoleB}`.
