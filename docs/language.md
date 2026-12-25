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

## Reference index

| Page | Topics covered |
| :--- | :--- |
| [Lexical Grammar, Reserved Words & Types](/language/lexical-and-keywords) | Comments, literals, durations, operator tokens, complete reserved word & keyword index, scalar/collection types, and built-in runtime identifiers (`External`). |
| [Core Declarations](/language/declarations) | `import`, `lib`, `enum`, `msg`, `task`, `approval`, `tool` (effect classes & `cost_usd`), `extern ... ensures`, `memory`, `group`, `skill`, `role`, and `policy`. |
| [Judges, Decisions, Agents & Actors](/language/cognition-and-actors) | `judge`, `decision` (`first`, `unique`, `collect`, `utility`, `protocol`), `agent` (threads, model limits, private memory, attenuation), and `actor` (keys, `state`, `on`, `action`, `do`, `match`). |
| [Verification, Learning & Enterprise Blocks](/language/verification-and-enterprise) | `verify` (`bounds`, `input`, `invariant`, `temporal`), `learn`, `budget`, `domain` (assume-guarantee modules), `world` (stochastic simulation), and `migrate`. |
| [Expressions, Operators & Diagnostics](/language/expressions-and-diagnostics) | Operator precedence, built-in functions, evaluation semantics, and the `AORG001`-`AORG037` static diagnostic reference. |

## Top-level declaration summary

| Declaration | Allowed in `org` | Allowed in `lib` | Included in `contract_sha256` | Included in `law_sha256` |
| :--- | :---: | :---: | :---: | :---: |
| `import` | Yes (before header) | Yes (before header) | Via merged items | Via merged items |
| `enum` | Yes | Yes | Yes | No |
| `msg` | Yes | Yes | Yes | No |
| `task`, `approval` | Yes | Yes | Yes (schema) | Yes (prompt, defaults and authorization) |
| `tool` | Yes | Yes | Yes (signature and effect kind) | Yes (`cost_usd`) |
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
| `verify` | Yes | No | No (except conservation) | Yes (claims, not bounds or input scenarios) |

Changing any declaration under `contract_sha256` requires a full redeploy (`REDEPLOY_REQUIRED` in `aorg diff`). Changing only declarations under `law_sha256` qualifies for zero-downtime hot-swap (`HOT_SWAP_SAFE`) or declarative migration (`MIGRATION_SAFE`).

OrgBundle format **1.1** uses canonical IR for `law_sha256`, including decision protocols and utility terms, role SLAs, judge parameters, and actor and agent capabilities. The law digest changes when a bundle is rebuilt in this format, even if the source is unchanged. The contract digest is unchanged by the format upgrade. Older bundles remain readable under their original integrity checks; rebuild and re-sign to get the new coverage. Update the runtime before deploying a 1.1 bundle.
