"""Fault the engine's recorders, leaving the stdio adapter and its evidence untouched."""
import sys

from autoorg.engine import AutoOrgLangGraphEngine
from autoorg.budget_gate import BudgetGate
from autoorg.tck_recovery import run_recovery
from autoorg_core.tck_adapter import run_stdio_tck_adapter


if sys.argv[1] == "budget":
    def bypass_tool_admission(self, adapter, tool_name, op_name, ctx, args):
        return adapter(op_name, ctx, args), None

    BudgetGate.invoke_tool = bypass_tool_admission
elif sys.argv[1] == "escalation":
    escalate = AutoOrgLangGraphEngine._record_escalation

    def lose_model_escalation(self, escalation):
        if ":ModelError:" not in escalation:
            escalate(self, escalation)

    AutoOrgLangGraphEngine._record_escalation = lose_model_escalation
else:
    record = AutoOrgLangGraphEngine._record_flight

    def lose_dedup(self, corr_id, principal, kind, detail, **usage):
        if kind != "ACTOR_DEDUP":
            record(self, corr_id, principal, kind, detail, **usage)

    AutoOrgLangGraphEngine._record_flight = lose_dedup

run_stdio_tck_adapter(recovery_runner=run_recovery, runtime_name="faulty-langgraph", engine_factory=AutoOrgLangGraphEngine)
