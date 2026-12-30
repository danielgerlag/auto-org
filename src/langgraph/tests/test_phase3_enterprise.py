"""Phase 3 Enterprise-Scale Python parity tests: Budgets, Departments, World Simulation, and Zero-Downtime State Migration."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess

import pytest

from autoorg import (
    AutoOrgLangGraphEngine,
    CorrelationBudgetTracker,
    ProofPolicy,
    build_topology,
    find_migration,
    migrate_actor_state,
    simulate_world,
)
from autoorg_core.bindings import parse_bindings

REPO_ROOT = Path(__file__).resolve().parents[3]


def _build_bundle(aorg_path: Path, out_path: Path) -> dict:
    res = subprocess.run(
        ["dotnet", "run", "--no-build", "--project", str(REPO_ROOT / "src/core/AutoOrg.Cli"), "--", "build", str(aorg_path), "-o", str(out_path)],
        capture_output=True,
        text=True,
        check=True,
    )
    assert res.returncode == 0
    return json.loads(out_path.read_text(encoding="utf-8"))


def test_python_budget_tracker_enforces_usd_and_token_caps():
    budgets = [
        {
            "name": "Cap",
            "maxUsdPerCorrelation": 0.25,
            "maxTokensPerCorrelation": 1000,
            "onExceededAction": "escalate",
            "escalateRole": "FinanceLead",
        }
    ]
    bindings = {
        "models": {"tiers": {"fast": {"input_usd_per_1m": 100.0, "output_usd_per_1m": 200.0}}},
        "tools": {"ShippingApi": {"cost_usd_per_call": 0.20}},
    }
    tracker = CorrelationBudgetTracker(budgets, parse_bindings(bindings))
    ok1, snap1 = tracker.record_tool_call("c1", "ShippingApi")
    assert ok1 is True
    assert snap1.breached is False

    ok2, snap2 = tracker.record_model_usage("c1", "fast", input_tokens=500, output_tokens=200)
    assert ok2 is False
    assert snap2.breached is True
    assert snap2.on_exceeded_action == "escalate"
    assert snap2.escalate_role == "FinanceLead"


def test_python_world_simulator_and_domain_topology(tmp_path: Path):
    v1_aorg = REPO_ROOT / "examples/EnterpriseOrderFlow/order-flow.aorg"
    b1 = _build_bundle(v1_aorg, tmp_path / "order-v1.orgir.json")

    rep_a = simulate_world(b1, runs=40, seed=99)
    rep_b = simulate_world(b1, runs=40, seed=99)
    assert rep_a.runs == 40
    assert rep_a.latency_p95_ms == rep_b.latency_p95_ms
    assert rep_a.mean_cost_usd == rep_b.mean_cost_usd
    assert rep_a.total_role_tasks_assigned == rep_b.total_role_tasks_assigned

    topo = build_topology(b1)
    dom_names = {d["name"] for d in topo["domains"]}
    assert dom_names == {"Intake", "Fulfillment"}


def test_python_upgrade_bundle_migrate_in_place_and_drain_in_flight(tmp_path: Path):
    v1_aorg = REPO_ROOT / "examples/EnterpriseOrderFlow/order-flow.aorg"
    v2_aorg = REPO_ROOT / "examples/EnterpriseOrderFlow/order-flow-v2.aorg"
    bindings = REPO_ROOT / "examples/EnterpriseOrderFlow/bindings/aorg.dev.toml"
    b1 = _build_bundle(v1_aorg, tmp_path / "order-v1.orgir.json")
    b2 = _build_bundle(v2_aorg, tmp_path / "order-v2.orgir.json")

    assert find_migration(b2, "1.0.0") is not None

    shipped = []
    with AutoOrgLangGraphEngine(
        b1,
        bindings,
        tools={"ShippingApi": lambda op, ctx, args: shipped.append(args) or "ok"},
        role_task_handler=lambda req: {"approved": True, "principal": "cfo", "reason": "ok"},
        proof_policy=ProofPolicy.DEV_BFS,
    ) as eng:
        eng.submit_external("ORD-1", "Customer", "IntakeActor", "OrderSubmitted", {"order_id": "ORD-1", "amount": 1200, "risk": 0.25}, envelope_id="e-ord-1")
        affected = eng.upgrade_bundle(b2, policy="migrate_in_place")
        assert affected >= 1
        st = eng.actor_states["IntakeActor"]["ORD-1"].fields
        assert st["settled_amount"] == 1200
        assert st["fulfillment_tier"] == "Express"
        assert "legacy_checked" not in st

    # Drain-in-flight pins existing key ORD-1 on v1 schema while ORD-2 uses v2 schema
    with AutoOrgLangGraphEngine(
        b1,
        bindings,
        tools={"ShippingApi": lambda op, ctx, args: "ok"},
        role_task_handler=lambda req: {"approved": True, "principal": "cfo", "reason": "ok"},
        proof_policy=ProofPolicy.DEV_BFS,
    ) as eng:
        eng.submit_external("ORD-1", "Customer", "IntakeActor", "OrderSubmitted", {"order_id": "ORD-1", "amount": 900, "risk": 0.20}, envelope_id="e-d1")
        eng.upgrade_bundle(b2, policy="drain_in_flight")
        eng.submit_external("ORD-2", "Customer", "IntakeActor", "OrderSubmitted", {"order_id": "ORD-2", "amount": 750, "risk": 0.20}, envelope_id="e-d2")
        st1 = eng.actor_states["IntakeActor"]["ORD-1"].fields
        st2 = eng.actor_states["IntakeActor"]["ORD-2"].fields
        assert "approved_amount" in st1 and "settled_amount" not in st1
        assert st2["settled_amount"] == 750


def test_second_replica_adopts_migrated_state_without_reinitializing_fields(tmp_path: Path):
    from autoorg_core.actor_store import InMemoryActorStateStore
    from autoorg_core.kernel import ActorInstanceState

    class SharedStore(InMemoryActorStateStore):
        is_distributed = True

    root = REPO_ROOT / "examples/EnterpriseOrderFlow"
    before = _build_bundle(root / "order-flow.aorg", tmp_path / "before.json")
    after = _build_bundle(root / "order-flow-v2.aorg", tmp_path / "after.json")
    store = SharedStore()
    store.save_state("IntakeActor", "k", ActorInstanceState({"approved_amount": 1200, "legacy_checked": True}))

    def replica():
        return AutoOrgLangGraphEngine(before, root / "bindings/aorg.dev.toml", actor_store=store,
                                     tools={"ShippingApi": lambda *args: "ok"}, proof_policy=ProofPolicy.DEV_BFS)

    with replica() as first, replica() as second:
        assert first.upgrade_bundle(after) == 1
        state = store.load_one("IntakeActor", "k").state.clone()
        state.fields["fulfillment_tier"] = "Standard"
        store.save_state("IntakeActor", "k", state)
        assert second.upgrade_bundle(after) == 0
        assert second.actor_states["IntakeActor"]["k"].fields["fulfillment_tier"] == "Standard"
        assert store.load_one("IntakeActor", "k").state.fields["settled_amount"] == 1200


def test_python_pricing_validation_and_judge_simulation_and_budget_preservation(tmp_path: Path):
    from autoorg_core.bindings import OrgBindingsValidationError

    # Issue #4: Python parse_bindings must reject negative pricing fields
    with pytest.raises(OrgBindingsValidationError, match="input_usd_per_1m"):
        parse_bindings({"models": {"tiers": {"fast": {"input_usd_per_1m": -1.0}}}})
    with pytest.raises(OrgBindingsValidationError, match="cost_usd_per_call"):
        parse_bindings({"tools": {"PayApi": {"cost_usd_per_call": -0.5}}})

    # Issue #6: simulator.py must handle $type judge questions (noul/choice/score) without KeyError('kind')
    desk_aorg = REPO_ROOT / "examples/SimpleSupportDesk/desk.aorg"
    b = _build_bundle(desk_aorg, tmp_path / "desk_sim.orgir.json")
    rep = simulate_world(b, runs=15, seed=7)
    assert rep.runs == 15
    assert rep.mean_cost_usd > 0.0

    # Issue #4: budget ledgers must survive upgrade_bundle without resetting spend
    v1_aorg = REPO_ROOT / "examples/EnterpriseOrderFlow/order-flow.aorg"
    v2_aorg = REPO_ROOT / "examples/EnterpriseOrderFlow/order-flow-v2.aorg"
    bindings = REPO_ROOT / "examples/EnterpriseOrderFlow/bindings/aorg.dev.toml"
    b1 = _build_bundle(v1_aorg, tmp_path / "p_v1.orgir.json")
    b2 = _build_bundle(v2_aorg, tmp_path / "p_v2.orgir.json")
    with AutoOrgLangGraphEngine(
        b1,
        bindings,
        tools={"ShippingApi": lambda op, ctx, args: "ok"},
        role_task_handler=lambda req: {"approved": True, "principal": "cfo", "reason": "ok"},
        proof_policy=ProofPolicy.DEV_BFS,
    ) as eng:
        eng.submit_external("ORD-1", "Customer", "IntakeActor", "OrderSubmitted", {"order_id": "ORD-1", "amount": 1200, "risk": 0.25}, envelope_id="e-b1")
        spend_before = eng.budgets.get_snapshot("ORD-1").total_usd
        assert spend_before >= 0.04
        eng.upgrade_bundle(b2, policy="migrate_in_place")
        assert eng.budgets.get_snapshot("ORD-1").total_usd == spend_before

