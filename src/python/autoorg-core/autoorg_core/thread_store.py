"""Framework-agnostic agent conversation thread stores with TTL expiration and atomic persistence."""
from __future__ import annotations

from collections.abc import Iterator
from contextlib import AbstractContextManager, contextmanager
from copy import deepcopy
import json
import os
from pathlib import Path
import threading
import time
from typing import Any
import uuid
from .actor_store import file_gate, hashed_name


class _ProcessLocks:
    """One lock per key, kept only while someone holds it or waits for it."""

    def __init__(self) -> None:
        self._guard = threading.Lock()
        self._locks: dict[tuple[str, str], tuple[threading.Lock, int]] = {}

    @contextmanager
    def hold(self, key: tuple[str, str]) -> Iterator[None]:
        with self._guard:
            lock, users = self._locks.get(key) or (threading.Lock(), 0)
            self._locks[key] = lock, users + 1
        try:
            with lock:
                yield
        finally:
            with self._guard:
                users = self._locks[key][1] - 1
                if users:
                    self._locks[key] = lock, users
                else:
                    del self._locks[key]


_CREATE_LOCKS = threading.Lock()


class ThreadStore:
    backend_description: str
    capabilities = {"durability": "backend-defined", "turn_coordination": "single-writer",
                    "session_format": "python-messages"}

    def acquire_distributed_lock(self, agent_name: str, thread_key: str) -> AbstractContextManager[None]:
        """Holds a conversation or a sandbox workspace. Not reentrant. A store without a lock of its own only excludes
        other users of the same store object."""
        with _CREATE_LOCKS:
            locks = self.__dict__.setdefault("_process_locks", _ProcessLocks())
        return locks.hold((agent_name, thread_key))

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        raise NotImplementedError

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        raise NotImplementedError

    def save_with_processed(self, agent_name: str, thread_key: str, history: list[dict[str, Any]],
                            processed: list[dict[str, Any]]) -> None:
        self.save(agent_name, thread_key, history)
        self.save(f"__agent_processed__:{agent_name}", thread_key, processed)

    def delete(self, agent_name: str, thread_key: str) -> None:
        raise NotImplementedError

    def list_keys(self, agent_name: str) -> list[str]:
        raise NotImplementedError


class InMemoryThreadStore(ThreadStore):
    capabilities = {**ThreadStore.capabilities, "durability": "process"}
    def __init__(self, ttl_hours: float | None = None) -> None:
        self._ttl_sec = ttl_hours * 3600.0 if ttl_hours else None
        self.backend_description = f"in_memory (ttl={ttl_hours}h)" if ttl_hours else "in_memory"
        self._data: dict[tuple[str, str], tuple[list[dict[str, Any]], float]] = {}
        self._lock = threading.RLock()

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        with self._lock:
            k = (agent_name, thread_key)
            item = self._data.get(k)
            if item is None:
                return None
            hist, ts = item
            if self._ttl_sec is not None and (time.time() - ts) > self._ttl_sec:
                self._data.pop(k, None)
                return None
            return deepcopy(hist)

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        with self._lock:
            self._data[(agent_name, thread_key)] = (deepcopy(history), time.time())

    def delete(self, agent_name: str, thread_key: str) -> None:
        with self._lock:
            self._data.pop((agent_name, thread_key), None)

    def list_keys(self, agent_name: str) -> list[str]:
        with self._lock:
            now = time.time()
            out = []
            for (agent, key), (_, ts) in list(self._data.items()):
                if agent != agent_name:
                    continue
                if self._ttl_sec is not None and (now - ts) > self._ttl_sec:
                    self._data.pop((agent, key), None)
                    continue
                out.append(key)
            return sorted(out)


class JsonDirThreadStore(ThreadStore):
    capabilities = {**ThreadStore.capabilities, "durability": "atomic-file"}
    def __init__(self, root_dir: Path, ttl_hours: float | None = None) -> None:
        self.root_dir = root_dir
        self._ttl_sec = ttl_hours * 3600.0 if ttl_hours else None
        self.backend_description = f"json_dir ({root_dir}, ttl={ttl_hours}h)" if ttl_hours else f"json_dir ({root_dir})"
        root_dir.mkdir(parents=True, exist_ok=True)

    def _lock_for(self, key: str) -> threading.Lock:
        return file_gate(Path(key))

    def _path(self, agent_name: str, thread_key: str) -> Path:
        return self.root_dir / hashed_name(agent_name) / f"{hashed_name(thread_key)}.thread.json"

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        p = self._path(agent_name, thread_key)
        with self._lock_for(str(p)):
            if not p.exists():
                return None
            raw = json.loads(p.read_text(encoding="utf-8"))
            if self._ttl_sec is not None:
                saved_ts = raw.get("saved_at_epoch") if isinstance(raw, dict) else None
                if saved_ts is None:
                    saved_ts = p.stat().st_mtime
                if (time.time() - float(saved_ts)) > self._ttl_sec:
                    p.unlink(missing_ok=True)
                    return None
            if isinstance(raw, dict) and "history" in raw:
                return raw["history"]
            return raw

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        p = self._path(agent_name, thread_key)
        with self._lock_for(str(p)):
            p.parent.mkdir(parents=True, exist_ok=True)
            # Keep the staging path shorter than the hashed thread path on Windows.
            tmp = p.parent / f".{uuid.uuid4().hex}.tmp"
            payload = {"thread_key": thread_key, "saved_at_epoch": time.time(), "history": history}
            tmp.write_text(json.dumps(payload, indent=2), encoding="utf-8")
            os.replace(tmp, p)

    def delete(self, agent_name: str, thread_key: str) -> None:
        p = self._path(agent_name, thread_key)
        with self._lock_for(str(p)):
            p.unlink(missing_ok=True)

    def list_keys(self, agent_name: str) -> list[str]:
        d = self.root_dir / hashed_name(agent_name)
        if not d.exists():
            return []
        now = time.time()
        keys: list[str] = []
        for f in d.glob("*.thread.json"):
            try:
                raw = json.loads(f.read_text(encoding="utf-8"))
                if self._ttl_sec is not None:
                    saved_ts = raw.get("saved_at_epoch") if isinstance(raw, dict) else None
                    if saved_ts is None:
                        saved_ts = f.stat().st_mtime
                    if (now - float(saved_ts)) > self._ttl_sec:
                        continue
                if isinstance(raw, dict) and isinstance(raw.get("thread_key"), str):
                    keys.append(raw["thread_key"])
                    continue
            except Exception:
                pass
            keys.append(f.name.removesuffix(".thread.json"))
        return sorted(keys)
