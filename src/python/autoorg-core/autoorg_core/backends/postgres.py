"""PostgreSQL and pgvector persistence backends for `autoorg-langgraph` (`[postgres]` extra)."""
from __future__ import annotations

from contextlib import contextmanager
from datetime import datetime, timedelta, timezone
import hashlib
import json
import math
import re
import time
import uuid
from typing import Any, Callable

from ..actor_store import ActorStateStore, PersistedActorEntry, _deserialize_entry, serialize_actor_entry
from ..kernel import ActorInstanceState
from ..memory_backends import MemoryBackendBase, validate_embedding
from ..thread_store import ThreadStore


def _import_psycopg():
    try:
        import psycopg  # type: ignore[import-not-found]
        return psycopg
    except ImportError as exc:
        raise ImportError("PostgreSQL backend requires [postgres] extra: pip install 'autoorg-langgraph[postgres]'") from exc


def _deterministic_local_vector(text: str, dims: int) -> list[float]:
    v = [0.0] * dims
    if dims <= 0:
        raise ValueError("Embedding dimensions must be positive")
    for tok in re.findall(r"[a-z0-9_]+", text.lower()):
        idx = int.from_bytes(hashlib.sha256(tok.encode("utf-8")).digest()[:4], "little") % dims
        v[idx] += 1.0
    norm = math.sqrt(sum(x * x for x in v))
    if norm > 0:
        return [x / norm for x in v]
    v[0] = 1.0
    return v


def _fmt_vec(vec: list[float]) -> str:
    return "[" + ",".join(f"{x:.17g}" for x in vec) + "]"


class PostgresActorStateStore(ActorStateStore):
    is_distributed: bool = True
    capabilities = {**ActorStateStore.capabilities, "durability": "transactional",
                    "turn_coordination": "postgres-advisory-lock"}

    def __init__(self, connection_string: str) -> None:
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_actors (
                    actor_name TEXT NOT NULL,
                    actor_key TEXT NOT NULL,
                    payload_json JSONB NOT NULL,
                    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    PRIMARY KEY (actor_name, actor_key)
                )
                """
            )
            # Shared with .NET PostgresActorStateStore: mixed replicas lease batches through the same rows.
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_outbox_claims (
                    actor_name TEXT NOT NULL,
                    actor_key TEXT NOT NULL,
                    batch_id TEXT NOT NULL,
                    claimed_by TEXT NOT NULL,
                    claimed_until TIMESTAMPTZ NOT NULL,
                    PRIMARY KEY (actor_name, actor_key, batch_id)
                )
                """
            )

    def load_all(self) -> list[PersistedActorEntry]:
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute("SELECT payload_json::text FROM autoorg_actors").fetchall()
        return [_deserialize_entry(json.loads(raw_json)) for (raw_json,) in rows]

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        with self._psycopg.connect(self._conn_str) as conn:
            row = conn.execute(
                "SELECT payload_json::text FROM autoorg_actors WHERE actor_name = %s AND actor_key = %s",
                (actor_name, key),
            ).fetchone()
        if not row:
            return None
        return _deserialize_entry(json.loads(row[0]))

    @contextmanager
    def acquire_distributed_lock(self, actor_name: str, key: str):
        lock_key = f"autoorg:actor:{actor_name}:{key}"
        conn = self._psycopg.connect(self._conn_str, autocommit=True)
        try:
            conn.execute("SELECT pg_advisory_lock(hashtext(%s))", (lock_key,))
            try:
                yield
            finally:
                try:
                    conn.execute("SELECT pg_advisory_unlock(hashtext(%s))", (lock_key,))
                except Exception:
                    pass
        finally:
            conn.close()

    def load_stale_pending_outboxes(self, min_age_seconds: float = 3.0) -> list[PersistedActorEntry]:
        entries: list[PersistedActorEntry] = []
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            rows = conn.execute(
                """
                SELECT jsonb_set(payload_json, '{pending_batches}',
                    (SELECT jsonb_agg(b) FROM jsonb_array_elements(payload_json->'pending_batches') b
                     WHERE (b->>'created_at_utc')::timestamptz <= NOW() - (%s * INTERVAL '1 second')))::text
                FROM autoorg_actors
                WHERE EXISTS (SELECT 1 FROM jsonb_array_elements(payload_json->'pending_batches') b
                     WHERE (b->>'created_at_utc')::timestamptz <= NOW() - (%s * INTERVAL '1 second')
                       AND NOT EXISTS (
                           SELECT 1 FROM autoorg_outbox_claims c
                           WHERE c.actor_name = autoorg_actors.actor_name AND c.actor_key = autoorg_actors.actor_key
                             AND c.batch_id = b->>'batch_id' AND c.claimed_until > NOW()))
                """,
                (max(0, float(min_age_seconds)), max(0, float(min_age_seconds))),
            ).fetchall()
        for (raw,) in rows:
            entries.append(_deserialize_entry(json.loads(raw)))
        return entries

    def commit(self, actor_name: str, key: str, state: ActorInstanceState, batch: dict[str, Any] | None) -> None:
        payload = serialize_actor_entry(PersistedActorEntry(actor_name, key, state, [batch] if batch else []))
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute(
                """
                INSERT INTO autoorg_actors (actor_name, actor_key, payload_json, updated_at)
                VALUES (%s, %s, %s::jsonb, NOW())
                ON CONFLICT (actor_name, actor_key) DO UPDATE SET
                    payload_json = jsonb_set(EXCLUDED.payload_json, '{pending_batches}',
                        autoorg_actors.payload_json->'pending_batches' ||
                        (SELECT COALESCE(jsonb_agg(incoming), '[]'::jsonb)
                         FROM jsonb_array_elements(EXCLUDED.payload_json->'pending_batches') incoming
                         WHERE NOT EXISTS (
                             SELECT 1 FROM jsonb_array_elements(autoorg_actors.payload_json->'pending_batches') old
                             WHERE old->>'batch_id' = incoming->>'batch_id'))),
                    updated_at = NOW()
                """,
                (actor_name, key, json.dumps(payload, allow_nan=False)),
            )

    def acknowledge(self, actor_name: str, key: str, batch_id: str, owner: str | None = None) -> None:
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("""UPDATE autoorg_actors
                SET payload_json=jsonb_set(payload_json,'{pending_batches}',
                    (SELECT COALESCE(jsonb_agg(batch),'[]'::jsonb)
                     FROM jsonb_array_elements(payload_json->'pending_batches') batch
                     WHERE batch->>'batch_id' <> %s))
                WHERE actor_name=%s AND actor_key=%s""", (batch_id, actor_name, key))
            # With an owner, a deliverer whose lease was taken over leaves the new holder's claim alone.
            conn.execute("""DELETE FROM autoorg_outbox_claims WHERE actor_name=%s AND actor_key=%s AND batch_id=%s
                AND (%s::text IS NULL OR claimed_by = %s)""", (actor_name, key, batch_id, owner, owner))

    def try_claim_batch(self, actor_name: str, key: str, batch_id: str, owner: str, lease_sec: float) -> bool:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            row = conn.execute(
                """
                INSERT INTO autoorg_outbox_claims (actor_name, actor_key, batch_id, claimed_by, claimed_until)
                VALUES (%s, %s, %s, %s, NOW() + (%s * INTERVAL '1 second'))
                ON CONFLICT (actor_name, actor_key, batch_id) DO UPDATE
                    SET claimed_by = EXCLUDED.claimed_by, claimed_until = EXCLUDED.claimed_until
                    WHERE autoorg_outbox_claims.claimed_by = EXCLUDED.claimed_by
                       OR autoorg_outbox_claims.claimed_until <= NOW()
                RETURNING 1
                """,
                (actor_name, key, batch_id, owner, max(1.0, float(lease_sec))),
            ).fetchone()
        return row is not None

    def release_batch_claim(self, actor_name: str, key: str, batch_id: str, owner: str) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                "DELETE FROM autoorg_outbox_claims WHERE actor_name=%s AND actor_key=%s AND batch_id=%s AND claimed_by=%s",
                (actor_name, key, batch_id, owner),
            )


class PostgresThreadStore(ThreadStore):
    capabilities = {**ThreadStore.capabilities, "durability": "transactional",
                    "turn_coordination": "postgres-advisory-lock"}
    def __init__(self, connection_string: str, ttl_hours: float | None = None) -> None:
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        self._ttl = timedelta(hours=ttl_hours) if ttl_hours else None
        self.backend_description = f"postgres (ttl={ttl_hours}h)" if ttl_hours else "postgres"
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_threads (
                    agent_name TEXT NOT NULL,
                    thread_key TEXT NOT NULL,
                    session_json JSONB NOT NULL,
                    saved_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    PRIMARY KEY (agent_name, thread_key)
                )
                """
            )

    @contextmanager
    def acquire_distributed_lock(self, agent_name: str, thread_key: str):
        lock_key = f"autoorg:thread:{agent_name}:{thread_key}"
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute("SELECT pg_advisory_lock(hashtext(%s))", (lock_key,))
            try:
                yield
            finally:
                conn.execute("SELECT pg_advisory_unlock(hashtext(%s))", (lock_key,))

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            row = conn.execute(
                "SELECT session_json::text, saved_at FROM autoorg_threads WHERE agent_name = %s AND thread_key = %s",
                (agent_name, thread_key),
            ).fetchone()
            if not row:
                return None
            raw_json, saved_at = row
            if self._ttl is not None and (datetime.now(timezone.utc) - saved_at) > self._ttl:
                conn.execute("DELETE FROM autoorg_threads WHERE agent_name = %s AND thread_key = %s", (agent_name, thread_key))
                return None
            parsed = json.loads(raw_json)
            return parsed["history"] if isinstance(parsed, dict) and "history" in parsed else parsed

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        payload = json.dumps({"history": history})
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                INSERT INTO autoorg_threads (agent_name, thread_key, session_json, saved_at)
                VALUES (%s, %s, %s::jsonb, NOW())
                ON CONFLICT (agent_name, thread_key) DO UPDATE SET
                    session_json = EXCLUDED.session_json,
                    saved_at = NOW()
                """,
                (agent_name, thread_key, payload),
            )

    def delete(self, agent_name: str, thread_key: str) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                "DELETE FROM autoorg_threads WHERE agent_name = %s AND thread_key = %s",
                (agent_name, thread_key),
            )

    def list_keys(self, agent_name: str) -> list[str]:
        now = datetime.now(timezone.utc)
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT thread_key, saved_at FROM autoorg_threads WHERE agent_name = %s ORDER BY thread_key",
                (agent_name,),
            ).fetchall()
        return [k for k, ts in rows if self._ttl is None or (now - ts) <= self._ttl]


class PostgresKvMemoryBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "transactional", "curation": "atomic"}
    def __init__(self, store_name: str, kind: str, connection_string: str) -> None:
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        self.store_name = store_name
        self.kind = kind
        self.backend_description = f"postgres_kv ({store_name})"
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_memory_kv (
                    store_name TEXT NOT NULL,
                    entry_key TEXT NOT NULL,
                    content TEXT NOT NULL,
                    author TEXT NOT NULL,
                    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    PRIMARY KEY (store_name, entry_key)
                );
                CREATE TABLE IF NOT EXISTS autoorg_memory_staged (
                    id BIGSERIAL PRIMARY KEY,
                    store_name TEXT NOT NULL,
                    author TEXT NOT NULL,
                    content TEXT NOT NULL,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );
                """
            )

    def read_all(self) -> list[str]:
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT entry_key, content FROM autoorg_memory_kv WHERE store_name = %s ORDER BY entry_key",
                (self.store_name,),
            ).fetchall()
        return [f"{k}={c}" if self.kind == "Kv" else c for k, c in rows]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        if self.kind == "Kv":
            with self._psycopg.connect(self._conn_str) as conn:
                row = conn.execute("SELECT entry_key,content FROM autoorg_memory_kv WHERE store_name=%s AND entry_key=%s",
                                   (self.store_name, query_text.strip())).fetchone()
            if row:
                return [f"{row[0]}={row[1]}"]
        return super().query(query_text, top_k)

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        ek = key if key is not None else uuid.uuid4().hex
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                INSERT INTO autoorg_memory_kv (store_name, entry_key, content, author, updated_at)
                VALUES (%s, %s, %s, %s, NOW())
                ON CONFLICT (store_name, entry_key) DO UPDATE SET
                    content = EXCLUDED.content, author = EXCLUDED.author, updated_at = NOW()
                """,
                (self.store_name, ek, content, author),
            )

    def propose(self, content: str, author: str) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                "INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (%s, %s, %s)",
                (self.store_name, author, content),
            )

    def peek_staged(self) -> list[tuple[str, str]]:
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [(a, c) for a, c in rows]

    def clear_staged(self) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute("DELETE FROM autoorg_memory_staged WHERE store_name = %s", (self.store_name,))

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext(%s))", (f"curate:{self.store_name}",))
            rows = conn.execute(
                "SELECT id, author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id FOR UPDATE",
                (self.store_name,),
            ).fetchall()
            n = 0
            for row_id, author, entry in rows:
                if pred is None or pred(entry):
                    conn.execute("""INSERT INTO autoorg_memory_kv (store_name,entry_key,content,author)
                        VALUES (%s,%s,%s,%s) ON CONFLICT(store_name,entry_key) DO UPDATE
                        SET content=excluded.content,author=excluded.author""",
                                 (self.store_name, f"curated_{row_id}", entry, author))
                    n += 1
                conn.execute("DELETE FROM autoorg_memory_staged WHERE id = %s", (row_id,))
            return n

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        if index < 0:
            return 0
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext(%s))", (f"curate:{self.store_name}",))
            row = conn.execute(
                "SELECT id, author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id OFFSET %s LIMIT 1 FOR UPDATE",
                (self.store_name, index),
            ).fetchone()
            if row is None:
                return 0
            row_id, author, entry = row
            if promote:
                conn.execute(
                    """
                    INSERT INTO autoorg_memory_kv (store_name, entry_key, content, author, updated_at)
                    VALUES (%s, %s, %s, %s, NOW())
                    ON CONFLICT (store_name, entry_key) DO UPDATE SET
                        content = EXCLUDED.content, author = EXCLUDED.author, updated_at = NOW()
                    """,
                    (self.store_name, f"curated_{row_id}", entry, author),
                )
            conn.execute("DELETE FROM autoorg_memory_staged WHERE id = %s", (row_id,))
            conn.commit()
        return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext(%s))", (f"curate:{self.store_name}",))
            row = conn.execute(
                "SELECT id, author FROM autoorg_memory_staged WHERE store_name = %s AND content = %s ORDER BY id LIMIT 1 FOR UPDATE",
                (self.store_name, entry),
            ).fetchone()
            author = row[1] if row is not None else curator
            conn.execute(
                """
                INSERT INTO autoorg_memory_kv (store_name, entry_key, content, author, updated_at)
                VALUES (%s, %s, %s, %s, NOW())
                ON CONFLICT (store_name, entry_key) DO UPDATE SET
                    content = EXCLUDED.content, author = EXCLUDED.author, updated_at = NOW()
                """,
                (self.store_name, f"curated_{row[0]}" if row else f"curated_{uuid.uuid4().hex}", entry, author),
            )
            if row is not None:
                conn.execute("DELETE FROM autoorg_memory_staged WHERE id = %s", (row[0],))
            conn.commit()
        return 1


class PostgresPgVectorMemoryBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "transactional", "curation": "atomic"}
    def __init__(
        self,
        store_name: str,
        connection_string: str,
        embed_fn: Callable[[str], list[float] | None] | None = None,
        dimensions: int = 1536,
    ) -> None:
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        self._embed_fn = embed_fn
        self._dims = dimensions
        if dimensions <= 0:
            raise ValueError("Embedding dimensions must be positive")
        self.store_name = store_name
        self.kind = "Semantic"
        self.backend_description = f"postgres_pgvector ({store_name}, dims={dimensions})"
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute("CREATE EXTENSION IF NOT EXISTS vector")
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_memory_vectors (
                    id BIGSERIAL PRIMARY KEY,
                    store_name TEXT NOT NULL,
                    entry_key TEXT NOT NULL,
                    content TEXT NOT NULL,
                    author TEXT NOT NULL,
                    embedding vector,
                    UNIQUE (store_name, content)
                );
                CREATE TABLE IF NOT EXISTS autoorg_memory_staged (
                    id BIGSERIAL PRIMARY KEY,
                    store_name TEXT NOT NULL,
                    author TEXT NOT NULL,
                    content TEXT NOT NULL,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );
                """
            )

    def _embed(self, text: str) -> list[float]:
        if self._embed_fn is not None:
            return validate_embedding(self._embed_fn(text), self._dims)
        return _deterministic_local_vector(text, self._dims)

    def read_all(self) -> list[str]:
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT content FROM autoorg_memory_vectors WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [r[0] for r in rows]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        vlit = _fmt_vec(self._embed(query_text))
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT content FROM autoorg_memory_vectors WHERE store_name = %s ORDER BY embedding <=> %s::vector LIMIT %s",
                (self.store_name, vlit, top_k),
            ).fetchall()
        return [r[0] for r in rows]

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        vlit = _fmt_vec(self._embed(content))
        ek = key if key else uuid.uuid4().hex
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                INSERT INTO autoorg_memory_vectors (store_name, entry_key, content, author, embedding)
                VALUES (%s, %s, %s, %s, %s::vector)
                ON CONFLICT (store_name, content) DO NOTHING
                """,
                (self.store_name, ek, content, author, vlit),
            )

    def propose(self, content: str, author: str) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                "INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (%s, %s, %s)",
                (self.store_name, author, content),
            )

    def peek_staged(self) -> list[tuple[str, str]]:
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [(a, c) for a, c in rows]

    def clear_staged(self) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute("DELETE FROM autoorg_memory_staged WHERE store_name = %s", (self.store_name,))

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext(%s))", (f"curate:{self.store_name}",))
            rows = conn.execute(
                "SELECT id, author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id FOR UPDATE",
                (self.store_name,),
            ).fetchall()
            n = 0
            for row_id, author, entry in rows:
                if pred is None or pred(entry):
                    conn.execute("""INSERT INTO autoorg_memory_vectors
                        (store_name,entry_key,content,author,embedding) VALUES (%s,%s,%s,%s,%s::vector)
                        ON CONFLICT(store_name,content) DO NOTHING""",
                                 (self.store_name, f"curated_{row_id}", entry, author, _fmt_vec(self._embed(entry))))
                    n += 1
                conn.execute("DELETE FROM autoorg_memory_staged WHERE id = %s", (row_id,))
            return n

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        if index < 0:
            return 0
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext(%s))", (f"curate:{self.store_name}",))
            row = conn.execute(
                "SELECT id, author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id OFFSET %s LIMIT 1 FOR UPDATE",
                (self.store_name, index),
            ).fetchone()
            if row is None:
                return 0
            row_id, author, entry = row
            if promote:
                conn.execute("""INSERT INTO autoorg_memory_vectors
                    (store_name,entry_key,content,author,embedding) VALUES (%s,%s,%s,%s,%s::vector)
                    ON CONFLICT(store_name,content) DO NOTHING""",
                             (self.store_name, f"curated_{row_id}", entry, author, _fmt_vec(self._embed(entry))))
            conn.execute("DELETE FROM autoorg_memory_staged WHERE id = %s", (row_id,))
            return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext(%s))", (f"curate:{self.store_name}",))
            row = conn.execute(
                "SELECT id, author FROM autoorg_memory_staged WHERE store_name = %s AND content = %s ORDER BY id LIMIT 1 FOR UPDATE",
                (self.store_name, entry),
            ).fetchone()
            conn.execute("""INSERT INTO autoorg_memory_vectors
                (store_name,entry_key,content,author,embedding) VALUES (%s,%s,%s,%s,%s::vector)
                ON CONFLICT(store_name,content) DO NOTHING""",
                         (self.store_name, f"curated_{row[0]}" if row else uuid.uuid4().hex,
                          entry, row[1] if row else curator, _fmt_vec(self._embed(entry))))
            if row is not None:
                conn.execute("DELETE FROM autoorg_memory_staged WHERE id = %s", (row[0],))
            return 1


class PostgresHashLogMemoryBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "transactional", "proposals": False, "curation": "unsupported"}
    def __init__(self, store_name: str, connection_string: str) -> None:
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        self.store_name = store_name
        self.kind = "Log"
        self.backend_description = f"postgres_log ({store_name})"
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_audit_log (
                    id BIGSERIAL PRIMARY KEY,
                    store_name TEXT NOT NULL,
                    author TEXT NOT NULL,
                    content TEXT NOT NULL,
                    prev_hash TEXT NOT NULL,
                    entry_hash TEXT NOT NULL,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                )
                """
            )

    def read_all(self) -> list[str]:
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT content FROM autoorg_audit_log WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [r[0] for r in rows]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute("""SELECT content FROM (
                SELECT id,content FROM autoorg_audit_log WHERE store_name=%s ORDER BY id DESC LIMIT %s
                ) latest ORDER BY id""", (self.store_name, top_k)).fetchall()
        return [r[0] for r in rows]

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        with self._psycopg.connect(self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext(%s))", (self.store_name,))
            row = conn.execute(
                "SELECT entry_hash FROM autoorg_audit_log WHERE store_name = %s ORDER BY id DESC LIMIT 1",
                (self.store_name,),
            ).fetchone()
            prev = row[0] if row else "GENESIS"
            h = hashlib.sha256(f"{prev}|{author}|{content}".encode("utf-8")).hexdigest()
            conn.execute(
                "INSERT INTO autoorg_audit_log (store_name, author, content, prev_hash, entry_hash) VALUES (%s, %s, %s, %s, %s)",
                (self.store_name, author, content, prev, h),
            )
            conn.commit()

    def verify_hash_chain(self) -> bool:
        with self._psycopg.connect(self._conn_str) as conn:
            rows = conn.execute(
                "SELECT author, content, prev_hash, entry_hash FROM autoorg_audit_log WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        expected = "GENESIS"
        for author, content, prev, h in rows:
            if prev != expected:
                return False
            if h != hashlib.sha256(f"{prev}|{author}|{content}".encode("utf-8")).hexdigest():
                return False
            expected = h
        return True

    def propose(self, content: str, author: str) -> None:
        raise ValueError("Append-only log does not support staging proposals")

    def peek_staged(self) -> list[tuple[str, str]]:
        return []

    def clear_staged(self) -> None:
        pass

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        return 0


class PostgresReminderStore:
    """
    PostgreSQL durable reminder store matching `.NET` `PostgresReminderStore`:
    `SELECT ... FOR UPDATE SKIP LOCKED`, O(1) `SELECT MIN(next_due_at)`, and `LISTEN/NOTIFY autoorg_reminder_changed`.
    """

    NOTIFY_CHANNEL = "autoorg_reminder_changed"
    safety_reconcile_sec: float | None = 60.0
    lease_sec: float = 60.0

    def __init__(self, connection_string: str) -> None:
        import threading
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        self._stop_evt = threading.Event()
        self._listen_lock = threading.Lock()
        self._listeners: list[Callable[[], None]] = []
        self._listen_thread: threading.Thread | None = None
        with self._psycopg.connect(self._conn_str) as conn:
            with conn.cursor() as cur:
                cur.execute("SELECT pg_advisory_xact_lock(hashtext('autoorg:schema_ddl'))")
                cur.execute(
                    """
                    CREATE TABLE IF NOT EXISTS autoorg_reminders (
                        actor_name TEXT NOT NULL,
                        actor_key TEXT NOT NULL,
                        reminder_name TEXT NOT NULL,
                        correlation_id TEXT NOT NULL,
                        schedule_id TEXT NOT NULL DEFAULT '',
                        next_due_at TIMESTAMPTZ NOT NULL,
                        period_ms BIGINT NULL,
                        tick_seq BIGINT NOT NULL DEFAULT 0,
                        PRIMARY KEY (actor_name, actor_key, reminder_name)
                    );
                    ALTER TABLE autoorg_reminders ADD COLUMN IF NOT EXISTS schedule_id TEXT NOT NULL DEFAULT '';
                    CREATE INDEX IF NOT EXISTS idx_autoorg_reminders_due ON autoorg_reminders (next_due_at);
                    """
                )
            conn.commit()

    def schedule(
        self, actor_name: str, key: str, reminder_name: str,
        correlation_id: str, after_sec: float, every_sec: float | None = None,
    ) -> None:
        sched_id = uuid.uuid4().hex[:8]
        after_ms = max(0.0, after_sec * 1000.0)
        period_ms = int(every_sec * 1000.0) if (every_sec and every_sec > 0) else None
        with self._psycopg.connect(self._conn_str) as conn:
            with conn.cursor() as cur:
                cur.execute(
                    """
                    INSERT INTO autoorg_reminders (actor_name, actor_key, reminder_name, correlation_id, schedule_id, next_due_at, period_ms, tick_seq)
                    VALUES (%s, %s, %s, %s, %s, NOW() + (%s * INTERVAL '1 millisecond'), %s, 0)
                    ON CONFLICT (actor_name, actor_key, reminder_name) DO UPDATE SET
                        correlation_id = EXCLUDED.correlation_id,
                        schedule_id = EXCLUDED.schedule_id,
                        next_due_at = EXCLUDED.next_due_at,
                        period_ms = EXCLUDED.period_ms,
                        tick_seq = 0
                    """,
                    (actor_name, key, reminder_name, correlation_id, sched_id, after_ms, period_ms),
                )
                cur.execute("SELECT pg_notify(%s, %s)", (self.NOTIFY_CHANNEL, actor_name))
            conn.commit()

    def cancel(self, actor_name: str, key: str, reminder_name: str) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                "DELETE FROM autoorg_reminders WHERE actor_name = %s AND actor_key = %s AND reminder_name = %s",
                (actor_name, key, reminder_name),
            )

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        with self._psycopg.connect(self._conn_str) as conn:
            if actor_prefix is None:
                row = conn.execute("SELECT MIN(next_due_at) FROM autoorg_reminders").fetchone()
            else:
                row = conn.execute(
                    "SELECT MIN(next_due_at) FROM autoorg_reminders WHERE STARTS_WITH(actor_name, %s)",
                    (actor_prefix,),
                ).fetchone()
        if row and row[0] is not None:
            dt: datetime = row[0]
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
            return dt.timestamp()
        return None

    def claim_due(self, actor_prefix: str | None = None) -> list[Any]:
        from ..schedulers import DueReminderTick
        claimed: list[DueReminderTick] = []
        with self._psycopg.connect(self._conn_str) as conn:
            with conn.cursor() as cur:
                if actor_prefix is None:
                    cur.execute(
                        """
                        SELECT actor_name, actor_key, reminder_name, correlation_id, schedule_id, period_ms, tick_seq
                        FROM autoorg_reminders
                        WHERE next_due_at <= NOW()
                        ORDER BY next_due_at
                        LIMIT 64
                        FOR UPDATE SKIP LOCKED
                        """
                    )
                else:
                    cur.execute(
                        """
                        SELECT actor_name, actor_key, reminder_name, correlation_id, schedule_id, period_ms, tick_seq
                        FROM autoorg_reminders
                        WHERE next_due_at <= NOW() AND STARTS_WITH(actor_name, %s)
                        ORDER BY next_due_at
                        LIMIT 64
                        FOR UPDATE SKIP LOCKED
                        """,
                        (actor_prefix,),
                    )
                rows = cur.fetchall()
                claimed_at = time.time()
                for an, ak, rn, corr, sid, pms, seq in rows:
                    cur.execute(
                        """
                        UPDATE autoorg_reminders
                        SET next_due_at = NOW() + (%s * INTERVAL '1 second')
                        WHERE actor_name = %s AND actor_key = %s AND reminder_name = %s
                        """,
                        (float(self.lease_sec), an, ak, rn),
                    )
                    period = int(pms) / 1000.0 if (pms is not None and int(pms) > 0) else None
                    claimed.append(DueReminderTick(an, ak, rn, corr, int(seq) + 1, sid or "", claimed_at, period))
            conn.commit()
        return claimed

    def complete(self, tick: Any) -> None:
        match = (tick.actor_name, tick.key, tick.reminder_name, tick.schedule_id, tick.tick_seq - 1)
        where = "WHERE actor_name = %s AND actor_key = %s AND reminder_name = %s AND schedule_id = %s AND tick_seq = %s"
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            if tick.period_sec:
                conn.execute(
                    f"UPDATE autoorg_reminders SET tick_seq = %s, next_due_at = NOW() + (%s * INTERVAL '1 second') {where}",
                    (tick.tick_seq, float(tick.period_sec), *match),
                )
            else:
                conn.execute(f"DELETE FROM autoorg_reminders {where}", match)

    def list_active(self, actor_prefix: str | None = None) -> list[Any]:
        from ..schedulers import ScheduledReminderInfo
        with self._psycopg.connect(self._conn_str) as conn:
            if actor_prefix is None:
                rows = conn.execute(
                    "SELECT actor_name, actor_key, reminder_name, correlation_id, next_due_at, period_ms, tick_seq FROM autoorg_reminders ORDER BY next_due_at"
                ).fetchall()
            else:
                rows = conn.execute(
                    "SELECT actor_name, actor_key, reminder_name, correlation_id, next_due_at, period_ms, tick_seq FROM autoorg_reminders WHERE STARTS_WITH(actor_name, %s) ORDER BY next_due_at",
                    (actor_prefix,),
                ).fetchall()
        out = []
        for an, ak, rn, corr, due_dt, pms, seq in rows:
            if due_dt.tzinfo is None:
                due_dt = due_dt.replace(tzinfo=timezone.utc)
            out.append(ScheduledReminderInfo(an, ak, rn, corr, due_dt.timestamp(), int(pms) / 1000.0 if pms else None, int(seq)))
        return out

    def start_wakeup_listener(self, on_earlier_due: Callable[[], None]) -> Callable[[], None]:
        import threading
        import time as _time

        def _fanout() -> None:
            with self._listen_lock:
                snap = list(self._listeners)
            for cb in snap:
                try:
                    cb()
                except Exception:
                    pass

        def _unsub() -> None:
            with self._listen_lock:
                try:
                    self._listeners.remove(on_earlier_due)
                except ValueError:
                    pass

        with self._listen_lock:
            self._listeners.append(on_earlier_due)
            if self._listen_thread is not None:
                return _unsub

            def _listen() -> None:
                while not self._stop_evt.is_set():
                    try:
                        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
                            conn.execute(f"LISTEN {self.NOTIFY_CHANNEL}")
                            _fanout()
                            for _ in conn.notifies(timeout=2.0):
                                if self._stop_evt.is_set():
                                    return
                                _fanout()
                    except Exception:
                        _time.sleep(2.0)

            self._listen_thread = threading.Thread(target=_listen, name="aorg-pg-reminder-listen", daemon=True)
            self._listen_thread.start()
        return _unsub

    def close(self) -> None:
        self._stop_evt.set()
        if self._listen_thread is not None:
            self._listen_thread.join(timeout=2.5)
