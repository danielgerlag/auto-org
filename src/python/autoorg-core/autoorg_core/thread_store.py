"""Framework-agnostic agent conversation thread stores with TTL expiration and atomic persistence."""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import threading
import time
from typing import Any
import uuid


class ThreadStore:
    backend_description: str

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        raise NotImplementedError

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        raise NotImplementedError

    def delete(self, agent_name: str, thread_key: str) -> None:
        raise NotImplementedError

    def list_keys(self, agent_name: str) -> list[str]:
        raise NotImplementedError


class InMemoryThreadStore(ThreadStore):
    def __init__(self, ttl_hours: float | None = None) -> None:
        self._ttl_sec = ttl_hours * 3600.0 if ttl_hours else None
        self.backend_description = f"in_memory (ttl={ttl_hours}h)" if ttl_hours else "in_memory"
        self._data: dict[str, tuple[list[dict[str, Any]], float]] = {}

    def load(self, agent_name: str, thread_key: str) -> list[dict[str, Any]] | None:
        k = f"{agent_name}::{thread_key}"
        item = self._data.get(k)
        if item is None:
            return None
        hist, ts = item
        if self._ttl_sec is not None and (time.time() - ts) > self._ttl_sec:
            self._data.pop(k, None)
            return None
        return list(hist)

    def save(self, agent_name: str, thread_key: str, history: list[dict[str, Any]]) -> None:
        self._data[f"{agent_name}::{thread_key}"] = (list(history), time.time())

    def delete(self, agent_name: str, thread_key: str) -> None:
        self._data.pop(f"{agent_name}::{thread_key}", None)

    def list_keys(self, agent_name: str) -> list[str]:
        p = f"{agent_name}::"
        now = time.time()
        out = []
        for k, (_, ts) in list(self._data.items()):
            if not k.startswith(p):
                continue
            if self._ttl_sec is not None and (now - ts) > self._ttl_sec:
                self._data.pop(k, None)
                continue
            out.append(k[len(p):])
        return sorted(out)


class JsonDirThreadStore(ThreadStore):
    def __init__(self, root_dir: Path, ttl_hours: float | None = None) -> None:
        self.root_dir = root_dir
        self._ttl_sec = ttl_hours * 3600.0 if ttl_hours else None
        self.backend_description = f"json_dir ({root_dir}, ttl={ttl_hours}h)" if ttl_hours else f"json_dir ({root_dir})"
        self._locks: dict[str, threading.Lock] = {}
        self._locks_guard = threading.Lock()
        root_dir.mkdir(parents=True, exist_ok=True)

    def _lock_for(self, key: str) -> threading.Lock:
        with self._locks_guard:
            lk = self._locks.get(key)
            if lk is None:
                lk = threading.Lock()
                self._locks[key] = lk
            return lk

    def _path(self, agent_name: str, thread_key: str) -> Path:
        sa = "".join(c if (c.isalnum() or c in "-_") else "_" for c in agent_name)
        sk = "".join(c if (c.isalnum() or c in "-_") else "_" for c in thread_key)[:32]
        kh = hashlib.sha256(thread_key.encode("utf-8")).hexdigest()[:10]
        return self.root_dir / sa / f"{sk}_{kh}.thread.json"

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
            tmp = p.parent / f".{p.name}.{uuid.uuid4().hex}.tmp"
            payload = {"thread_key": thread_key, "saved_at_epoch": time.time(), "history": history}
            tmp.write_text(json.dumps(payload, indent=2), encoding="utf-8")
            os.replace(tmp, p)

    def delete(self, agent_name: str, thread_key: str) -> None:
        p = self._path(agent_name, thread_key)
        with self._lock_for(str(p)):
            p.unlink(missing_ok=True)

    def list_keys(self, agent_name: str) -> list[str]:
        sa = "".join(c if (c.isalnum() or c in "-_") else "_" for c in agent_name)
        d = self.root_dir / sa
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
