"""Python LangGraph TCK adapter entrypoint (`python -m autoorg.tck_adapter`)."""
from autoorg_core.tck_adapter import run_stdio_tck_adapter
from .engine import AutoOrgLangGraphEngine

if __name__ == "__main__":
    run_stdio_tck_adapter(
        runtime_name="autoorg-langgraph/python",
        engine_factory=AutoOrgLangGraphEngine,
    )
