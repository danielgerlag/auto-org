---
title: Language Reference
description: Complete .aorg language specification index covering lexical grammar, reserved words, declarations, actors, agents, verification, and diagnostic codes.
---

# `.aorg` language reference

> **New to `.aorg`?** This section is the complete formal reference. If you want a gentler introduction first, start with the [plain-English overview](/overview) and the [6-level learning curve](/examples) (`01-hello-actor.aorg` introduces the core syntax in 45 lines with zero LLMs).

This section specifies the complete `.aorg` v2.0 language grammar, reserved words, type system, execution semantics, and static diagnostics enforced by the compiler and verifier.

Every `.aorg` source file is either an organization specification (`org`) or a reusable library (`lib`), optionally preceded by one or more `import` directives. Semicolons are not used; blocks and set literals use `{ ... }`.

```aorg
import "./shared/controls.aorg" as Ctrl

org ExampleOrg version "1.0.0" {
  // Declarations: enum, msg, tool, extern fn, memory, memory_group, skill,
  // judge, decision, role, actor, agent, policy, budget, domain,
  // world, learn, migrate, verify
}
```

## Reference index

| Page | Topics covered |
| :--- | :--- |
| [Lexical Grammar, Reserved Words & Types](/language/lexical-and-keywords) | Comments, literals, durations, operator tokens, complete reserved word & keyword index, scalar/collection types, and built-in runtime identifiers (`ApprovalGranted`, `External`). |
| [Core Declarations](/language/declarations) | `import`, `lib`, `enum`, `msg`, `tool` (effect classes & `cost_usd`), `extern fn ... ensures`, `memory`, `memory_group`, `skill`, `role`, and `policy`. |
| [Judges, Decisions, Agents & Actors](/language/cognition-and-actors) | `judge` (`noul`, `choice`, `score`), `decision` (`table`, `utility`, `protocol`), `agent` (`thread_by`, `harness`, `private_memory`, attenuation), and `actor` (`keyed_by`, `state`, `on`, and all 14 handler statements). |
| [Verification, Learning & Enterprise Blocks](/language/verification-and-enterprise) | `verify` (`bounds`, `world_emit`, `invariant`, `temporal`), `learn`, `budget`, `domain` (assume-guarantee modules), `world` (stochastic simulation), and `migrate`. |
| [Expressions, Operators & Diagnostics](/language/expressions-and-diagnostics) | Exact operator precedence table, built-in functions, evaluation semantics, and the complete `AORG001`-`AORG025` static diagnostic reference. |

## Top-level declaration summary

| Declaration | Allowed in `org` | Allowed in `lib` | Included in `contract_sha256` | Included in `law_sha256` |
| :--- | :---: | :---: | :---: | :---: |
| `import` | Yes (before header) | Yes (before header) | Via merged items | Via merged items |
| `enum` | Yes | Yes | Yes | No |
| `msg` | Yes | Yes | Yes | No |
| `tool` | Yes | Yes | Yes | No |
| `extern fn` | Yes | Yes | Yes | Yes (`ensures`) |
| `memory` | Yes | No | No | Yes |
| `memory_group` | Yes | No | No | Yes |
| `skill` | Yes | Yes | No | Yes |
| `judge` | Yes | Yes | No | Yes |
| `decision` | Yes | Yes | No | Yes |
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
