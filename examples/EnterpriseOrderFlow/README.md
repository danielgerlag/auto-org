# Enterprise Order Flow (Phase 3 Enterprise-Scale Example)

This offline-verifiable example combines all four Phase 3 capabilities:

- **Cost and token budgets (`budget OrderBudget`)**: verified formally (`always correlation_cost <= 2.0`) and tracked per correlation at runtime.
- **Multi-department composition (`department Intake from "./departments/intake.aorg"` and `department Fulfillment from "./departments/fulfillment.aorg"`)**: checked compositionally via assume-guarantee contracts (`OrderValidated`).
- **Monte Carlo world simulation (`world PeakTraffic`)**: estimates p50/p95/p99 latency, human approval queue load, SLA breach rate, and mean USD cost before deployment.
- **Zero-downtime state migration (`migrate from "1.0.0"`)**: upgrades `IntakeActor` from v1 (`order-flow.aorg`) to v2 (`order-flow-v2.aorg`) by renaming `approved_amount -> settled_amount`, initializing `fulfillment_tier`, and dropping `legacy_checked`.

## Run offline commands

```bash
# 1. Compositional + formal verification (built-in BFS)
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg

# 2. Z3 symbolic + compositional verification
aorg verify examples/EnterpriseOrderFlow/order-flow.aorg --backend z3

# 3. Deterministic Monte Carlo world simulation (200 arrivals, seed 42)
aorg simulate examples/EnterpriseOrderFlow/order-flow.aorg --bindings examples/EnterpriseOrderFlow/bindings/aorg.dev.toml

# 4. Classify upgrade from v1.0.0 -> v2.0.0 (reports MIGRATION_SAFE)
aorg diff examples/EnterpriseOrderFlow/order-flow.aorg examples/EnterpriseOrderFlow/order-flow-v2.aorg
```
