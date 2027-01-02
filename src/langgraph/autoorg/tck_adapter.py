"""Python LangGraph TCK adapter entrypoint (`python -m autoorg.tck_adapter`)."""
from autoorg_core.tck_adapter import run_stdio_tck_adapter
from .engine import AutoOrgLangGraphEngine
from .tck_recovery import run_recovery
from .tck_model import run_model

if __name__ == "__main__":
    import sys
    if sys.argv[1:2] == ["--handoff-v1"]:
        from .tck_handoff import run
        run(sys.argv[2:])
        sys.exit(0)
    run_stdio_tck_adapter(
        runtime_name="autoorg-langgraph/python",
        engine_factory=AutoOrgLangGraphEngine,
        model_runner=run_model,
        handoff_postgres=True,
        recovery_runner=run_recovery,
    )
