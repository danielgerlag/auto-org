"""Misconfigure a live host; the normal adapter still records the calls and actor state."""
from pathlib import Path
import sys

from autoorg import engine
from autoorg.tck_recovery import run_recovery
from autoorg_core.tck_adapter import run_stdio_tck_adapter


fault = sys.argv[1]
if fault == "drop-tunables":
    engine.validate_against_bundle = lambda *args, **kwargs: {}


class FaultyHost(engine.AutoOrgLangGraphEngine):
    def __init__(self, bundle, bindings_path, **kwargs):
        super().__init__(bundle, bindings_path, **kwargs)
        self.candidate = None
        if fault == "live-shadow" and self.tunable_overrides:
            path = Path(bindings_path).parent / self.bindings.shadow.tunables_file
            self.candidate = engine.AutoOrgLangGraphEngine(bundle, path, **kwargs)

    def submit_external(self, *args, **kwargs):
        result = super().submit_external(*args, **kwargs)
        if self.candidate:
            self.candidate.submit_external(*args, **kwargs)
        return result

    def hot_swap_bundle(self, next_bundle):
        if fault != "stale-law" or self.bundle["contractSha256"] != next_bundle["contractSha256"]:
            super().hot_swap_bundle(next_bundle)

    def close(self):
        if self.candidate:
            self.candidate.close()
        super().close()


run_stdio_tck_adapter(recovery_runner=run_recovery, runtime_name="faulty-langgraph", engine_factory=FaultyHost)
