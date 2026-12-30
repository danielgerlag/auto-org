---
title: Learning, Curation & Shadow Mode
description: Quarantine memory curation, bounded learn loops inside proven tunable intervals, and zero-side-effect shadow evaluation.
---

# Learning, curation, and shadow mode

Autonomous organizations need to adapt as production traffic shifts, but unrestricted self-modification breaks formal safety guarantees. An agent that edits its own rules or optimizes against its own memory can wirehead its reward signal and bypass human gates.

`auto-org` v1.2 closes the adaptation loop inside proven boundaries with three mechanisms:

1. **Quarantine memory curation.** Agents propose new facts into an isolated staging queue. Canonical memory only changes through an explicit `curate` actor statement, the `aorg curate` CLI, or the visualizer inbox.
2. **Bounded `learn` loops.** Offline counterfactual replay searches `[tunables]` strictly inside the continuous `[min..max]` intervals already proven by `DecisionIntervalProver`, scored against an external `frozen("...")` dataset.
3. **Canary and shadow mode.** A candidate bundle or `[tunables]` file runs alongside live traffic by reusing pre-commit judge and tool outputs, causing zero extra LLM calls and zero shadow side effects.

---

## Quarantine memory curation

Shared memory stores (`kv`, `semantic`, `artifact`) enforce a strict write separation. Agents with `propose` permission never mutate canonical memory directly; their writes land in durable quarantine (`Staged` in the same atomic JSON document for local file backends, or staging records in the backing cloud store).

### In-spec curation with `curate`

An actor with `curate` permission through a bound group can promote entries directly inside a handler, typically after a reviewer agent or human role approves them:

```aorg
memory Playbook: kv Internal
group CuratorGroup { Playbook: read | propose | curate }

actor CurationActor[req_id: Id] {
  memory CuratorGroup
  state { last_curated: Str = "" }

  on c: CurateApproved from OpsLead {
    last_curated = c.entry
    curate Playbook(c.entry)
  }
}
```

Static rule `AORG021` rejects any `curate <Memory>(...)` statement in an actor that lacks a `curate` grant on `<Memory>`. Passing `"*"` as the entry promotes every staged proposal in that store; passing a specific string promotes the matching staged entry and leaves other staged entries queued.

### Offline CLI review with `aorg curate`

Inspect pending quarantine proposals with an automatic closest-canonical token-overlap diff preview:

```bash
aorg curate specs/org.aorg --bindings bindings/aorg.dev.toml --list
```

Promote or discard individual proposals by 0-based index, or handle the whole queue at once:

```bash
aorg curate specs/org.aorg --bindings bindings/aorg.dev.toml --store Playbook --approve 0
aorg curate specs/org.aorg --bindings bindings/aorg.dev.toml --store Playbook --reject 1
aorg curate specs/org.aorg --bindings bindings/aorg.dev.toml --store Playbook --approve all
```

### Live visualizer inbox

Both the `.NET` visualizer (`aorg viz`) and the `Python` LangGraph visualizer (`python -m autoorg.visualizer`) expose per-entry **Promote** and **Discard** buttons in the Memory tab alongside **Promote All** and **Discard All**.

---

## Bounded `learn` loops

Decision tables can declare continuous parameters with `tunable(default, min..max)`. During `aorg verify`, `DecisionIntervalProver` verifies that every value in `[min..max]` preserves all declared invariants and completeness rules. A `learn` block optimizes those parameters offline without reopening the proof.

### Declaring a `learn` block

```aorg
decision RiskGate(score: Float) -> Str first {
  score >= tunable(0.80, 0.40..0.90) => "Escalate"
  else => "Auto"
}

learn TuneRiskGate {
  targets: [RiskGate#0]
  evaluator: frozen("eval/golden-labels.jsonl")
  metric: accuracy
  step_size: 0.05
  require_approval: OpsLead
}
```

### Static anti-wireheading rules

`StaticAnalyzer` enforces three compile-time checks on every `learn` block:

| Code | Rule |
| :--- | :--- |
| `AORG018` | Every entry in `targets` must resolve to a declared `tunable(default, min..max)` parameter in the spec. |
| `AORG019` | `evaluator` must use `frozen("path")` and cannot reference any writable org `memory` store. |
| `AORG020` | `step_size` must be greater than `0`, and `require_approval` (when present) must name a declared `role`. |

### Running `aorg learn`

Record live turns with `[telemetry] replay_log = "data/flight.jsonl"`, then prepare a frozen labeled JSONL file (`{"correlationId": "r1", "expectedVerdict": "Escalate", "weight": 1.0}`) and run:

```bash
aorg learn specs/org.aorg \
  --trace data/flight.jsonl \
  --labels eval/golden-labels.jsonl \
  --bindings bindings/aorg.prod.toml \
  --out bindings/candidate-tunables.toml
```

The optimizer runs coordinate ascent strictly clamped to `[min..max]` by replaying recorded pre-commit `effectResults` through `OrgStepKernel` (zero LLM calls). It prints baseline vs candidate score, per-correlation outcome diffs, and verifies zero contract violations before writing `candidate-tunables.toml`. The displayed and saved tunables preserve the values used for scoring.

To promote the candidate directly into your bindings file after review, pass `--apply` together with the required approval role:

```bash
aorg learn specs/org.aorg \
  --trace data/flight.jsonl \
  --labels eval/golden-labels.jsonl \
  --bindings bindings/aorg.prod.toml \
  --apply --approved-by OpsLead
```

In Python, call `autoorg.optimize_tunables(bundle, trace_path, labels_path, baseline_overrides=..., step_size=0.05)` for the same bounded replay search.

---

## Canary and shadow evaluation mode

Before promoting a candidate `OrgBundle` (`law_sha256`) or a new `[tunables]` file to production, evaluate it against live traffic with zero risk by adding a `[shadow]` section to `bindings/aorg.<env>.toml`:

```toml
[shadow]
# Supply a candidate bundle, a candidate tunables file, or both
bundle = "../out/candidate.orgir.json"
tunables_file = "candidate-tunables.toml"
divergence_log = "data/shadow-diff.jsonl"
sample_rate = 1.0
```

### Zero duplicate calls and zero shadow side effects

On every sampled actor turn in both `.NET` (`OrgFabricEngine`) and `Python` (`AutoOrgLangGraphEngine`), except turns that run on Orleans grains, which are not shadowed:

1. The engine clones the actor's pre-turn state before executing the primary turn.
2. After the primary turn completes, `ShadowEvaluationRunner` feeds that pre-turn snapshot, the incoming envelope, and the already-recorded pre-commit `effectResults` into the candidate `OrgStepKernel`.
3. The shadow kernel never invokes live judges, tools, or LLMs, and its outbox intents are recorded for comparison only and never flushed.
4. Each sampled turn emits an `org.shadow` OpenTelemetry span (`org.shadow.diverged`, `org.shadow.primary_law`, `org.shadow.candidate_law`, `org.shadow.primary_outcome`, `org.shadow.candidate_outcome`) and appends a JSONL diff record to `divergence_log`.

### Reviewing divergences with `aorg shadow-report`

```bash
aorg shadow-report data/shadow-diff.jsonl
```

Pass `--json` for CI pipelines or dashboards. The JSONL schema is shared across `.NET` and `Python`, so `aorg shadow-report` reads divergence logs produced by either runtime.
