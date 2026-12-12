"""
Declarative `[checkpointer]` factory for `AutoOrgLangGraphEngine`:
  - `memory`   (default `MemorySaver`)
  - `sqlite`   (`langgraph-checkpoint-sqlite` / `[sqlite]` extra)
  - `postgres` (`langgraph-checkpoint-postgres` / `[postgres]` extra)
"""
from __future__ import annotations

from pathlib import Path
from typing import Any, Callable

from langgraph.checkpoint.memory import MemorySaver


def create_checkpointer(cfg: dict[str, Any] | None, base_dir: Path) -> tuple[Any, Callable[[], None]]:
    if not cfg:
        return MemorySaver(), (lambda: None)

    backend = str(cfg.get("backend", "memory")).strip().lower()
    if backend in ("memory", "in_memory"):
        return MemorySaver(), (lambda: None)

    if backend == "sqlite":
        try:
            import sqlite3
            from langgraph.checkpoint.sqlite import SqliteSaver  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError(
                "SQLite checkpointer requires the [sqlite] extra: pip install 'autoorg-langgraph[sqlite]'"
            ) from exc
        rel = cfg.get("path", "data/checkpoints.db")
        db_path = Path(rel) if Path(rel).is_absolute() else (base_dir / rel).resolve()
        db_path.parent.mkdir(parents=True, exist_ok=True)
        conn = sqlite3.connect(str(db_path), check_same_thread=False)
        try:
            saver = SqliteSaver(conn)
            saver.setup()
        except Exception:
            conn.close()
            raise
        return saver, conn.close

    if backend == "postgres":
        try:
            import psycopg  # type: ignore[import-not-found]
            from langgraph.checkpoint.postgres import PostgresSaver  # type: ignore[import-not-found]
        except ImportError as exc:
            raise ImportError(
                "Postgres checkpointer requires the [postgres] extra: pip install 'autoorg-langgraph[postgres]'"
            ) from exc
        conn_str = cfg.get("connection_string")
        if not conn_str:
            raise ValueError("[checkpointer] backend='postgres' requires 'connection_string'")
        conn = psycopg.connect(conn_str, autocommit=True, prepare_threshold=0)
        try:
            saver = PostgresSaver(conn)
            saver.setup()
        except Exception:
            conn.close()
            raise
        return saver, conn.close

    raise ValueError(f"Unsupported [checkpointer] backend '{backend}'. Expected 'memory', 'sqlite', or 'postgres'.")
