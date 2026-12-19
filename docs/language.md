---
title: Language Reference
description: Complete .aorg language specification index covering lexical grammar, reserved words, declarations, actors, agents, verification, and diagnostic codes.
---

# `.aorg` language reference

> **New to `.aorg`?** Start with the [plain-English overview](/overview), [language tutorial](/language-tutorial) or [6-level learning curve](/learning-curve). The first example requires no LLM.

Every `.aorg` source file starts with optional `import` directives followed by an organization (`org`) or library (`lib`) header. The header applies to the rest of the file. Use braces for declaration bodies and sets, not around the file.

```aorg
import "./shared/controls.aorg" as Ctrl

org ExampleOrg version "1.0.0"

msg ReviewRequested(id: Id)
role Manager sla 4h timeout escalate(Ctrl.SecurityLead)
```

## Updating existing specs

This is a breaking **source** change. Update imported libraries and domain files as well as the root spec. Keep runtime API names, serialized IR, and TOML keys unchanged.

1. Remove the outer pair of braces after the `org` or `lib` header. Put the effect before `tool` and write operation signatures directly. Use `extern name(...)`, `memory Store: kind Classification`, `group Name { ... }`, and a single-line `role` declaration. Use `approval` for yes/no sign-offs and `task` for custom responses.
2. Put the decision mode directly after the signature. Write `condition => result`, using `else` only as the last row of `first`. Call `D(x)` directly. Keep an explicit return type to preserve an existing string or named enum contract.
3. Move actor keys and agent thread fields into brackets. Give agents a `model "tier" turns N` clause, comma-separated capabilities without list brackets, and a final instruction string. Omit empty clauses. Use `timer`, `reminder`, `cancel timer` and `cancel reminder` in handlers.
4. In `verify`, use `input` and direct invariant predicates. Keep domain values in sets, but write options as lower-case, underscore-separated scalars. Group effect rules by operation and writer. Only the role goes inside `approved_by`; use `assign ... for Tool.operation(...)` to bind the full instruction.
5. Run `aorg fmt file.aorg` and `aorg verify file.aorg` with the matching CLI. `aorg fmt file.aorg --check` checks formatting without writing the file. Rebuild bundles after verifying the sources.

## Reference index

| Page | Topics covered |
| :--- | :--- |
| [Lexical Grammar, Reserved Words & Types](/language/lexical-and-keywords) | Comments, literals, durations, operator tokens, complete reserved word & keyword index, scalar/collection types, and built-in runtime identifiers (`External`). |
| [Core Declarations](/language/declarations) | `import`, `lib`, `enum`, `msg`, `task`, `approval`, `tool` (effect classes & `cost_usd`), `extern ... ensures`, `memory`, `group`, `skill`, `role`, and `policy`. |
| [Judges, Decisions, Agents & Actors](/language/cognition-and-actors) | `judge`, `decision` (`first`, `unique`, `collect`, `utility`, `protocol`), `agent` (threads, model limits, private memory, attenuation), and `actor` (keys, `state`, `on`, `action`, `do`, `match`). |
| [Verification, Learning & Enterprise Blocks](/language/verification-and-enterprise) | `verify` (`bounds`, `input`, `invariant`, `temporal`), `learn`, `budget`, `domain` (assume-guarantee modules), `world` (stochastic simulation), and `migrate`. |
| [Expressions, Operators & Diagnostics](/language/expressions-and-diagnostics) | Operator precedence, built-in functions, evaluation semantics, and the `AORG001`-`AORG034` static diagnostic reference. |

## Top-level declaration summary

| Declaration | Allowed in `org` | Allowed in `lib` | Included in `contract_sha256` | Included in `law_sha256` |
| :--- | :---: | :---: | :---: | :---: |
| `import` | Yes (before header) | Yes (before header) | Via merged items | Via merged items |
| `enum` | Yes | Yes | Yes | No |
| `msg` | Yes | Yes | Yes | No |
| `task`, `approval` | Yes | Yes | Yes (schema) | Yes (prompt and authorization) |
| `tool` | Yes | Yes | Yes | No |
| `extern` | Yes | Yes | Yes | Yes (`ensures`) |
| `memory` | Yes | No | No | Yes |
| `group` | Yes | No | No | Yes |
| `skill` | Yes | Yes | No | Yes |
| `judge` | Yes | Yes | No | Yes |
| `decision` | Yes | Yes | Inferred result enum, if present | Yes |
| `role` | Yes | Yes | No | Yes |
| `actor` | Yes | No | No | Yes |
| `agent` | Yes | No | No | Yes |
| `policy` | Yes | Yes | No | Yes |
| `budget` | Yes | No | No | Yes |
| `domain` | Yes | No | Via merged items | Yes |
| `world` | Yes | No | No | No (simulation profile) |
| `learn` | Yes | No | No | Yes |
| `migrate` | Yes | No | No | Yes |
| `verify` | Yes | No | No | Yes |

Changing any declaration under `contract_sha256` requires a full redeploy (`REDEPLOY_REQUIRED` in `aorg diff`). Changing only declarations under `law_sha256` qualifies for zero-downtime hot-swap (`HOT_SWAP_SAFE`) or declarative migration (`MIGRATION_SAFE`).
