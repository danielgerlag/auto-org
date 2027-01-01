---
title: Enterprise-Scale Verification & Composition
description: Cost and token budgets, multi-domain assume-guarantee verification, Monte Carlo world simulation, symbolic backends, and zero-downtime state migration.
---

# Enterprise-scale verification and composition

Phase 3 scales `.aorg` specifications from a single bounded context to multi-domain organizations with formally bounded spend, compositional proofs, stochastic capacity forecasting, and zero-downtime actor state upgrades.

All four capabilities work offline in `examples/EnterpriseOrderFlow/`.

## 1. Cost, token, and latency budgets (`budget`)

Declare per-correlation caps directly in `.aorg` law:

```aorg
budget OrderBudget {
  max_usd_per_correlation: 2.00
  max_tokens_per_correlation: 25000
  max_latency_ms: 15000
  on_exceeded: escalate(FinanceLead)
}
```

- **Static checks (`AORG022`).** Rejects non-positive limits, invalid `on_exceeded` actions (must be `halt` or `escalate(Role)`), and undeclared escalation roles.
- **Formal verification.** `OrgModelChecker` tracks `correlation_cost` across agent steps and tool calls (`cost_usd` on `tool` declarations) and checks global invariants such as `correlation_cost <= 2.0`.
- **Runtime enforcement.** `CorrelationBudgetTracker` in `AutoOrg.Runtime` (.NET) and `autoorg_core.budget` (Python) enforces caps before every agent turn and irreversible tool call using pricing from `bindings/aorg.<env>.toml`:

```toml
[models.tiers.standard]
deployment = "gpt-5.4-mini"
input_usd_per_1m = 0.40
output_usd_per_1m = 1.60

[tools.ShippingApi]
cost_usd_per_call = 0.04
```

### Fixed-price tools and outbox recovery

The .NET fabric and LangGraph reserve each declared tool's price under the correlation lock **before** calling its adapter. The effective price is the TOML override (including an explicit zero) or the declared `cost_usd`. A call fits if settled cost plus all in-flight reservations plus its price stays within the cap. Other correlations have separate balances. The lock is released during I/O.

For example, three irreversible calls priced at $0.60 each can commit in a single turn. An explicit invariant over `correlation_cost` can flag all $1.80 of committed intent during verification. With a $1.00 runtime limit, only the first call runs. The second projects $1.20 and trips the limit. The ledger reports $0.60 settled and zero reserved after delivery stops.

- **Settlement.** An exception or timeout can follow a successful remote write. The engine conservatively charges the reserved amount even on failure. Within a running engine, retrying an irreversible effect with its original idempotency key reuses that charge even if a hot upgrade changes the price from zero. The destination must durably deduplicate the key. A pre-commit or agent tool call without an idempotency key is charged per attempt.
- **Refusal.** A denied pre-commit tool aborts the turn. For a post-commit denial the actor's state stays committed. The engine logs `BUDGET_EXCEEDED` and `escalate(Role)` also records an escalation. The denied effect and the remaining suffix of a stateful actor's batch are dead-lettered without automatic retry. The cursor only advances over completed effects. Review the batch and the destination's records before any manual requeue or discard.
- **Receipts.** In standalone MAF and LangGraph, a tool denial while the inbox still owns the lane fails the request with `budget_exceeded` (HTTP 422) and incomplete outputs. A remote owner signals the same refusal with `X-AutoOrg-Outcome: budget_exceeded`. After early handoff the receipt preserves the root's commit and reports `outputsComplete=false`. Inspect the flight log and dead letters for the denial. Orleans uses its own grain receipts and parks the refused effect and the rest of its turn in the grain's dead queue.
- **Scope.** The tool ledger belongs to one engine. On startup, MAF and LangGraph recover known spend for the checkpointed prefix of pending batches at current prices. A crash before the cursor advances can lead to a fresh reservation and redelivery with the original key. Acknowledged batches, stateless workers, other replicas and earlier model usage have no such replay history in this ledger. Use a durable, shared spending control at the service boundary when the cap must span restarts or multiple engines.

### Retiring tool replay history

By default, a running engine remembers each keyed tool effect, including free calls. An acknowledgement alone cannot establish that every producer, stale worker or manual retry has finished. A timeout can also hide a successful write. The tracker never drops keys based on their age or on an acknowledgement.

A host that owns the **entire lifetime** of a correlation can explicitly retire its replay keys.

1. Permanently stop accepting work for that correlation across all replicas. Drain producers, inboxes, stateless workers, agents and in-flight calls. Resolve parked approvals, delayed retries and dead letters. Fence stale workers and snapshots. Never reuse the correlation ID.
2. In standalone MAF, call `await engine.TryFinalizeToolHistoryAsync(correlationId)`. In LangGraph, call `engine.try_finalize_tool_history(correlation_id)`. Do this on every affected engine. Each helper scans its actor store for pending batches, including dead letters. A scan cannot prevent a concurrent commit. The host owns that synchronization. Avoid the scan in the delivery hot path.
3. A false result means the tracker has no such row, a reservation is active or an outbox still needs the correlation. Investigate before retrying. Store errors propagate. If the host cannot prove completion, leave the keys in place.

Success releases the per-effect set and is idempotent. A small ledger row still retains totals, breach state and the terminal marker. Further tool reservations, restores or direct tool charges on that row raise `InvalidOperationException` or `RuntimeError` before changing the balance. Other correlations and non-tool accounting continue as before. This marker is local to the current tracker. The host must enforce its decision across restart, takeover and hot upgrades. The API does not change stored actor records, bundle formats, restart pricing or distributed budget enforcement.

Sample `engine.Budgets.GetToolHistoryStats()` or `engine.budgets.tool_history_stats()` for aggregate correlations, finalized correlations, replay keys and active reservations. Sampling visits the in-memory ledgers and exposes no operation IDs. Budget for one row per correlation for the engine lifetime plus one key per distinct effect that can still replay. Monitor both counts. In one local Linux run, 100,000 distinct 64-character keys in one open correlation retained about 18.3 MB in .NET and 14.7 MB in Python. Finalization reduced the replay-key count to zero. 100,000 separately finalized correlations still retained about 26.1 MB and 29.2 MB respectively. These are managed allocation estimates after garbage collection, independent of actor history and process RSS.

## 2. Multi-domain composition (`domain`)

Large organizations can split actors, agents, decisions, and memory across separate `.aorg` files and compose them with explicit interface contracts:

```aorg
domain Intake from "./domains/intake.aorg" {
  exports: [OrderApproved]
  guarantee OrderValidated: forall m in OrderApproved: m.amount > 0 && m.amount <= 5000
}

domain Fulfillment from "./domains/fulfillment.aorg" {
  imports: [OrderApproved]
  exports: [ShipmentDispatched]
  assume PositiveOrders: forall m in OrderApproved: m.amount > 0
  guarantees: [ShipmentCommitted]
}
```

- **Boundary checks (`AORG023` and `AORG024`).** Every `assume` clause must be discharged by a peer domain's `guarantee`. Domains cannot export `Restricted` memory across boundaries.
- **Assume-guarantee verification (`CompositionalVerifier`).** `aorg verify` and `aorg build` check each domain in isolation and print per-domain results (`[DOMAIN]` and `[COMP]`) before the whole-org model check. In a domain model:
  - every message that an actor or agent outside the domain routes to a member arrives as a free stimulus (a stub), one per sender, message and target, whether or not it is listed in `imports`. A stub is optional, not a fair input: the peer may never send it, so a domain cannot prove liveness that depends on it. A cross-domain route missing from `imports` prints a `[WARN]`;
  - payloads from peer stubs (not declared `verify` inputs) are restricted by the domain's predicate `assume` clauses that a peer exporter guarantees, unless a member of the domain also emits that message. The domain check does not prove that the guarantee entails the assumption, so a domain that passes under such an assumption makes the composition **inconclusive**;
  - messages addressed to actors or agents outside the domain are redirected to `External`: their arguments are still evaluated (so overflows and other evaluation errors are reported), but they are never delivered, so they never fill mailboxes or count toward `max_mailboxes`;
  - actors and agents in no domain are checked together as `__unassigned__`, with the same stubs.

  Unmatched or circular assumptions fail the check. A domain failure, or a global invariant (such as `correlation_cost <= 0.25`) broken by the sum of the per-domain maxima, is **inconclusive**: a domain model over-approximates the org, and each domain may reach its maximum on a different path. `[COMP] INCONCLUSIVE` names the violated property or invariant, and the whole-org check decides the verdict. Certificates then record the `compositional` engine as not completed.
- **Unbounded contract proofs (`aorg prove`).** Predicate guarantees are proven at every `emit` of the producing domain for all keys and payload values; predicate assumptions are discharged by solver-checked entailment from the peers' proven guarantees and then constrain imported payloads in the consumer's inductive invariant proofs. See [Unbounded proofs](/verification/unbounded-proofs).
- **Visualizer metadata.** `OrgTopologyBuilder` (.NET) and `build_topology` (Python) include `domains` cluster metadata alongside nodes and edges.

## 3. Symbolic backends and Monte Carlo world simulation (`world` and `aorg simulate`)

### Symbolic verification backends

`aorg verify` and `aorg build` accept four verification backends:

```bash
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend bfs
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend tlc
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend apalache
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend z3
```

- `--backend z3` runs continuous tunable interval proofs (`DecisionIntervalProver`) and compositional domain verification without requiring a JVM.
- `--backend induction` runs the bounded checks and then `aorg prove`: unbounded inductive invariant and assume/guarantee proofs over an SMT solver.
- `--backend apalache` emits Apalache Snowcat-typed TLA+ (`@type:` annotations) and invokes `apalache-mc check` when installed on `PATH`.

### Stochastic world simulation

Declare arrival profiles, latency distributions, and approval rates in a `world` block:

```aorg
world PeakTraffic {
  arrivals: 200
  seed: 42
  judge_latency_ms: normal(90, 20)
  role_task_latency_min: 12
  role_task_rate FinanceLead: 0.92
  profile Customer : OrderSubmitted -> IntakeActor {
    amount: uniform(100, 9000)
    risk: uniform(0.10, 0.95)
  }
}
```

Run deterministic seeded Monte Carlo simulations directly through the Sans-I/O `OrgStepKernel` before deployment:

```bash
aorg simulate examples/EnterpriseOrderFlow/order-flow.aorg \
  --bindings examples/EnterpriseOrderFlow/bindings/aorg.dev.toml
```

In Python, call `simulate_world(bundle, runs=200, seed=42)` from `autoorg_core` or `autoorg`. Both `.NET` and `Python` report p50/p95/p99 latency, approval volume, SLA breach rate, human queue load by role, mean USD cost, and budget breach counts.

## 4. Zero-downtime state migration and in-flight drain (`migrate`)

When a new law version evolves persisted actor state fields while keeping `contract_sha256` identical, declare a `migrate` block:

```aorg
migrate from "1.0.0" {
  actor IntakeActor {
    map approved_amount -> settled_amount
    init fulfillment_tier = "Express"
    drop legacy_checked
  }
}
```

- **Static checks (`AORG025`).** Verifies that every referenced actor and target field exists, rejects duplicate target operations, and prevents dropping fields still present in the new schema.
- **Upgrade classification (`aorg diff`).** Running `aorg diff order-flow.aorg order-flow-v2.aorg` reports `MIGRATION_SAFE` when `contract_sha256` is unchanged and a matching `migrate from "<old_version>"` plan covers the schema evolution.
- **When migration starts.** MAF pauses admission and waits for active stateful turns on that engine to finish. Orleans (per grain) and LangGraph (per engine) allow new deliveries while they wait for stateful turns to finish, since a tool can depend on another thread submitting a message. Each pauses admission once all stateful turns finish and holds that pause through migration. Quiesce upstream traffic if a continuous stream of overlapping turns prevents this. A reentrant turn waiting for a tool, judge or extern still counts. This lets a turn finish writing the old fields before the migration renames them. Request upgrades outside these turns and bound the duration of external calls. Coordinate upgrades across replicas separately.
- **Two runtime upgrade policies for MAF and LangGraph**
  - **`MigrateInPlace` (`"migrate_in_place"`):** Atomically transforms every live actor instance via `StateMigrator` (applying `map`, `init`, `drop`, and preserving envelope deduplication and stashed envelopes), persists the migrated state to the configured actor store, and swaps kernels.
  - **`DrainInFlight` (`"drain_in_flight"`):** Pins already-active actor keys onto the previous kernel so in-flight workflows finish cleanly on v1 while all new keys start immediately on v2. Memory access is the exception: v2's grants apply to pinned keys too.
- **Memory grants change at once under both policies.** Access that v2 revokes is gone for agent turns in progress, pinned actors, and outbox batches that were committed under v1 but not delivered yet. A denied `append` or `curate` dead-letters the rest of its batch without retries. Before you revoke access that running workflows still need, let them finish. Stores in both versions keep their data, new stores open, and removed ones close. See [Memory access across a hot swap](/runtime-target-spec#memory-access-across-a-hot-swap).
- **All or nothing for memory and the law.** If a new store's backend can't be opened, the upgrade fails before it changes anything and v1 stays active.
- **Orleans.** `MigrateStateAsync` moves one grain. Its `append` and `curate` then need a grant from both the grain's bundle and the silo's, so deploy the silos with v2 as well before grains use access that v2 adds. A denial by the grain's bundle dead-letters the effect and the rest of its turn at once. A denial by only the silo's bundle is retried first, because another silo may already have the new one. The next bundle must meet the silo's proof policy, and callers can't choose a weaker one. See [A grain whose stored bundle is refused](/sdk/dotnet-hosting#a-grain-whose-stored-bundle-is-refused).

```csharp
// .NET MAF
await engine.UpgradeBundleAsync(nextBundle, UpgradePolicy.MigrateInPlace);
await engine.UpgradeBundleAsync(nextBundle, UpgradePolicy.DrainInFlight);

// .NET Orleans grain
await grain.MigrateStateAsync(nextBundle.ToManifestJson());
```

```python
# Python LangGraph
engine.upgrade_bundle(next_bundle, policy="migrate_in_place")
engine.upgrade_bundle(next_bundle, policy="drain_in_flight")
```

**`[tunables]` across upgrades.** Every runtime checks the active overrides against the next bundle before it changes any state. If the next bundle no longer declares an overridden tunable, or narrows its range below the override, the upgrade fails and the current bundle stays active. Change the bindings first, or deploy both together.

**Queued ingress across upgrades.** With the durable ingress inbox on, an entry admitted before an upgrade keeps its admission-time lane (so per-key order holds), and is checked again against the bundle that is active when it runs: a target the upgrade removed ends `failed(target_removed)` instead of running. In `--mode api` the dispatcher re-reads the org's registry generation before every claim, so no entry is claimed against a stale bundle on any replica; pausing an org holds its queue (with `accept_while_paused`) until it resumes. On Orleans, lane and receipt grains carry the inbox; there is no grain per org. Details: [Durable ingress inbox](/server/http-api#durable-ingress-inbox-ingress-inbox).
