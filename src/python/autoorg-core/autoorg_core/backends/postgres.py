"""PostgreSQL and pgvector persistence backends for `autoorg-langgraph` (`[postgres]` extra)."""
from __future__ import annotations

from contextlib import contextmanager, nullcontext
from contextvars import ContextVar
from dataclasses import replace
from datetime import datetime, timedelta, timezone
import hashlib
import json
import logging
import math
import re
import time
import uuid
from typing import Any, Callable

from ..actor_store import ActorStateStore, PersistedActorEntry, _deserialize_entry, serialize_actor_entry
from ..ingress_inbox import (
    InboxAdmitDecision, InboxAdmitResult, InboxClaim, InboxEntry, InboxLimits, InboxOutcome, InboxOutput, InboxPage,
    InboxStats, InboxStatus, InboxTransition, now_ms, parse_entry, parse_output, serialize_entry, serialize_output,
)
from ..kernel import ActorInstanceState
from ..memory_backends import MemoryBackendBase, validate_embedding
from ..thread_store import ThreadStore


def _import_psycopg():
    try:
        import psycopg  # type: ignore[import-not-found]
        return psycopg
    except ImportError as exc:
        raise ImportError("PostgreSQL backend requires [postgres] extra: pip install 'autoorg-langgraph[postgres]'") from exc


def _record_duration(record: Callable[..., None], started: float, *tags: str) -> None:
    try:
        record(time.monotonic() - started, *tags)
    except Exception:
        logging.getLogger(__name__).warning("PostgreSQL metric listener failed", exc_info=True)


def _open_pg_conn(psycopg_mod: Any, conn_str: str, autocommit: bool = False) -> Any:
    from ..telemetry import delivery_metrics
    metrics = delivery_metrics()
    t0 = time.monotonic()
    try:
        return psycopg_mod.connect(conn_str, autocommit=autocommit)
    finally:
        _record_duration(metrics.record_db_pool_wait, t0)


class _TurnSessions:
    def __init__(self, kind: str, driver: Any, dsn: str) -> None:
        self._kind = kind
        self._driver = driver
        self._dsn = dsn
        self._held: ContextVar[dict[tuple[str, str], Any]] = ContextVar("postgres_turns", default={})

    @contextmanager
    def acquire(self, name: str, key: str):
        from ..telemetry import delivery_metrics
        metrics = delivery_metrics()
        started = time.monotonic()
        conn = None
        acquired = None
        try:
            try:
                conn = _open_pg_conn(self._driver, self._dsn, autocommit=True)
                conn.execute("SELECT pg_advisory_lock(hashtext(%s))", (f"autoorg:{self._kind}:{name}:{key}",))
                acquired = time.monotonic()
            finally:
                _record_duration(metrics.record_db_lock_wait, started, self._kind)
            held = {**self._held.get(), (name, key): conn}
            if self._kind == "thread":
                held[(f"__agent_processed__:{name}", key)] = conn
            token = self._held.set(held)
            try:
                yield
            finally:
                self._held.reset(token)
        finally:
            # These are unpooled psycopg sessions: close releases the lock even on failure.
            if conn is not None:
                conn.close()
            if acquired is not None:
                _record_duration(metrics.record_db_lock_hold, acquired, self._kind)

    def connection(self, name: str, key: str):
        conn = self._held.get().get((name, key))
        # A broken session must fail the write, never reconnect behind the lock holder.
        return nullcontext(conn) if conn is not None else _open_pg_conn(self._driver, self._dsn, autocommit=True)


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
        self._turns = _TurnSessions("actor", self._psycopg, connection_string)
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute("SELECT payload_json::text FROM autoorg_actors").fetchall()
        return [_deserialize_entry(json.loads(raw_json)) for (raw_json,) in rows]

    def load_one(self, actor_name: str, key: str) -> PersistedActorEntry | None:
        with self._turns.connection(actor_name, key) as conn:
            row = conn.execute(
                "SELECT payload_json::text FROM autoorg_actors WHERE actor_name = %s AND actor_key = %s",
                (actor_name, key),
            ).fetchone()
        if not row:
            return None
        return _deserialize_entry(json.loads(row[0]))

    def acquire_distributed_lock(self, actor_name: str, key: str):
        return self._turns.acquire(actor_name, key)

    def load_stale_pending_outboxes(self, min_age_seconds: float = 3.0) -> list[PersistedActorEntry]:
        entries: list[PersistedActorEntry] = []
        with self._open_conn(autocommit=True) as conn:
            rows = conn.execute(
                """
                SELECT jsonb_set(payload_json, '{pending_batches}',
                    (SELECT jsonb_agg(b) FROM jsonb_array_elements(payload_json->'pending_batches') b
                     WHERE COALESCE((b->>'dead')::boolean, false) = false
                       AND (b->>'created_at_utc')::timestamptz <= NOW() - (%s * INTERVAL '1 second')))::text
                FROM autoorg_actors
                WHERE EXISTS (SELECT 1 FROM jsonb_array_elements(payload_json->'pending_batches') b
                     WHERE COALESCE((b->>'dead')::boolean, false) = false
                       AND (b->>'created_at_utc')::timestamptz <= NOW() - (%s * INTERVAL '1 second')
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

    def _open_conn(self, autocommit: bool = False) -> Any:
        return _open_pg_conn(self._psycopg, self._conn_str, autocommit=autocommit)

    def get_pending_outbox_stats(self) -> tuple[int, float]:
        with self._open_conn(autocommit=True) as conn:
            row = conn.execute(
                """
                SELECT COUNT(*)::bigint,
                       COALESCE(EXTRACT(EPOCH FROM (NOW() - MIN((b->>'created_at_utc')::timestamptz))), 0)::double precision
                FROM autoorg_actors,
                     LATERAL jsonb_array_elements(payload_json->'pending_batches') AS b
                WHERE jsonb_array_length(payload_json->'pending_batches') > 0
                """
            ).fetchone()
        if not row:
            return (0, 0.0)
        return (int(row[0] or 0), max(0.0, float(row[1] or 0.0)))

    def commit(self, actor_name: str, key: str, state: ActorInstanceState, batch: dict[str, Any] | None) -> None:
        payload = serialize_actor_entry(PersistedActorEntry(actor_name, key, state, [batch] if batch else []))
        with self._turns.connection(actor_name, key) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            conn.execute("""UPDATE autoorg_actors
                SET payload_json=jsonb_set(payload_json,'{pending_batches}',
                    (SELECT COALESCE(jsonb_agg(batch),'[]'::jsonb)
                     FROM jsonb_array_elements(payload_json->'pending_batches') batch
                     WHERE batch->>'batch_id' <> %s))
                WHERE actor_name=%s AND actor_key=%s""", (batch_id, actor_name, key))
            # With an owner, a deliverer whose lease was taken over leaves the new holder's claim alone.
            conn.execute("""DELETE FROM autoorg_outbox_claims WHERE actor_name=%s AND actor_key=%s AND batch_id=%s
                AND (%s::text IS NULL OR claimed_by = %s)""", (actor_name, key, batch_id, owner, owner))

    def _mutate(self, actor_name: str, key: str, mutation: Any) -> None:
        with self._psycopg.connect(self._conn_str) as conn:
            row = conn.execute(
                "SELECT payload_json::text FROM autoorg_actors WHERE actor_name=%s AND actor_key=%s FOR UPDATE",
                (actor_name, key),
            ).fetchone()
            entry = mutation(_deserialize_entry(json.loads(row[0])) if row is not None else None)
            if entry is not None and row is not None:
                payload = json.dumps(serialize_actor_entry(entry), allow_nan=False)
                conn.execute(
                    "UPDATE autoorg_actors SET payload_json=%s::jsonb, updated_at=NOW() WHERE actor_name=%s AND actor_key=%s",
                    (payload, actor_name, key),
                )

    def _drop_batch_claim(self, actor_name: str, key: str, batch_id: str, owner: str | None) -> None:
        with self._psycopg.connect(self._conn_str, autocommit=True) as conn:
            conn.execute(
                """DELETE FROM autoorg_outbox_claims WHERE actor_name=%s AND actor_key=%s AND batch_id=%s
                   AND (%s::text IS NULL OR claimed_by = %s)""",
                (actor_name, key, batch_id, owner, owner),
            )

    def try_claim_batch(self, actor_name: str, key: str, batch_id: str, owner: str, lease_sec: float) -> bool:
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            conn.execute(
                "DELETE FROM autoorg_outbox_claims WHERE actor_name=%s AND actor_key=%s AND batch_id=%s AND claimed_by=%s",
                (actor_name, key, batch_id, owner),
            )

    def try_checkpoint_batch(
        self, actor_name: str, key: str, batch_id: str, owner: str, delivered_through: int
    ) -> bool:
        if type(delivered_through) is not int or delivered_through < 0:
            raise ValueError("delivered_through must be a non-negative integer")
        with self._psycopg.connect(self._conn_str) as conn:
            # Lock and revalidate the live claim row in the same transaction so no takeover can interleave.
            locked = conn.execute(
                """
                SELECT 1 FROM autoorg_outbox_claims
                WHERE actor_name = %s AND actor_key = %s AND batch_id = %s
                  AND claimed_by = %s AND claimed_until > NOW()
                FOR UPDATE
                """,
                (actor_name, key, batch_id, owner),
            ).fetchone()
            if locked is None:
                return False
            row = conn.execute(
                """
                UPDATE autoorg_actors
                SET payload_json = jsonb_set(payload_json, '{pending_batches}',
                    COALESCE((SELECT jsonb_agg(
                        CASE WHEN b->>'batch_id' = %s
                             THEN jsonb_set(b, '{delivered_through}', to_jsonb(GREATEST(COALESCE((b->>'delivered_through')::int, 0), %s)))
                             ELSE b END
                    ) FROM jsonb_array_elements(payload_json->'pending_batches') b), '[]'::jsonb))
                WHERE actor_name = %s AND actor_key = %s
                  AND EXISTS (
                      SELECT 1 FROM jsonb_array_elements(payload_json->'pending_batches') b
                      WHERE b->>'batch_id' = %s
                  )
                RETURNING 1
                """,
                (batch_id, delivered_through, actor_name, key, batch_id),
            ).fetchone()
        return row is not None


class PostgresThreadStore(ThreadStore):
    capabilities = {**ThreadStore.capabilities, "durability": "transactional",
                    "turn_coordination": "postgres-advisory-lock"}
    def __init__(self, connection_string: str, ttl_hours: float | None = None) -> None:
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        self._turns = _TurnSessions("thread", self._psycopg, connection_string)
        self._ttl = timedelta(hours=ttl_hours) if ttl_hours else None
        self.backend_description = f"postgres (ttl={ttl_hours}h)" if ttl_hours else "postgres"
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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

    def acquire_distributed_lock(self, agent_name: str, thread_key: str):
        return self._turns.acquire(agent_name, thread_key)

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        with self._turns.connection(agent_name, thread_key) as conn:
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
        with self._turns.connection(agent_name, thread_key) as conn:
            self._save(conn, agent_name, thread_key, history)

    def save_with_processed(self, agent_name: str, thread_key: str, history: list[dict[str, Any]],
                            processed: list[dict[str, Any]]) -> None:
        with self._turns.connection(agent_name, thread_key) as conn, conn.transaction():
            self._save(conn, agent_name, thread_key, history)
            self._save(conn, f"__agent_processed__:{agent_name}", thread_key, processed)

    @staticmethod
    def _save(conn: Any, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        conn.execute(
            """
            INSERT INTO autoorg_threads (agent_name, thread_key, session_json, saved_at)
            VALUES (%s, %s, %s::jsonb, NOW())
            ON CONFLICT (agent_name, thread_key) DO UPDATE SET
                session_json = EXCLUDED.session_json,
                saved_at = NOW()
            """,
            (agent_name, thread_key, json.dumps({"history": history})),
        )

    def delete(self, agent_name: str, thread_key: str) -> None:
        with self._turns.connection(agent_name, thread_key) as conn:
            conn.execute(
                "DELETE FROM autoorg_threads WHERE agent_name = %s AND thread_key = %s",
                (agent_name, thread_key),
            )

    def list_keys(self, agent_name: str) -> list[str]:
        now = datetime.now(timezone.utc)
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute(
                "SELECT entry_key, content FROM autoorg_memory_kv WHERE store_name = %s ORDER BY entry_key",
                (self.store_name,),
            ).fetchall()
        return [f"{k}={c}" if self.kind == "Kv" else c for k, c in rows]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        if self.kind == "Kv":
            with _open_pg_conn(self._psycopg, self._conn_str) as conn:
                row = conn.execute("SELECT entry_key,content FROM autoorg_memory_kv WHERE store_name=%s AND entry_key=%s",
                                   (self.store_name, query_text.strip())).fetchone()
            if row:
                return [f"{row[0]}={row[1]}"]
        return super().query(query_text, top_k)

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        ek = key if key is not None else uuid.uuid4().hex
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            conn.execute(
                "INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (%s, %s, %s)",
                (self.store_name, author, content),
            )

    def peek_staged(self) -> list[tuple[str, str]]:
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute(
                "SELECT author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [(a, c) for a, c in rows]

    def clear_staged(self) -> None:
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            conn.execute("DELETE FROM autoorg_memory_staged WHERE store_name = %s", (self.store_name,))

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute(
                "SELECT content FROM autoorg_memory_vectors WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [r[0] for r in rows]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        vlit = _fmt_vec(self._embed(query_text))
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute(
                "SELECT content FROM autoorg_memory_vectors WHERE store_name = %s ORDER BY embedding <=> %s::vector LIMIT %s",
                (self.store_name, vlit, top_k),
            ).fetchall()
        return [r[0] for r in rows]

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        vlit = _fmt_vec(self._embed(content))
        ek = key if key else uuid.uuid4().hex
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            conn.execute(
                """
                INSERT INTO autoorg_memory_vectors (store_name, entry_key, content, author, embedding)
                VALUES (%s, %s, %s, %s, %s::vector)
                ON CONFLICT (store_name, content) DO NOTHING
                """,
                (self.store_name, ek, content, author, vlit),
            )

    def propose(self, content: str, author: str) -> None:
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            conn.execute(
                "INSERT INTO autoorg_memory_staged (store_name, author, content) VALUES (%s, %s, %s)",
                (self.store_name, author, content),
            )

    def peek_staged(self) -> list[tuple[str, str]]:
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute(
                "SELECT author, content FROM autoorg_memory_staged WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [(a, c) for a, c in rows]

    def clear_staged(self) -> None:
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            conn.execute("DELETE FROM autoorg_memory_staged WHERE store_name = %s", (self.store_name,))

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute(
                "SELECT content FROM autoorg_audit_log WHERE store_name = %s ORDER BY id",
                (self.store_name,),
            ).fetchall()
        return [r[0] for r in rows]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            rows = conn.execute("""SELECT content FROM (
                SELECT id,content FROM autoorg_audit_log WHERE store_name=%s ORDER BY id DESC LIMIT %s
                ) latest ORDER BY id""", (self.store_name, top_k)).fetchall()
        return [r[0] for r in rows]

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            conn.execute(
                "DELETE FROM autoorg_reminders WHERE actor_name = %s AND actor_key = %s AND reminder_name = %s",
                (actor_name, key, reminder_name),
            )

    def peek_next_due(self, actor_prefix: str | None = None) -> float | None:
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
            if tick.period_sec:
                conn.execute(
                    f"UPDATE autoorg_reminders SET tick_seq = %s, next_due_at = NOW() + (%s * INTERVAL '1 second') {where}",
                    (tick.tick_seq, float(tick.period_sec), *match),
                )
            else:
                conn.execute(f"DELETE FROM autoorg_reminders {where}", match)

    def list_active(self, actor_prefix: str | None = None) -> list[Any]:
        from ..schedulers import ScheduledReminderInfo
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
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
                        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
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


class PostgresInboxStore:
    """PostgreSQL durable ingress inbox (`[actors] backend = "postgres"`). It shares the `autoorg_inbox_*` schema and
    the claim/fencing SQL of .NET `PostgresInboxStore`, so mixed .NET/Python replicas admit, claim, and complete the
    same entries. Admission locks the lane row (exact lane depth); claims take ready lanes `FOR UPDATE SKIP LOCKED` and
    bump the lane epoch; every later transition is fenced on `(claimed_by, epoch, head_seq)`. `LISTEN/NOTIFY
    autoorg_inbox_ready` wakes dispatchers on every pod."""

    NOTIFY_CHANNEL = "autoorg_inbox_ready"
    capabilities = "durable;multi-writer;push-wakeup;fifo:strict"
    safety_reconcile_sec = 1.0
    _OPEN = ["queued", "leased"]
    _TERMINAL = ["completed", "failed", "dead", "cancelled"]

    def __init__(self, connection_string: str) -> None:
        import threading
        self._psycopg = _import_psycopg()
        self._conn_str = connection_string
        self._stop_evt = threading.Event()
        self._listen_lock = threading.Lock()
        self._listeners: list[Callable[[str], None]] = []
        self._listen_thread: threading.Thread | None = None
        self._depth_lock = threading.Lock()
        self._scope_depth: dict[str, tuple[int, float]] = {}
        with _open_pg_conn(self._psycopg, self._conn_str) as conn:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext('autoorg:schema_ddl'))")
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS autoorg_inbox_entries (
                    scope TEXT NOT NULL,
                    envelope_id TEXT NOT NULL,
                    lane_key TEXT NOT NULL,
                    lane_seq BIGINT NOT NULL,
                    target TEXT NOT NULL,
                    correlation_id TEXT NOT NULL,
                    receipt_sha256 TEXT NOT NULL,
                    body_sha256 TEXT NOT NULL,
                    status TEXT NOT NULL,
                    attempts INT NOT NULL DEFAULT 0,
                    next_attempt_at TIMESTAMPTZ NULL,
                    entry_json JSONB NOT NULL,
                    admitted_at TIMESTAMPTZ NOT NULL,
                    handed_off_at TIMESTAMPTZ NULL,
                    completed_at TIMESTAMPTZ NULL,
                    expires_at TIMESTAMPTZ NULL,
                    PRIMARY KEY (scope, envelope_id),
                    UNIQUE (scope, lane_key, lane_seq),
                    UNIQUE (scope, receipt_sha256)
                );
                CREATE INDEX IF NOT EXISTS autoorg_inbox_entries_status ON autoorg_inbox_entries (scope, status, admitted_at);
                CREATE INDEX IF NOT EXISTS autoorg_inbox_entries_expires ON autoorg_inbox_entries (expires_at) WHERE expires_at IS NOT NULL;
                CREATE TABLE IF NOT EXISTS autoorg_inbox_lanes (
                    scope TEXT NOT NULL,
                    lane_key TEXT NOT NULL,
                    head_seq BIGINT NOT NULL DEFAULT 1,
                    tail_seq BIGINT NOT NULL DEFAULT 0,
                    ready_at TIMESTAMPTZ NULL,
                    blocked BOOLEAN NOT NULL DEFAULT FALSE,
                    claimed_by TEXT NULL,
                    claimed_until TIMESTAMPTZ NULL,
                    epoch BIGINT NOT NULL DEFAULT 0,
                    PRIMARY KEY (scope, lane_key)
                );
                CREATE INDEX IF NOT EXISTS autoorg_inbox_lanes_ready ON autoorg_inbox_lanes (scope, ready_at) WHERE ready_at IS NOT NULL;
                CREATE INDEX IF NOT EXISTS autoorg_inbox_lanes_depth ON autoorg_inbox_lanes (scope, (tail_seq - head_seq + 1) DESC, lane_key);
                CREATE TABLE IF NOT EXISTS autoorg_inbox_outputs (
                    scope TEXT NOT NULL,
                    envelope_id TEXT NOT NULL,
                    correlation_id TEXT NOT NULL,
                    output_json JSONB NOT NULL,
                    emitted_at TIMESTAMPTZ NOT NULL,
                    PRIMARY KEY (scope, envelope_id)
                );
                CREATE INDEX IF NOT EXISTS autoorg_inbox_outputs_corr ON autoorg_inbox_outputs (scope, correlation_id, emitted_at);
                ALTER TABLE autoorg_inbox_outputs ADD COLUMN IF NOT EXISTS root_envelope_id TEXT NULL;
                CREATE INDEX IF NOT EXISTS autoorg_inbox_outputs_root ON autoorg_inbox_outputs (scope, root_envelope_id) WHERE root_envelope_id IS NOT NULL;
                CREATE TABLE IF NOT EXISTS autoorg_inbox_scopes (
                    scope TEXT PRIMARY KEY,
                    secret BYTEA NOT NULL
                );
                """
            )

    @staticmethod
    def _dt(ms: int | None) -> datetime | None:
        return None if ms is None else datetime(1970, 1, 1, tzinfo=timezone.utc) + timedelta(milliseconds=ms)

    @staticmethod
    def _ms(sec: float) -> int:
        return int(round(sec * 1000.0))

    def _connect(self, autocommit: bool = False) -> Any:
        return _open_pg_conn(self._psycopg, self._conn_str, autocommit=autocommit)

    @staticmethod
    def _load(conn: Any, scope: str, envelope_id: str, for_update: bool = False) -> InboxEntry | None:
        row = conn.execute(
            "SELECT entry_json::text FROM autoorg_inbox_entries WHERE scope=%s AND envelope_id=%s" + (" FOR UPDATE" if for_update else ""),
            (scope, envelope_id)).fetchone()
        return parse_entry(row[0]) if row else None

    def _insert(self, conn: Any, e: InboxEntry) -> None:
        conn.execute(
            """
            INSERT INTO autoorg_inbox_entries (scope, envelope_id, lane_key, lane_seq, target, correlation_id, receipt_sha256, body_sha256,
                status, attempts, next_attempt_at, entry_json, admitted_at, handed_off_at, completed_at, expires_at)
            VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s::jsonb, %s, %s, %s, %s)
            """,
            (e.scope, e.envelope_id, e.lane_key, e.lane_seq, e.envelope.target, e.envelope.correlation_id, e.receipt_id_sha256,
             e.admission.body_sha256, e.status, e.attempts, self._dt(e.next_attempt_at_ms), serialize_entry(e),
             self._dt(e.admission.admitted_at_ms), self._dt(e.handed_off_at_ms), self._dt(e.completed_at_ms), self._dt(e.expires_at_ms)))

    def _write(self, conn: Any, e: InboxEntry) -> None:
        conn.execute(
            """
            UPDATE autoorg_inbox_entries SET lane_seq=%s, status=%s, attempts=%s, next_attempt_at=%s, entry_json=%s::jsonb,
                handed_off_at=%s, completed_at=%s, expires_at=%s
            WHERE scope=%s AND envelope_id=%s
            """,
            (e.lane_seq, e.status, e.attempts, self._dt(e.next_attempt_at_ms), serialize_entry(e), self._dt(e.handed_off_at_ms),
             self._dt(e.completed_at_ms), self._dt(e.expires_at_ms), e.scope, e.envelope_id))

    @staticmethod
    def _lane(conn: Any, scope: str, lane_key: str) -> tuple[int, int, bool, str | None, int, bool] | None:
        """`(head, tail, blocked, claimed_by, epoch, claim_live)` of the lane row, locked."""
        row = conn.execute(
            """
            SELECT head_seq, tail_seq, blocked, claimed_by, epoch, (claimed_until IS NOT NULL AND claimed_until > NOW())
            FROM autoorg_inbox_lanes WHERE scope=%s AND lane_key=%s FOR UPDATE
            """, (scope, lane_key)).fetchone()
        return (int(row[0]), int(row[1]), bool(row[2]), row[3], int(row[4]), bool(row[5])) if row else None

    @staticmethod
    def _advance(conn: Any, scope: str, lane_key: str, from_seq: int) -> None:
        """Moves the head to the next queued entry after `from_seq` (or past the tail), frees the lease, and deletes
        the lane once it is empty."""
        conn.execute(
            """
            WITH nxt AS (
                SELECT lane_seq, next_attempt_at FROM autoorg_inbox_entries
                WHERE scope=%(s)s AND lane_key=%(l)s AND lane_seq > %(from)s AND status='queued'
                ORDER BY lane_seq LIMIT 1)
            UPDATE autoorg_inbox_lanes SET
                head_seq = COALESCE((SELECT lane_seq FROM nxt), tail_seq + 1),
                ready_at = CASE WHEN EXISTS (SELECT 1 FROM nxt) THEN COALESCE((SELECT next_attempt_at FROM nxt), NOW()) ELSE NULL END,
                blocked = FALSE, claimed_by = NULL, claimed_until = NULL
            WHERE scope=%(s)s AND lane_key=%(l)s
            """, {"s": scope, "l": lane_key, "from": from_seq})
        conn.execute(
            "DELETE FROM autoorg_inbox_lanes WHERE scope=%s AND lane_key=%s AND head_seq > tail_seq AND NOT blocked AND claimed_by IS NULL",
            (scope, lane_key))

    def _ensure_lane(self, conn: Any, scope: str, lane_key: str) -> tuple[int, int, bool, str | None, int, bool]:
        """Locks the lane row, creating it after the highest sequence number its retained entries still use. A lane
        deleted by a concurrent transaction between the insert and the lock is created again."""
        for _ in range(21):
            conn.execute(
                """
                INSERT INTO autoorg_inbox_lanes (scope, lane_key, head_seq, tail_seq)
                SELECT %(s)s, %(l)s, m + 1, m FROM (
                    SELECT COALESCE(MAX(lane_seq), 0) AS m FROM autoorg_inbox_entries WHERE scope=%(s)s AND lane_key=%(l)s) retained
                ON CONFLICT (scope, lane_key) DO NOTHING
                """, {"s": scope, "l": lane_key})
            lane = self._lane(conn, scope, lane_key)
            if lane is not None:
                return lane
        raise RuntimeError(f"Could not lock inbox lane '{lane_key}' in scope '{scope}'.")

    def _notify(self, conn: Any, scope: str) -> None:
        conn.execute("SELECT pg_notify(%s, %s)", (self.NOTIFY_CHANNEL, scope))

    def _scope_depth_of(self, conn: Any, scope: str, exact: bool = False) -> int:
        """Open entries in the scope: cached for 1s (soft) unless `exact=True`, which takes a per-scope advisory lock."""
        if exact:
            conn.execute("SELECT pg_advisory_xact_lock(hashtext('autoorg:inbox_quota:' || %s))", (scope,))
        else:
            with self._depth_lock:
                cached = self._scope_depth.get(scope)
                if cached is not None and time.monotonic() - cached[1] < 1.0:
                    return cached[0]
        count = int(conn.execute("SELECT COUNT(*) FROM autoorg_inbox_entries WHERE scope=%s AND status = ANY(%s)",
                                 (scope, self._OPEN)).fetchone()[0])
        with self._depth_lock:
            self._scope_depth[scope] = (count, time.monotonic())
        return count

    def try_admit(self, entry: InboxEntry, limits: InboxLimits) -> InboxAdmitResult:
        for attempt in range(2):
            with self._connect() as conn:
                head, tail, _, _, _, _ = self._ensure_lane(conn, entry.scope, entry.lane_key)
                lane_depth = tail - head + 1 if tail >= head else 0
                scope_depth = self._scope_depth_of(conn, entry.scope, exact=limits.exact_depth)
                existing = self._load(conn, entry.scope, entry.envelope_id)
                if existing is not None:
                    conn.rollback()
                    decision = (InboxAdmitDecision.DUPLICATE if existing.admission.body_sha256 == entry.admission.body_sha256
                                else InboxAdmitDecision.CONFLICT)
                    position = self.lane_position(entry.scope, entry.envelope_id)
                    return InboxAdmitResult(decision, existing, -1 if position is None else position, lane_depth, scope_depth)
                if lane_depth >= limits.max_lane_depth or scope_depth >= limits.max_depth:
                    conn.rollback()
                    decision = InboxAdmitDecision.LANE_FULL if lane_depth >= limits.max_lane_depth else InboxAdmitDecision.SCOPE_FULL
                    return InboxAdmitResult(decision, None, -1, lane_depth, scope_depth)
                seq = tail + 1
                new_head = seq if head > tail else head
                stored = replace(entry, lane_seq=seq, status=InboxStatus.QUEUED, attempts=0)
                try:
                    self._insert(conn, stored)
                except self._psycopg.errors.UniqueViolation:
                    if attempt > 0:
                        raise
                    conn.rollback()
                    continue
                conn.execute(
                    """
                    UPDATE autoorg_inbox_lanes SET tail_seq=%(seq)s, head_seq=%(head)s,
                        ready_at = CASE WHEN %(head)s = %(seq)s AND NOT blocked THEN NOW() ELSE ready_at END
                    WHERE scope=%(s)s AND lane_key=%(l)s
                    """, {"s": entry.scope, "l": entry.lane_key, "seq": seq, "head": new_head})
                self._notify(conn, entry.scope)
            with self._depth_lock:
                cached = self._scope_depth.get(entry.scope)
                if cached is not None:
                    self._scope_depth[entry.scope] = (cached[0] + 1, cached[1])
            return InboxAdmitResult(InboxAdmitDecision.ADMITTED, stored, seq - new_head, seq - new_head + 1, scope_depth + 1)
        raise RuntimeError("Inbox admission retried a unique violation without progress.")

    def _claim(self, scope: str, lane_key: str | None, owner: str, max_count: int, lease_sec: float,
               excluded_targets: list[str] | None) -> list[InboxClaim]:
        if max_count <= 0:
            return []
        claims: list[InboxClaim] = []
        with self._connect() as conn:
            picked = conn.execute(
                """
                SELECT l.lane_key, l.head_seq FROM autoorg_inbox_lanes l
                JOIN autoorg_inbox_entries e ON e.scope = l.scope AND e.lane_key = l.lane_key AND e.lane_seq = l.head_seq
                WHERE l.scope=%(s)s AND (%(lk)s::text IS NULL OR l.lane_key=%(lk)s::text)
                  AND NOT l.blocked AND l.ready_at <= NOW() AND (l.claimed_until IS NULL OR l.claimed_until < NOW())
                  AND e.status = ANY(%(open)s) AND (e.next_attempt_at IS NULL OR e.next_attempt_at <= NOW())
                  AND NOT (e.target = ANY(%(excluded)s::text[]))
                ORDER BY l.ready_at LIMIT %(n)s
                FOR UPDATE OF l SKIP LOCKED
                """, {"s": scope, "lk": lane_key, "open": self._OPEN, "excluded": list(excluded_targets or []), "n": max_count}).fetchall()
            for lane, head in picked:
                epoch = int(conn.execute(
                    """
                    UPDATE autoorg_inbox_lanes SET claimed_by=%s, claimed_until = NOW() + (%s * INTERVAL '1 millisecond'), epoch = epoch + 1
                    WHERE scope=%s AND lane_key=%s RETURNING epoch
                    """, (owner, float(lease_sec) * 1000.0, scope, lane)).fetchone()[0])
                envelope_id = conn.execute("SELECT envelope_id FROM autoorg_inbox_entries WHERE scope=%s AND lane_key=%s AND lane_seq=%s",
                                           (scope, lane, head)).fetchone()[0]
                entry = self._load(conn, scope, envelope_id, for_update=True)
                leased = replace(entry, status=InboxStatus.LEASED, attempts=entry.attempts + 1, next_attempt_at_ms=None)
                self._write(conn, leased)
                claims.append(InboxClaim(scope, lane, int(head), owner, epoch, leased))
        return claims

    def claim_lane_heads(self, scope: str, owner: str, max_count: int, lease_sec: float,
                         excluded_targets: list[str] | None = None) -> list[InboxClaim]:
        return self._claim(scope, None, owner, max_count, lease_sec, excluded_targets)

    def try_claim_lane(self, scope: str, lane_key: str, owner: str, lease_sec: float) -> InboxClaim | None:
        claims = self._claim(scope, lane_key, owner, 1, lease_sec, None)
        return claims[0] if claims else None

    def renew(self, claim: InboxClaim, lease_sec: float) -> bool:
        with self._connect(autocommit=True) as conn:
            cur = conn.execute(
                """
                UPDATE autoorg_inbox_lanes SET claimed_until = NOW() + (%s * INTERVAL '1 millisecond')
                WHERE scope=%s AND lane_key=%s AND claimed_by=%s AND epoch=%s AND head_seq=%s
                """, (float(lease_sec) * 1000.0, claim.scope, claim.lane_key, claim.owner, claim.epoch, claim.seq))
            return cur.rowcount == 1

    def _fenced_head(self, conn: Any, claim: InboxClaim) -> InboxEntry | None:
        """Locks the lane and its head; returns the head only while `claim` still holds them."""
        lane = self._lane(conn, claim.scope, claim.lane_key)
        if lane is None or lane[3] != claim.owner or lane[4] != claim.epoch or lane[0] != claim.seq:
            return None
        head = self._load(conn, claim.scope, claim.entry.envelope_id, for_update=True)
        return head if head is not None and head.lane_seq == claim.seq and head.status == InboxStatus.LEASED else None

    def transition(self, claim: InboxClaim, transition: Any) -> bool:
        t = transition
        with self._connect() as conn:
            head = self._fenced_head(conn, claim)
            if head is None:
                return False
            now = now_ms()
            if isinstance(t, InboxTransition.HandOff):
                self._write(conn, replace(head, status=InboxStatus.HANDED_OFF, outcome=t.outcome, executed_pod=t.executed_pod,
                                          handed_off_at_ms=now, last_error=None))
                self._advance(conn, claim.scope, claim.lane_key, claim.seq)
            elif isinstance(t, InboxTransition.Complete):
                self._write(conn, replace(head, status=InboxStatus.COMPLETED, outcome=t.outcome, executed_pod=t.executed_pod,
                                          handed_off_at_ms=now, completed_at_ms=now, expires_at_ms=now + self._ms(t.retention_sec),
                                          last_error=None))
                self._advance(conn, claim.scope, claim.lane_key, claim.seq)
            elif isinstance(t, InboxTransition.Fail):
                self._write(conn, replace(head, status=InboxStatus.FAILED, outcome=t.outcome, last_error=t.error, completed_at_ms=now,
                                          expires_at_ms=now + self._ms(t.retention_sec)))
                self._advance(conn, claim.scope, claim.lane_key, claim.seq)
            elif isinstance(t, InboxTransition.Retry):
                self._write(conn, replace(head, status=InboxStatus.QUEUED, next_attempt_at_ms=t.next_attempt_at_ms, last_error=t.error))
                conn.execute("UPDATE autoorg_inbox_lanes SET claimed_by=NULL, claimed_until=NULL, ready_at=%s WHERE scope=%s AND lane_key=%s",
                             (self._dt(t.next_attempt_at_ms), claim.scope, claim.lane_key))
            elif isinstance(t, InboxTransition.Dead):
                self._write(conn, replace(head, status=InboxStatus.DEAD, outcome=InboxOutcome.INTERNAL_ERROR, last_error=t.error,
                                          completed_at_ms=now, expires_at_ms=now + self._ms(t.retention_sec)))
                if t.block_lane:
                    conn.execute("UPDATE autoorg_inbox_lanes SET blocked=TRUE, ready_at=NULL, claimed_by=NULL, claimed_until=NULL "
                                 "WHERE scope=%s AND lane_key=%s", (claim.scope, claim.lane_key))
                else:
                    self._advance(conn, claim.scope, claim.lane_key, claim.seq)
            else:
                raise ValueError(f"Unknown inbox transition {transition!r}")
            self._notify(conn, claim.scope)
        return True

    def release(self, claim: InboxClaim) -> None:
        with self._connect() as conn:
            head = self._fenced_head(conn, claim)
            if head is None:
                return
            self._write(conn, replace(head, status=InboxStatus.QUEUED))
            conn.execute("UPDATE autoorg_inbox_lanes SET claimed_by=NULL, claimed_until=NULL, ready_at=NOW() WHERE scope=%s AND lane_key=%s",
                         (claim.scope, claim.lane_key))
            self._notify(conn, claim.scope)

    def complete(self, scope: str, envelope_id: str, outputs_complete: bool, retention_sec: float) -> bool:
        with self._connect() as conn:
            e = self._load(conn, scope, envelope_id, for_update=True)
            if e is None or e.status != InboxStatus.HANDED_OFF:
                return False
            now = now_ms()
            self._write(conn, replace(e, status=InboxStatus.COMPLETED, outputs_complete=outputs_complete, next_attempt_at_ms=None,
                                      completed_at_ms=now, expires_at_ms=now + self._ms(retention_sec)))
            return True

    def renew_handoff(self, scope: str, envelope_id: str, lease_sec: float) -> bool:
        with self._connect() as conn:
            e = self._load(conn, scope, envelope_id, for_update=True)
            if e is None or e.status != InboxStatus.HANDED_OFF:
                return False
            self._write(conn, replace(e, next_attempt_at_ms=now_ms() + self._ms(lease_sec)))
            return True

    def get(self, scope: str, envelope_id: str) -> InboxEntry | None:
        with self._connect(autocommit=True) as conn:
            return self._load(conn, scope, envelope_id)

    def find_by_receipt(self, scope: str, receipt_id_sha256: str) -> InboxEntry | None:
        with self._connect(autocommit=True) as conn:
            row = conn.execute("SELECT entry_json::text FROM autoorg_inbox_entries WHERE scope=%s AND receipt_sha256=%s",
                               (scope, receipt_id_sha256)).fetchone()
        return parse_entry(row[0]) if row else None

    def lane_position(self, scope: str, envelope_id: str) -> int | None:
        with self._connect(autocommit=True) as conn:
            row = conn.execute(
                """
                SELECT e.lane_seq - l.head_seq FROM autoorg_inbox_entries e
                JOIN autoorg_inbox_lanes l ON l.scope = e.scope AND l.lane_key = e.lane_key
                WHERE e.scope=%s AND e.envelope_id=%s AND e.status = ANY(%s)
                """, (scope, envelope_id, self._OPEN)).fetchone()
        return int(row[0]) if row else None

    def stats(self, scope: str, top_lanes: int = 10) -> InboxStats:
        with self._connect(autocommit=True) as conn:
            depth, oldest, handed_off, dead = conn.execute(
                """
                SELECT COUNT(*) FILTER (WHERE status = ANY(%(open)s)),
                       COALESCE(EXTRACT(EPOCH FROM (NOW() - MIN(admitted_at) FILTER (WHERE status = ANY(%(open)s)))), 0)::float8,
                       COUNT(*) FILTER (WHERE status = 'handed_off'),
                       COUNT(*) FILTER (WHERE status = 'dead')
                FROM autoorg_inbox_entries WHERE scope=%(s)s
                """, {"s": scope, "open": self._OPEN}).fetchone()
            top = conn.execute(
                """
                SELECT lane_key, tail_seq - head_seq + 1 FROM autoorg_inbox_lanes
                WHERE scope=%s AND tail_seq - head_seq + 1 > 0 ORDER BY tail_seq - head_seq + 1 DESC, lane_key LIMIT %s
                """, (scope, top_lanes)).fetchall()
            lanes = conn.execute("SELECT COUNT(*) FROM autoorg_inbox_lanes WHERE scope=%s", (scope,)).fetchone()[0]
        return InboxStats(int(depth), max(0.0, float(oldest)), int(handed_off), int(dead), tuple((k, int(d)) for k, d in top), int(lanes))

    def list_entries(self, scope: str, status: str | None, cursor: str | None, limit: int) -> InboxPage:
        with self._connect(autocommit=True) as conn:
            rows = conn.execute(
                """
                SELECT entry_json::text FROM autoorg_inbox_entries
                WHERE scope=%(s)s AND (%(st)s::text IS NULL OR status=%(st)s::text)
                  AND (%(c)s::text IS NULL OR envelope_id COLLATE "C" > %(c)s::text COLLATE "C")
                ORDER BY envelope_id COLLATE "C" LIMIT %(n)s
                """, {"s": scope, "st": status, "c": cursor, "n": limit + 1}).fetchall()
        entries = [parse_entry(r[0]) for r in rows]
        return InboxPage(entries[:limit], entries[limit - 1].envelope_id if len(entries) > limit else None)

    def requeue(self, scope: str, envelope_id: str) -> bool:
        with self._connect() as conn:
            e = self._load(conn, scope, envelope_id, for_update=True)
            if e is None or e.status != InboxStatus.DEAD:
                return False
            head, tail, blocked, _, _, _ = self._ensure_lane(conn, scope, e.lane_key)
            reset = replace(e, status=InboxStatus.QUEUED, attempts=0, next_attempt_at_ms=None, outcome=None, completed_at_ms=None,
                            expires_at_ms=None)
            if blocked and head == e.lane_seq:
                self._write(conn, reset)
                conn.execute("UPDATE autoorg_inbox_lanes SET blocked=FALSE, ready_at=NOW() WHERE scope=%s AND lane_key=%s",
                             (scope, e.lane_key))
            else:
                seq = tail + 1
                self._write(conn, replace(reset, lane_seq=seq))
                conn.execute(
                    """
                    UPDATE autoorg_inbox_lanes SET
                        ready_at = CASE WHEN head_seq > tail_seq AND NOT blocked THEN NOW() ELSE ready_at END,
                        head_seq = CASE WHEN head_seq > tail_seq THEN %(seq)s ELSE head_seq END,
                        tail_seq = %(seq)s
                    WHERE scope=%(s)s AND lane_key=%(l)s
                    """, {"s": scope, "l": e.lane_key, "seq": seq})
            self._notify(conn, scope)
            return True

    def cancel(self, scope: str, envelope_id: str, retention_sec: float) -> bool:
        with self._connect() as conn:
            e = self._load(conn, scope, envelope_id, for_update=True)
            if e is None or e.status != InboxStatus.QUEUED:
                return False
            lane = self._lane(conn, scope, e.lane_key)
            at_head = lane is not None and lane[0] == e.lane_seq
            if at_head and lane[5]:
                return False
            now = now_ms()
            self._write(conn, replace(e, status=InboxStatus.CANCELLED, completed_at_ms=now, expires_at_ms=now + self._ms(retention_sec)))
            if at_head:
                self._advance(conn, scope, e.lane_key, e.lane_seq)
            self._notify(conn, scope)
            return True

    def delete(self, scope: str, envelope_id: str) -> bool:
        with self._connect() as conn:
            e = self._load(conn, scope, envelope_id, for_update=True)
            if e is None or not InboxStatus.is_terminal(e.status):
                return False
            lane = self._lane(conn, scope, e.lane_key)
            conn.execute("DELETE FROM autoorg_inbox_entries WHERE scope=%s AND envelope_id=%s", (scope, envelope_id))
            if lane is not None and lane[2] and lane[0] == e.lane_seq:
                self._advance(conn, scope, e.lane_key, e.lane_seq)
            self._notify(conn, scope)
            return True

    def append_output(self, scope: str, output: InboxOutput) -> None:
        with self._connect(autocommit=True) as conn:
            conn.execute(
                """
                INSERT INTO autoorg_inbox_outputs (scope, envelope_id, correlation_id, output_json, emitted_at, root_envelope_id)
                VALUES (%s, %s, %s, %s::jsonb, %s, %s) ON CONFLICT (scope, envelope_id) DO NOTHING
                """, (scope, output.envelope_id, output.correlation_id, serialize_output(output), self._dt(output.emitted_at_ms),
                      output.root_envelope_id))

    def list_outputs(self, scope: str, correlation_id: str, since_ms: int) -> list[InboxOutput]:
        with self._connect(autocommit=True) as conn:
            rows = conn.execute(
                """
                SELECT output_json::text FROM autoorg_inbox_outputs
                WHERE scope=%s AND correlation_id=%s AND emitted_at >= %s ORDER BY emitted_at, envelope_id COLLATE "C"
                """, (scope, correlation_id, self._dt(since_ms))).fetchall()
        return [parse_output(r[0]) for r in rows]

    def sweep_handed_off(self, scope: str, older_than_sec: float, retention_sec: float) -> int:
        with self._connect() as conn:
            ids = [r[0] for r in conn.execute(
                """
                SELECT envelope_id FROM autoorg_inbox_entries
                WHERE scope=%s AND status='handed_off' AND handed_off_at <= NOW() - (%s * INTERVAL '1 millisecond')
                    AND (next_attempt_at IS NULL OR next_attempt_at <= NOW())
                LIMIT 1000 FOR UPDATE SKIP LOCKED
                """, (scope, float(older_than_sec) * 1000.0)).fetchall()]
            now = now_ms()
            for envelope_id in ids:
                e = self._load(conn, scope, envelope_id)
                self._write(conn, replace(e, status=InboxStatus.COMPLETED, outputs_complete=False, next_attempt_at_ms=None,
                                          completed_at_ms=now, expires_at_ms=now + self._ms(retention_sec)))
            return len(ids)

    def purge_expired(self, output_retention_sec: float, max_count: int) -> int:
        with self._connect(autocommit=True) as conn:
            removed = conn.execute(
                """
                DELETE FROM autoorg_inbox_entries e WHERE (e.scope, e.envelope_id) IN (
                    SELECT x.scope, x.envelope_id FROM autoorg_inbox_entries x
                    WHERE x.expires_at <= NOW() AND x.status = ANY(%s)
                      AND NOT EXISTS (SELECT 1 FROM autoorg_inbox_lanes l
                                      WHERE l.scope = x.scope AND l.lane_key = x.lane_key AND l.blocked AND l.head_seq = x.lane_seq)
                    LIMIT %s)
                """, (self._TERMINAL, max_count)).rowcount
            outputs = conn.execute(
                """
                DELETE FROM autoorg_inbox_outputs WHERE (scope, envelope_id) IN (
                    SELECT scope, envelope_id FROM autoorg_inbox_outputs WHERE emitted_at <= NOW() - (%s * INTERVAL '1 millisecond') LIMIT %s)
                """, (float(output_retention_sec) * 1000.0, max(0, max_count - removed))).rowcount
        return removed + outputs

    def get_scope_secret(self, scope: str) -> bytes:
        import secrets
        with self._connect(autocommit=True) as conn:
            conn.execute("INSERT INTO autoorg_inbox_scopes (scope, secret) VALUES (%s, %s) ON CONFLICT (scope) DO NOTHING",
                         (scope, secrets.token_bytes(32)))
            return bytes(conn.execute("SELECT secret FROM autoorg_inbox_scopes WHERE scope=%s", (scope,)).fetchone()[0])

    def start_wakeup_listener(self, on_ready: Callable[[str], None]) -> Callable[[], None]:
        import threading

        def fan_out(scope: str) -> None:
            with self._listen_lock:
                listeners = list(self._listeners)
            for cb in listeners:
                try:
                    cb(scope)
                except Exception:
                    pass

        def unsubscribe() -> None:
            with self._listen_lock:
                if on_ready in self._listeners:
                    self._listeners.remove(on_ready)

        with self._listen_lock:
            self._listeners.append(on_ready)
            if self._listen_thread is not None:
                return unsubscribe

            def listen() -> None:
                while not self._stop_evt.is_set():
                    try:
                        with _open_pg_conn(self._psycopg, self._conn_str, autocommit=True) as conn:
                            conn.execute(f"LISTEN {self.NOTIFY_CHANNEL}")
                            while not self._stop_evt.is_set():
                                for note in conn.notifies(timeout=1.0):
                                    fan_out(note.payload)
                    except Exception:
                        self._stop_evt.wait(2.0)

            self._listen_thread = threading.Thread(target=listen, name="aorg-pg-inbox-listen", daemon=True)
            self._listen_thread.start()
        return unsubscribe

    def close(self) -> None:
        self._stop_evt.set()
        if self._listen_thread is not None:
            self._listen_thread.join(timeout=2.5)
