from concurrent.futures import ThreadPoolExecutor
from dataclasses import FrozenInstanceError
from threading import Event

import pytest

from autoorg_core.bindings import OrgBindingsConfig, ToolBindingEntry
from autoorg_core.budget import CorrelationBudgetTracker, ToolBudgetExceededError, ToolHistoryStats


BUDGETS = [{"name": "Cap", "maxUsdPerCorrelation": 1.0}]


def job_price(usd):
    return OrgBindingsConfig(tools={"Job": ToolBindingEntry(cost_usd_per_call=usd)})


@pytest.mark.parametrize("initial_cap, initial_cost", [(False, 0.0), (True, 0.0), (True, 0.25)])
def test_retry_keeps_the_original_charge_across_price_changes(initial_cap, initial_cost):
    tracker = CorrelationBudgetTracker(
        BUDGETS if initial_cap else [],
        bindings=job_price(initial_cost),
    )
    with tracker.reserve_tool_call("run", "Job", "effect"):
        assert tracker.get_snapshot("run").reserved_usd == initial_cost

    tracker.update_rules(BUDGETS, bindings=job_price(0.75))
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


def test_finalize_preserves_the_ledger_and_refuses_all_further_tool_charges():
    tracker = CorrelationBudgetTracker(BUDGETS, ir_tools=[{"name": "Job", "costUsd": 0.75}])
    assert not tracker.try_finalize_tool_history("unknown")
    assert tracker.tool_history_stats() == ToolHistoryStats(0, 0, 0, 0)
    tracker.record_usage("run", 42, 0)
    tracker.restore_tool_charge("run", "Job", "restored")
    with tracker.reserve_tool_call("run", "Free", "free"):
        pass
    with pytest.raises(ToolBudgetExceededError):
        with tracker.reserve_tool_call("run", "Job", "over-cap"):
            pytest.fail("Denied calls must never dispatch")
    before = tracker.get_snapshot("run")
    stats = tracker.tool_history_stats()
    assert stats == ToolHistoryStats(1, 0, 2, 0)
    with pytest.raises(FrozenInstanceError):
        stats.replay_keys = 0

    assert tracker.try_finalize_tool_history("run")
    assert tracker.try_finalize_tool_history("run")
    tracker.update_rules([], ir_tools=[{"name": "Free", "costUsd": 2.0}])
    with pytest.raises(RuntimeError, match="finalized"):
        with tracker.reserve_tool_call("run", "Free", "free"):
            pytest.fail("A retired key must never dispatch")
    with pytest.raises(RuntimeError, match="finalized"):
        tracker.restore_tool_charge("run", "Free", "free")
    with pytest.raises(RuntimeError, match="finalized"):
        tracker.record_tool_call("run", "Free")
    after = tracker.get_snapshot("run")
    assert (after.total_usd, after.reserved_usd, after.total_tokens) == (0.75, 0, 42)
    assert after.breached and after.breach_reason == before.breach_reason
    assert tracker.tool_history_stats() == ToolHistoryStats(1, 1, 0, 0)
    assert stats.replay_keys == 2


@pytest.mark.parametrize("key,price", [("effect", 0.75), ("effect", 0.0), (None, 0.0)])
def test_finalization_refuses_in_flight_reservations_including_free_calls_and_replays(key, price):
    tracker = CorrelationBudgetTracker(ir_tools=[{"name": "Job", "costUsd": price}])
    entered, finish = Event(), Event()

    def overlap():
        with tracker.reserve_tool_call("run", "Job", key):
            entered.set()
            assert finish.wait(10)
            raise OSError("unknown remote outcome")

    with ThreadPoolExecutor(max_workers=1) as pool:
        try:
            with tracker.reserve_tool_call("run", "Job", key):
                assert not tracker.try_finalize_tool_history("run")
                future = pool.submit(overlap)
                assert entered.wait(5)
                assert tracker.tool_history_stats().active_reservations == 2
                assert not tracker.try_finalize_tool_history("run")
            assert tracker.get_snapshot("run").reserved_usd == 0
            assert tracker.tool_history_stats().active_reservations == 1
            assert not tracker.try_finalize_tool_history("run")
        finally:
            finish.set()
        with pytest.raises(OSError, match="unknown remote outcome"):
            future.result(timeout=5)
    assert tracker.get_snapshot("run").total_usd == price
    assert tracker.tool_history_stats() == ToolHistoryStats(1, 0, int(key is not None), 0)
    assert tracker.try_finalize_tool_history("run")
    assert tracker.tool_history_stats() == ToolHistoryStats(1, 1, 0, 0)
