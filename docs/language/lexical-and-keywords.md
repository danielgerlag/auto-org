---
title: Lexical Grammar, Reserved Words & Types
description: Complete .aorg lexical rules, punctuation tokens, alphabetical reserved word index, and type system.
---

# Lexical grammar, reserved words, and types

This page documents the exact lexer rules implemented in `AorgParser.Tokenize` (`src/core/AutoOrg.Core/AorgParser.cs`) and every keyword recognized by the `.aorg` parser.

## Lexical structure

### Whitespace and comments

- Whitespace (`' '`, `'\t'`, `'\r'`, `'\n'`) separates tokens. Start decision rows on separate lines, particularly when a guard starts with `(` or unary `-`; the newline distinguishes it from a continuation of the previous result.
- Line comments begin with `//` and run to the end of the line. Block comments (`/* ... */`) are not supported.

### Identifiers

Identifiers match `[A-Za-z_][A-Za-z0-9_]*` and are case-sensitive. Qualified identifiers join segments with `.` (for example `Ctrl.PaymentApi` from an aliased import, or `PaymentApi.issue_refund`).

### Literals

| Kind | Syntax | Notes |
| :--- | :--- | :--- |
| Integer | `0`, `42`, `10_000` | Underscores (`_`) inside digit sequences are stripped at lex time. |
| Float | `0.65`, `1_500.50` | Requires at least one digit before and after `.` so `0.50..0.90` lexes cleanly as `0.50`, `..`, `0.90`. |
| Boolean | `true`, `false` | Case-sensitive lowercase literals. |
| String | `"text with \"escapes\""` | Double-quoted single-line string supporting backslash escapes (`\"`, `\\`). |
| Multi-line string | `"""..."""` | Triple-quoted string used for agent instructions and long descriptions; leading and trailing whitespace is trimmed. |
| Duration | `30s`, `15m`, `4h`, `7d` | Used in `role Manager sla 4h timeout expire`, timers and reminders. |
| Set literal | `{}`, `{Manager, SecurityLead}` | Comma-separated expressions enclosed in `{ ... }`. |

### Multi-character and punctuation tokens

The lexer recognizes 11 two-character operator tokens before falling back to single-character symbols:

| Token | Meaning | Where used |
| :--- | :--- | :--- |
| `->` | Return type, message or task target, field rename, or policy edge | `decision ... -> Str`, `emit M(...) -> Target`, `assign T(...) -> Manager`, `map old -> new`, `deny agent(*) -> tool(T)` |
| `=>` | Decision row or match arm separator | `cond => result`, `Auto => do pay(amount)` |
| `~>` | Information-flow taint edge | `deny classification(Restricted) ~> external` |
| `..` | Inclusive range separator | `tunable(0.7, 0.5..0.9)`, `linear(x, 0..100)` |
| `==` | Equality comparison | Expressions |
| `!=` | Inequality comparison | Expressions |
| `<=` | Less than or equal | Expressions |
| `>=` | Greater than or equal | Expressions |
| `&&` | Logical AND (short-circuiting) | Expressions |
| `||` | Logical OR (short-circuiting) | Expressions |
| `+=` | Set union assignment | `approvals += sig.role` |

Single-character delimiters and operators: `{`, `}`, `(`, `)`, `[`, `]`, `,`, `:`, `.`, `;`, `!`, `=`, `<`, `>`, `+`, `-`, `*`, `|`, `#`.

---

## Reserved words and contextual keywords

`.aorg` uses a recursive-descent parser where some words are strictly reserved in expression or top-level positions, while section/field keywords are contextual inside their parent block. Avoid using any word below as a user-defined identifier (`org`, `actor`, `msg`, field, or variable name) so specs stay unambiguous and highlight cleanly in VS Code.

### Top-level declaration keywords

| Keyword | Introduces | Reference |
| :--- | :--- | :--- |
| `actor` | Deterministic state-machine actor (also used inside `migrate`) | [Actors](/language/cognition-and-actors#actors-actor) |
| `agent` | Capability-jailed System-2 LLM agent | [Agents](/language/cognition-and-actors#agents-agent) |
| `approval`, `task` | Binary approval or structured role task | [Tasks and approvals](/language/declarations#tasks-and-approvals-task-approval) |
| `assurance` | Required verification evidence | [Assurance](/language/verification-and-enterprise#assurance-assurance) |
| `budget` | Per-correlation cost, token, and latency caps | [Budgets](/language/verification-and-enterprise#budgets-budget) |
| `decision` | Pure deterministic table, utility, or governance protocol | [Decisions](/language/cognition-and-actors#decisions-decision) |
| `domain` | Inline or file-backed bounded domain module with assume-guarantee interface | [Domains](/language/verification-and-enterprise#domains-domain) |
| `enum` | Closed finite set of named symbolic values | [Enums](/language/declarations#enums-enum) |
| `extern` | Contract-checked leaf function | [Extern functions](/language/declarations#extern-functions-extern) |
| `import` | Local or remote `.aorg` library import before `org`/`lib` header | [Imports and libraries](/language/declarations#imports-and-libraries-import-lib) |
| `judge` | System-1 non-generative neural decision head | [Judges](/language/cognition-and-actors#judges-judge) |
| `learn` | Bounded counterfactual tunable optimization loop | [Learn loops](/language/verification-and-enterprise#learn-loops-learn) |
| `lib` | Reusable library compilation unit | [Imports and libraries](/language/declarations#imports-and-libraries-import-lib) |
| `memory` | Compartmentalized named memory store | [Memory](/language/declarations#memory-and-memory-groups-memory-group) |
| `group` | Named capability bundle granting permissions over memory stores | [Memory](/language/declarations#memory-and-memory-groups-memory-group) |
| `migrate` | Declarative actor state migration plan (`migrate from "<ver>"`) | [State migration](/language/verification-and-enterprise#state-migration-migrate) |
| `msg` | Typed message contract | [Messages](/language/declarations#messages-msg) |
| `org` | Root autonomous organization compilation unit | [Language Index](/language) |
| `policy` | Static security and information-flow firewall rules | [Policies](/language/declarations#policies-policy) |
| `role` | External authority with optional SLA and timeout action | [Roles](/language/declarations#roles-role) |
| `skill` | Reusable markdown procedure attached to agents | [Skills](/language/declarations#skills-skill) |
| `pure`, `readonly`, `sandboxed`, `irreversible` | Effect prefix for a `tool` contract | [Tools](/language/declarations#tools-tool) |
| `verify` | Formal model-checking scenario, bounds, and assertions | [Verification](/language/verification-and-enterprise#verification-verify) |
| `world` | Stochastic arrival and latency simulation profile | [World simulation](/language/verification-and-enterprise#world-simulation-world) |

### Statement, clause, and expression keywords

| Keyword | Role | Context |
| :--- | :--- | :--- |
| `action`, `do` | Declare and invoke a local actor action | `action pay(n: Int) { ... }`, `do pay(amount)` |
| `append` | Post-commit append to a `log` memory store | Actor handler statement |
| `as` | Optional namespace alias | `import "./lib.aorg" as Alias` |
| `by` | Selects a uniqueness key | `at_most_once OnePayment by id` |
| `call` | Invokes a tool operation (`call T.op(...)` or `let x = call T.op(...)`) | Actor handler statement |
| `curate` | Post-commit promotion from memory quarantine (requires `curate` grant) | Actor handler statement |
| `match` | Exhaustive dispatch on an enum | `match D(x) { Auto => do pay(x) Reject => { ... } }` |
| `deny` | Security firewall rule | `policy` |
| `drop` | Drops a removed state field | `migrate { actor ... { drop field } }` |
| `else` | Alternative branch or final fallback | Actor `if` statement or `first` decision |
| `effect`, `at_most_once`, `approved_by` | Check committed operations | `effect Bank.pay from Gate { invariant Authorized: approved_by(Manager) }` |
| `for` | Bind a task to an operation or scope properties to an actor | `assign Review(id) -> Manager for Bank.pay(id, usd)`, `for Gate { ... }` |
| `emit` | Post-commit message dispatch (`emit M(...) -> Target`) | Actor handler statement |
| `ensures` | Postcondition predicate checked at verification and runtime | `extern` |
| `escalate` | Escalates to a human `role` | Actor handler, `role` timeout, `budget` `on_exceeded` |
| `eventually` | Liveness modality | `verify { temporal ... : eventually ... }` |
| `whenever`, `within`, `steps` | Recurring per-key response and optional step deadline | `temporal ... : forall ... : whenever P eventually Q within 4 steps` |
| `decreases`, `under`, `fair_delivery` | Integer rank and per-key delivery assumption for a response without a deadline | `decreases j.remaining under fair_delivery Tick` |
| `must_be_preceded_by`, `matching` | Strict ordering of matching message emissions | `temporal ... : Paid must_be_preceded_by Approved matching id, amount` |
| `false` | Boolean false literal | Expressions |
| `forall` | Quantifier over all instances of an actor | `verify` invariants and temporals |
| `from` | Allowed sender list, file source, or migration source version | `on m: M from S`, `domain D from "..."`, `migrate from "..."` |
| `if` | Conditional branch | Actor handler statement |
| `implies` | Logical implication (`a implies b`) | Expressions (lowest precedence) |
| `in` | Set membership (`x in S`) or quantifier domain (`forall a in Actor`) | Expressions / `verify` |
| `init` | Initializes a new or transformed state field | `migrate { actor ... { init field = expr } }` |
| `invariant` | Named safety property | `verify` |
| `[field: Type]` | Declares entity key field on a keyed actor | `actor Name[id: Id]` |
| `let` | Binds an expression, decision call, `judge`, `extern`, or `call` result | Actor handler statement |
| `map` | Renames a state field during migration | `migrate { actor ... { map old -> new } }` |
| `on` | Declares an actor message handler | `actor { on m: Msg from Sender { ... } }` |
| `on_hash` | Binds a role task assignment to a payload/effect hash | `assign Task(...) -> {Role} on_hash expr` |
| `assign` | Assigns a task or approval to one or more roles | Actor handler statement |
| `timeout` | Specifies or handles SLA expiration | `role Manager sla 4h timeout expire`, `on timeout t: TaskName { ... }` |
| `timer`, `reminder`, `after`, `every`, `cancel` | Schedule and cancel actor callbacks | `timer Ping after 1m`, `reminder Check after 1h every 2h`, `cancel reminder Check` |
| `reason` | Human-readable escalation reason string | `escalate Role reason "..."` |
| `require` | Guard precondition (blocks turn in actor; disqualifies candidate in utility) | Actor handler / `decision ... utility` |
| `stash_until` | Defers an out-of-order envelope until predicate holds | Actor handler statement |
| `subset_of` | Set inclusion (`required subset_of approvals`) | Expressions |
| `temporal` | Named liveness property | `verify` |
| `[thread_field]` | Pins persistent conversation thread key on an agent | `agent Name[key]` |
| `true` | Boolean true literal | Expressions |
| `version` | Semantic version string on `org` or `lib` | `org Name version "1.0.0"` |
| `when` | Authorization condition | `task` clause `authorizes when approved` |
| `input`, `fair`, `optional` | External world stimulus and its scheduling assumption (default `fair`) | `verify` |

### Section and property keywords

| Block | Contextual keywords |
| :--- | :--- |
| `tool` | `cost_usd` |
| `group` | `read`, `write`, `append`, `propose`, `curate` |
| `skill` | `source`, `description` |
| `judge` | `model`, `decision_tier`, `questions`, `noul`, `choice`, `score` |
| `decision` | `unique`, `first`, `else`, `collect`, `utility`, `maximize`, `linear`, `protocol`, `daci`, `signoff`, `consent`, `quorum_vote`, `approvers`, `vetoers`, `consult` |
| `role` | `sla`, `timeout`, `expire`, `escalate` |
| `task` | `prompt`, `response`, `optional`, `authorizes`, `when` |
| `approval` | `prompt`, `optional` |
| `actor` | `memory`, `state`, `action`, `on`, `reentrant`, `stateless` |
| `agent` | `model`, `turns`, `tokens`, `private_memory`, `memory`, `tools`, `skills`, `decisions`, `receives`, `emits`, `escalates` |
| `policy` | `deny`, `agent`, `tool`, `classification`, `external` |
| `budget` | `max_usd_per_correlation`, `max_tokens_per_correlation`, `max_latency_ms`, `on_exceeded`, `halt`, `escalate` |
| `domain` | `from`, `exports`, `exports_msgs`, `imports`, `imports_msgs`, `exports_memory`, `exports_memories`, `actors`, `agents`, `assume`, `assumes`, `guarantee`, `guarantees` |
| `world` | `arrivals`, `seed`, `judge_latency_ms`, `role_task_latency_min`, `role_task_rate`, `profile`, `uniform`, `normal`, `choice` |
| `learn` | `targets`, `evaluator`, `frozen`, `metric`, `step_size`, `require_approval` |
| `migrate` | `from`, `actor`, `map`, `init`, `drop` |
| `verify` | `bounds`, `input`, `fair`, `optional`, `invariant`, `temporal`, `for`, `effect`, `conservation`, `correlation_cost`, `correlation_tokens` |

### Mode, effect, memory, and classification constants

| Category | Valid identifiers |
| :--- | :--- |
| Tool effect classes | `pure`, `readonly`, `sandboxed`, `irreversible` |
| Memory store kinds | `kv`, `log`, `semantic`, `graph`, `artifact` |
| Memory permissions | `read`, `append`, `propose`, `write`, `curate` |
| Data classifications | `Public`, `Internal`, `Confidential`, `Restricted` |
| Decision hit policies | `unique`, `first`, `collect` |
| Governance protocols | `daci`, `signoff`, `consent`, `quorum_vote` |
| Role timeout actions | `expire`, `escalate(<Role>)` |
| Budget breach actions | `halt`, `escalate(<Role>)` |

### Built-in functions

| Function | Where valid | Purpose |
| :--- | :--- | :--- |
| `tunable(default, min..max)` | `decision` expressions | Declares a bounded learnable parameter verified over the full continuous interval `[min, max]`. |
| `is_empty(x)` | Expressions | Returns `true` when set `x` has 0 items or string `x` is null/empty. |
| `non_empty(x)` | Expressions | Returns `true` when set `x` has 1+ items or string `x` is non-empty. |
| `linear(expr, min..max)` | `decision ... utility` | Normalizes `expr` linearly into `[0.0, 1.0]` clamped to `[min, max]`. |
| `effect_hash("Tool.op", args...)` | `assign ... on_hash` | Digest over the qualified operation and evaluated arguments. `for Tool.op(args...)` binds it directly. |
| `decision_tier("name")` | `judge { model: ... }` | References a `[judges.decision_tiers.<name>]` binding in TOML. |
| `frozen("path")` | `learn { evaluator: ... }` | Marks an immutable golden evaluation dataset path (required by `AORG019`). |
| `noul("prompt")` | `judge { questions { ... } }` | Binary probability question returning `Float` in `[0.0, 1.0]`. |
| `choice { Opt: "desc" }` | `judge { questions { ... } }` | Multi-class classification question returning `{value, confidence}`. |
| `score ["L0", "L1", ...]` | `judge { questions { ... } }` | Ordinal rubric question returning `{score, confidence}`. |
| `uniform(min, max)` | `world { profile ... }` | Continuous or integer uniform distribution. |
| `normal(mean, std)` | `world { profile ... }` | Gaussian distribution (also used for `judge_latency_ms`). |
| `choice(v1, v2, ...)` | `world { profile ... }` | Uniform discrete choice over literals. |
| Literal, e.g. `"web"` | `world { profile ... }` | Constant field value. |

---

## Type system

### Built-in scalar and special types

| Type | Runtime representation (.NET / Python) | Default / domain notes |
| :--- | :--- | :--- |
| `Id` | `string` / `str` | Entity correlation key used in `[field: Id]` and message payloads. |
| `Hash` | `string` / `str` | Content or payload digest bound to `assign <Task>(...) -> <roles> on_hash <expr>`. |
| `Str` | `string` / `str` | UTF-8 string. |
| `Int` | `int` / `int` | Signed 32-bit integer (checked arithmetic for `+` and `-`). |
| `Float` | `double` / `float` | IEEE-754 double-precision floating-point number. |
| `Bool` | `bool` / `bool` | `true` or `false`. |
| `File` | `OrgFile` / `dict` | Claim-check file attachment descriptor (`id`, `sha256`, `media_type`, `filename`, `size_bytes`). Raw bytes stay in `[files]` storage; actors may read metadata fields (validated by `AORG034`), and agents receive native multimodal blocks. |
| `Judgment` | Structured dictionary | Return type of `judge` calls; exposes `status` plus each named question field. |
| `Role` | `string` / `str` | Declared `role` name (typically used inside `Set<Role>`). |

### Generic and user-defined types

- **`Set<T>`**: Finite unordered set of strings/roles (most commonly `Set<Role>` for tracking approvals and computing required approver sets). Serializes canonically in sorted order (`{RiskLead,SecurityLead}`).
- **`enum` types**: Any declared `enum Name { V1, V2, ... }` can be used as a field or parameter type and referenced directly by member name (`Low`, `High`).
- **`List<T>`, `Option<T>`, and `T?`**: Recognized by the type parser for typed tool, role task, and message signatures (e.g., `attachments: List<File>`, `note: Option<File>` or `note: File?`).

### Built-in runtime identifiers

- **`External`**: Reserved virtual target in `emit Msg(...) -> External` (routes message out of the organization to `OnExternalOutput` / `WebhookEgressDispatcher`). Never declare an actor or agent named `External`.
- **`task` response envelope**: Delivered by the runtime when a `role` responds to an `assign <Task>(...)` statement. Payload contains the actor's key field (if keyed), `role` (`Str`), `principal` (`Str`), `hash` (`Hash`), and every declared `response { ... }` field (with declared defaults applied to omitted `optional` fields). If a role task's SLA expires with `timeout expire`, the runtime delivers `on timeout [t:] <Task>` (`t.role`, `t.task`, `t.hash`) when declared, or marks the actor `escalated`.
- **`result`**: Implicit identifier bound to the return value inside `extern ... ensures <expr>`.
- **`correlation_cost` / `correlation_tokens`**: Built-in global state variables accessible inside unquantified `verify` invariants (`invariant Cap: correlation_cost <= 2.0`).
