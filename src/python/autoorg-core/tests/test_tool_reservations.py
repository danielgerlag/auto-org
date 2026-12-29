import pytest

from autoorg_core.budget import CorrelationBudgetTracker, ToolBudgetExceededError


BUDGETS = [{"name": "Cap", "maxUsdPerCorrelation": 1.0}]


@pytest.mark.parametrize("initial_cap, initial_cost", [(False, 0.0), (True, 0.0), (True, 0.25)])
def test_retry_keeps_the_original_charge_across_price_changes(initial_cap, initial_cost):
    tracker = CorrelationBudgetTracker(
        BUDGETS if initial_cap else [],
        bindings={"tools": {"Job": {"cost_usd_per_call": initial_cost}}},
    )
    with tracker.reserve_tool_call("run", "Job", "effect"):
        assert tracker.get_snapshot("run").reserved_usd == initial_cost

    tracker.update_rules(BUDGETS, bindings={"tools": {"Job": {"cost_usd_per_call": 0.75}}})
    with tracker.reserve_tool_call("run", "Job", "effect"):
        assert tracker.get_snapshot("run").reserved_usd == 0
    assert tracker.get_snapshot("run").total_usd == initial_cost

    with tracker.reserve_tool_call("run", "Job", "other"):
        assert tracker.get_snapshot("run").reserved_usd == 0.75
    assert tracker.get_snapshot("run").total_usd == initial_cost + 0.75


def test_restored_free_effect_stays_free_when_a_price_is_introduced():
    tracker = CorrelationBudgetTracker()
    tracker.restore_tool_charge("run", "Job", "effect")
    tracker.update_rules(BUDGETS, ir_tools=[{"name": "Job", "costUsd": 1.25}])
    tracker.restore_tool_charge("run", "Job", "effect")
    with tracker.reserve_tool_call("run", "Job", "effect"):
        assert tracker.get_snapshot("run").reserved_usd == 0
    assert tracker.get_snapshot("run").total_usd == 0
    with pytest.raises(ToolBudgetExceededError):
        with tracker.reserve_tool_call("run", "Job", "other"):
            pytest.fail("A new effect must use the new price")
