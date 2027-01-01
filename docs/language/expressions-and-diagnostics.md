---
title: Expressions, Operators & Diagnostics
description: .aorg expression precedence, built-in evaluation rules, and AORG001-AORG038 static analyzer diagnostic index.
---

# Expressions, operators, and diagnostic codes

This page covers expression precedence, runtime evaluation and static diagnostics. Syntax errors, invalid action calls, and incomplete `match` expressions are rejected before static analysis.

---

## Operator precedence and associativity

Listed from **lowest** precedence (binds loosest) to **highest** precedence (binds tightest):

| Level | Operators | Associativity | Operand types | Result type |
| :---: | :--- | :---: | :--- | :--- |
| 1 (lowest) | `implies` | Right | `Bool`, `Bool` | `Bool` (`!a \|\| b`) |
| 2 | `\|\|` | Left | `Bool`, `Bool` | `Bool` (short-circuit) |
| 3 | `&&` | Left | `Bool`, `Bool` | `Bool` (short-circuit) |
| 4 | `==`, `!=`, `<`, `<=`, `>`, `>=`, `in`, `subset_of` | Left | Scalars / `Set<T>` / `List<T>` | `Bool` |
| 5 | `+`, `-` | Left | `Int` / `Float` | `Int` (if both `Int`, checked) or `Float` |
| 6 | `!`, unary `-` | Right (prefix) | `Bool` for `!`; numeric for `-` | Boolean or numeric |
| 7 | `.` (member access) | Left | Record / `Judgment` / Message | Field value |
| 8 (highest) | `( ... )`, `{ ... }`, literals, identifiers, calls, `tunable(...)` | Primary | - | Value |

### Nesting limits

The .NET parser accepts up to 200 levels of recursive syntax, including
grouping parentheses. Actor branches have a separate limit of 24 levels.
Each `else if` and each successive `match` arm adds a branch level.
The same branch limit applies after action expansion. During expansion,
the parser allows up to 64 nested action calls and branch blocks combined.

The parser also checks the depth of the expression tree so it can fit in
the JSON representation used for verification. A long chain of operators
can reach this limit even without parentheses. Split the expression into
smaller steps if the diagnostic mentions the IR depth limit.

### Equality and set operator semantics

- `==` and `!=`: Compare booleans, numeric values across `Int`/`Float` numerically (`5 == 5.0` is `true`), sets by element equality, and strings/enums by ordinal equality.
- `in`: tests membership in a set or list using the string representation of each member.
- `subset_of`: tests whether every member of the left set or list occurs in the right set or list. Order and duplicates do not matter.
- `len`, `size`, and `count` count UTF-16 code units for strings and elements for sets and lists.
- `is_empty(x)` / `non_empty(x)`: Test whether a set has zero (or nonzero) elements, or whether a string is empty (or non-empty).
- Integer `+` and `-` use checked arithmetic (`OverflowException` on overflow); non-numeric operands to `<`, `<=`, `>`, `>=`, `+`, `-` raise an error.

---

## Static diagnostic code index (`AORG001`-`AORG038`)

All codes below are emitted by `StaticAnalyzer.Analyze` (`src/core/AutoOrg.Core/StaticAnalyzer.cs`) during `aorg verify`, `aorg build`, `aorg diff`, and live in VS Code via `aorg lsp`.

| Code | Severity | Category | Trigger condition | How to fix |
| :--- | :---: | :--- | :--- | :--- |
| `AORG001` | ERROR | Policy | An `agent` binds a tool forbidden by `deny agent(*) -> tool(T)`. | Remove `T` from `agent.tools` and route requests through a gating `actor`. |
| `AORG002` | WARNING | Policy | An `agent` directly binds an `irreversible` tool without a policy blocking it. | Interpose a deterministic `actor` gate and add `deny agent(*) -> tool(T)`. |
| `AORG003` | ERROR | Taint | Memory with a classification blocked by `deny classification(C) ~> external` can reach `External` or an `irreversible` tool on an `agent` directly or transitively across untrusted agent `emits` (accepted by `receives`) or shared writable (`write`) memory channels without passing through a declassifying `actor`. | Interpose a declassifying `actor`, attenuate shared memory bindings (e.g. `Group(read)` or quarantined `propose`), or remove external `emits` / `irreversible` tools from tainted agents. |
| `AORG010` | ERROR | Decision | A `first` or `unique` decision table leaves at least one input/tunable combination unmatched. | Add a final `else => ...` to `first` or cover the missing inputs explicitly. |
| `AORG011` | ERROR | Decision | A `unique` decision table has overlapping rows matching the same input/tunable point. | Make conditions mutually exclusive or switch to `first`. |
| `AORG012` | ERROR | Two-phase | An `actor` binds a return value (`let r = call T.op(...)`) from an `irreversible` tool. | Call `T.op(...)` without `let r =` so it executes in the post-commit durable outbox. |
| `AORG013` | ERROR | Tooling | An `actor` calls an undeclared operation on a declared tool. | Add its signature, e.g. `lookup(id: Id) -> Str`, inside the tool body. |
| `AORG014` | ERROR | Tooling | An `actor` calls a tool operation with the wrong number of arguments. | Pass the exact parameter count declared by the operation. |
| `AORG015` | ERROR | Skills | An `agent` references an undeclared skill in `skills S`. | Declare `skill S { source: "..." }` or fix the typo. |
| `AORG016` | ERROR | Tooling | An `agent` binds or an `actor` calls an undeclared tool. | Declare a tool with the correct effect class, e.g. `readonly tool T { ... }`, or fix the qualified name. |
| `AORG017` | WARNING | Skills | A resolved skill file contains a suspicious prompt-injection phrase (`ignore previous instructions`, `exfiltrate`, `\| sh`, `\| bash`). | Audit and sanitize the skill markdown before sealing `OrgBundle`. |
| `AORG018` | ERROR | Learn | A `learn` block has empty `targets` or targets a key that is not a declared `tunable(default, min..max)`. | Reference valid `"<DecisionName>#<idx>"` tunable keys declared in the spec. |
| `AORG019` | ERROR | Learn | A `learn` evaluator omits `frozen("path")`, uses an empty path, or points to a writable org `memory` store (anti-wireheading). | Set `evaluator: frozen("./eval/golden.jsonl")` pointing to a static dataset file. |
| `AORG020` | ERROR | Learn | A `learn` block sets `step_size <= 0` or specifies an undeclared `require_approval` role. | Use a positive finite `step_size` and a declared `role` name. |
| `AORG021` | ERROR | Memory | An `actor` executes `curate <Mem>(...)` without a `curate` permission grant on `<Mem>` in its `memory` grants. | Grant `<Mem>: read \| curate` in a `group` bound to the actor. |
| `AORG022` | ERROR | Budget | A `budget` declares no positive cap, a non-positive/non-finite cap, an invalid `on_exceeded` action, or an undeclared escalation role. | Provide at least one positive cap and set `on_exceeded: halt` or `escalate(<DeclaredRole>)`. |
| `AORG023` | ERROR | Domain | A `domain` exports/imports an undeclared `msg`, declares an `assume` tag not guaranteed by any peer domain (self-discharge is rejected), lists an actor under `agents:` or an agent under `actors:`, or an actor and an agent share a name. | Declare all interface messages, ensure a distinct peer domain declares the matching `guarantee`, list each member under its own kind, and give actors and agents distinct names. |
| `AORG024` | ERROR | Domain | A `domain` exports an undeclared memory store or exports a `Restricted` memory store across domain boundaries. | Keep `Restricted` memory internal to its owning domain. |
| `AORG025` | ERROR | Migration | A `migrate` block has an empty `from` version, references an undeclared actor or state field, duplicates a target field op, or drops a field that still exists in the new actor state. | Align `map`, `init`, and `drop` operations with the exact v1 and v2 actor state declarations. |
| `AORG026` | ERROR | Actor | A `stateless actor` declares mutable `state` fields, `[field: Type]`, `stash_until`, timers (`timer` / `cancel timer` / `on timer`), or durable reminders (`reminder` / `cancel reminder` / `on reminder`). | Remove stateful/keyed/timer/reminder constructs or drop the `stateless` modifier. |
| `AORG027` | ERROR | Timer | `timer` or `cancel timer` references an undeclared `on timer <name>` handler, or specifies an invalid duration literal. | Declare `on timer <name> { ... }` on the actor and use a valid duration (`ms`, `s`, `m`, `h`, `d`). |
| `AORG028` | ERROR | Reminder | `reminder` or `cancel reminder` references an undeclared `on reminder <name>` handler, or specifies an invalid duration literal. | Declare `on reminder <name> { ... }` on the actor and use a valid duration (`ms`, `s`, `m`, `h`, `d`). |
| `AORG029` | ERROR | Timer/Reminder | An `on timer` or `on reminder` handler uses `stash_until`. | Replace `stash_until` with a `require` guard inside timer and reminder tick handlers. |
| `AORG030` | ERROR | Proof reference | A proof names an unknown actor, field, identifier or function, calls a built-in with the wrong arity, or an `input` names an undeclared message or target. A conservation claim must have a unique name, at least one actor term and unambiguous `Int` fields. | Check the [names in scope](/language/verification-and-enterprise#clauses-inside-verify) at the reported location. Quote string literals. |
| `AORG031` | ERROR | Verification | A response or ordering property uses invalid references, predicates, bounds or matching fields, or a verify block or property has an invalid or duplicate name. | Check the [temporal clauses](/language/verification-and-enterprise#recurring-progress-and-ordering), and use unique verify block names and unique property names within each block. |
| `AORG032` | ERROR | Role | A timeout action is unknown, or a timeout or handler escalation refers to an undeclared role. | Use `timeout expire` or escalate to a declared role. |
| `AORG033` | ERROR | Task | An actor or agent tries to emit a task response. | Use `assign` and let the role respond through the task broker. |
| `AORG034` | ERROR | File | A `File` value is accessed through an unknown member. | Use a declared file descriptor field such as `size_bytes`. |
| `AORG035` | ERROR | Message | An actor emits an undeclared message, passes the wrong number of arguments, or emits to an undeclared target. | Use a declared `msg` and its exact field count, and send to a declared actor, agent, or `External`. |
| `AORG036` | ERROR | Memory | An actor appends to or curates undeclared memory. | Declare the memory store or correct its name. |
| `AORG037` | WARNING | Verification | An actor `invariant` reads the built-in `<var>.escalated` view. The verifier checks it, but the runtime's live invariant guard does not enforce it. | Expected when the invariant relates state to escalation. To enforce it at runtime, track escalation in a declared state field. |
| `AORG038` | ERROR | State | An `actor` uses `+=` on a state field that is not a `Set<T>`. | `+=` only adds to a set. For a number write `total = total + n`. |
