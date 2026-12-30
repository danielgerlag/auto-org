---
title: Agents & Policies
description: Capability-jailed LLM workers, tool attenuation, static firewall policies, taint walls, and adversarial agent verification.
---

# Agents & Policies

An `agent` is an LLM worker that performs open-ended judgment and synthesis (reading code, drafting replies, researching, auditing). Unlike an `actor`, an agent owns no authoritative business state and cannot invent new routes or call undeclared tools.

## Stateful conversation threads

By default, each activation of an `agent` runs on a fresh conversation thread. When an agent needs multi-turn conversational continuity across messages (such as a chat bot or iterative coder), key it by a message field:

```aorg
agent ChatAgent[session_id] {
  model "chat-llm" turns 6
  receives UserMessage
  emits AssistantReply -> External
  """
    Continue the conversation using prior thread context.
  """
}
```

- **Thread persistence:** `[threads]` in `bindings/aorg.<env>.toml` stores conversation history per `session_id` (in memory, `json_dir`, Postgres, Cosmos, etc.) and `[threads.compaction]` keeps long threads within context limits.
- **Private scratchpads:** An agent can also declare `private_memory` for working notes. Neither conversation threads nor private memory are authoritative state: actors remain the single source of truth for rules, balances, and approvals.

## Capability jailing and tool attenuation

An agent only sees the exact memory groups, tools, and outbound message routes declared in its block:

```aorg
agent ReviewerAgent {
  model "reviewer-llm" turns 8 tokens 120000
  tools GitWorkspace(read_file, git_diff)
  receives PatchSubmitted
  emits ReviewVerdict -> PRGateActor
  escalates Maintainer
  """
    Inspect the diff and emit ReviewVerdict to PRGateActor.
  """
}
```

- **Tool attenuation:** `GitWorkspace(read_file, git_diff)` exposes only those two read-only operations to the LLM, even if `GitWorkspace` also declares `write_file`.
- **Hard runtime ceilings:** `turns` and `tokens` are enforced outside the LLM by the runtime harness, with a wrap-up notice before the final turn and emit-only landing on the last turn.

## Static firewall policies

`policy` blocks are checked at compile time (`aorg verify`) before any runtime boots:

```aorg
policy CompanyControls {
  deny agent(*) -> tool(PaymentApi)
  deny agent(*) -> tool(DeployApi)
  deny classification(Restricted) ~> external
}
```

- **Tool firewalls (`AORG001`):** Statically forbid any agent from binding sensitive or irreversible tools.
- **Data classifications & taint walls (`AORG003`, `AORG024`):** Every `memory` store carries a classification label (such as `Public`, `Internal`, `Confidential`, or `Restricted`). `deny classification(X) ~> external` computes a transitive taint closure across untrusted agent/memory hops: starting from any agent with effective `read` access to `X` memory, taint propagates across direct agent-to-agent `emits` routes accepted by the recipient's `receives` ACL and shared writable memory channels (`write` -> `read`; quarantined `propose` requires curation before becoming readable, and `append` has no agent mutation tool). Any tainted agent that emits to `External` or binds an `irreversible` tool triggers `AORG003` with a witness path, forcing data through a deterministic `actor` that acts as the declassification/redaction gate. In multi-domain specs, `Restricted` memories can never be exported across domain boundaries (`AORG024`). Note that this is a compile-time topology check, not dynamic per-string runtime taint tracking: the intermediate actor is trusted to redact or validate before emitting externally.

## The adversarial agent assumption

During `aorg verify` and `aorg prove`, the verifier does not run your prompt or trust the LLM to behave. It models every agent as **adversarial** (*demonic nondeterminism*): able to emit any valid message allowed by its `emits` schema at any time, in any order. If an invariant passes under adversarial agents, it holds even if the LLM hallucinates or suffers prompt injection.

## Related

- [Language Reference: Expressions & Diagnostics](/language/expressions-and-diagnostics)
- [Portable Agent Sandboxes](/sandboxes)
