"""Break the real LangGraph engine's grants or private store isolation, not its TCK responses."""
import sys

from autoorg.engine import AutoOrgLangGraphEngine
from autoorg_core.memory_backends import MemoryGrants, ScopedMemoryBroker
from autoorg.tck_recovery import run_recovery
from autoorg_core.tck_adapter import run_stdio_tck_adapter


if sys.argv[1] == "grants":
    allow = MemoryGrants.allow

    def grant_append(self, principal, claimed, store_name, mode):
        if (principal, store_name, mode) == ("Reader", "AuditTrail", "append"):
            return True
        return allow(self, principal, claimed, store_name, mode)

    MemoryGrants.allow = grant_append
else:
    read = ScopedMemoryBroker.read_private

    def ignore_caller(self, caller_agent, owner_agent, store_name):
        return read(self, owner_agent, owner_agent, store_name)

    ScopedMemoryBroker.read_private = ignore_caller

run_stdio_tck_adapter(recovery_runner=run_recovery, runtime_name="faulty-langgraph", engine_factory=AutoOrgLangGraphEngine)
