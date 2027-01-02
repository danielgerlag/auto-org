"""Introduce a storage or retry policy fault before starting the real LangGraph adapter."""
import sys
from dataclasses import replace

from autoorg.engine import AutoOrgLangGraphEngine
from autoorg_core import actor_store
from autoorg_core.internal_delivery import InternalDeliveryController
from autoorg_core.outbox_retry import OutboxRetryPolicy
from autoorg.tck_recovery import run_recovery
from autoorg_core.tck_adapter import run_stdio_tck_adapter


fault = sys.argv[1]
if fault == "duplicate":
    from autoorg_core.kernel import TurnSession

    original_rebase = TurnSession.rebase_state

    def rebase(self, fresh):
        fresh.processed_envelope_ids.discard(self.env.envelope_id)
        original_rebase(self, fresh)

    TurnSession.rebase_state = rebase
elif fault == "overtake":
    from autoorg.outbox_leases import OutboxDeliveryLeases

    OutboxDeliveryLeases._earlier_tool_batch = staticmethod(lambda pending, candidate: None)
elif fault == "extend":
    original_policy = OutboxRetryPolicy.from_binding
    OutboxRetryPolicy.from_binding = staticmethod(lambda binding: replace(original_policy(binding), window_seconds=24 * 3600))
elif fault == "extra-hop":
    original_init = InternalDeliveryController.__init__

    def initialize(self, org_name, binding):
        if binding.max_hops == 3:
            binding = replace(binding, max_hops=4)
        original_init(self, org_name, binding)

    InternalDeliveryController.__init__ = initialize
else:
    original = actor_store._deserialize_entry

    def load(raw):
        entry = original(raw)
        if fault == "forget":
            entry.state.processed_envelope_ids.clear()
        for batch in entry.pending_batches:
            if fault == "reverse":
                batch["effects"].reverse()
            if fault == "rotate" and batch.get("attempts") == 50:
                batch["effects"][0]["idempotency_key"] = "rotated"
        return entry

    actor_store._deserialize_entry = load

run_stdio_tck_adapter(recovery_runner=run_recovery, runtime_name="faulty-langgraph", engine_factory=AutoOrgLangGraphEngine)
