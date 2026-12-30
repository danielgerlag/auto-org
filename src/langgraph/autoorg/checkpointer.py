"""
Declarative `[checkpointer]` factory for `AutoOrgLangGraphEngine`:
  - `memory`   (default `MemorySaver`)
  - `sqlite`   (`langgraph-checkpoint-sqlite` / `[sqlite]` extra)
  - `postgres` (`langgraph-checkpoint-postgres` / `[postgres]` extra)
"""
from __future__ import annotations

from pathlib import Path
from typing import Any, Callable

from autoorg_core.bindings import CheckpointerBindingEntry, resolve_path
from langgraph.checkpoint.memory import MemorySaver


def create_checkpointer(binding: CheckpointerBindingEntry, base_dir: Path) -> tuple[Any, Callable[[], None]]:
    if binding.backend == "memory":
        return MemorySaver(), (lambda: None)

    if binding.backend == "sqlite":
        try:
            import sqlite3
            from langgraph.checkpoint.sqlite import SqliteSaver  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError(
                "SQLite checkpointer requires the [sqlite] extra: pip install 'autoorg-langgraph[sqlite]'"
            ) from exc
        db_path = resolve_path(binding.path or "data/checkpoints.db", base_dir)
        db_path.parent.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(str(db_path), check_same_thread=False)
        try:
            saver = SqliteSaver(conn)
            saver.setup()
        except Exception:
            conn.close()
            raise
        return saver, conn.close

    if binding.backend == "postgres":
        try:
            import psycopg  # type: ignore[import-not-found]
            from langgraph.checkpoint.postgres import PostgresSaver  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError(
                "Postgres checkpointer requires the [postgres] extra: pip install 'autoorg-langgraph[postgres]'"
            ) from exc
        if not binding.connection_string:
            raise ValueError("[checkpointer] backend='postgres' requires 'connection_string'")
        conn = psycopg.connect(binding.connection_string, autocommit=True, prepare_threshold=0)
        try:
            saver = PostgresSaver(conn)
            saver.setup()
        except Exception:
            conn.close()
            raise
        return saver, conn.close

    raise ValueError(f"Unsupported [checkpointer] backend '{binding.backend}'. Expected 'memory', 'sqlite', or 'postgres'.")
