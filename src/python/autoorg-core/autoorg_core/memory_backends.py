"""
Domain-agnostic concrete memory backends & ScopedMemoryBroker for `autoorg-langgraph`.
Mirrors .NET `MemoryBackends.cs` & `ScopedMemoryBroker` so the exact same `aorg.<env>.toml`
`[memories.*]` bindings work identically on both MAF (.NET) and LangGraph (Python).
"""
from __future__ import annotations

from contextlib import contextmanager
from dataclasses import dataclass
from datetime import datetime, timezone
import hashlib
import json
import logging
import math
import os
from pathlib import Path
import re
import threading
import uuid
from collections.abc import Iterable, Iterator, Mapping
from typing import Any, Callable, ContextManager
from . import atomic_files
from .bindings import MemoryBindingEntry, SectionReader, resolve_path
from .actor_store import file_gate, fsync_dir

_log = logging.getLogger(__name__)


def _atomic_write_text(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.parent / f".{path.name}.{uuid.uuid4().hex}.tmp"
    try:
        # .NET reads these files too, so line endings must not change on Windows.
        with tmp.open("w", encoding="utf-8", newline="") as handle:
            handle.write(text)
            handle.flush()
            os.fsync(handle.fileno())
        atomic_files.replace(tmp, path)
        fsync_dir(path.parent)
    finally:
        atomic_files.discard(tmp)


class OrgSecurityViolationError(PermissionError):
    pass


class MemoryAccessDeniedError(OrgSecurityViolationError):
    """The active bundle does not grant this principal the memory access it asked for."""


class UnknownMemoryStoreError(KeyError):
    """The active bundle has no shared store with this name."""


def _lexical_score(a: str, b: str) -> float:
    ta = set(re.findall(r"[a-z0-9_]+", a.lower()))
    tb = set(re.findall(r"[a-z0-9_]+", b.lower()))
    if not ta or not tb:
        return 0.0
    return len(ta & tb) / math.sqrt(len(ta) * len(tb))


def _cosine(a: list[float], b: list[float]) -> float:
    n = min(len(a), len(b))
    dot = sum(a[i] * b[i] for i in range(n))
    na = sum(a[i] * a[i] for i in range(n))
    nb = sum(b[i] * b[i] for i in range(n))
    return 0.0 if (na == 0.0 or nb == 0.0) else dot / (math.sqrt(na) * math.sqrt(nb))

def validate_embedding(vector: Any, dimensions: int | None = None) -> list[float]:
    if not isinstance(vector, (list, tuple)) or not vector:
        raise ValueError("Configured embedding provider returned an empty or invalid vector")
    if dimensions is not None and len(vector) != dimensions:
        raise ValueError(f"Configured embedding provider returned {len(vector)} dimensions; expected {dimensions}")
    if any(isinstance(x, bool) or not isinstance(x, (int, float)) or not math.isfinite(x) for x in vector):
        raise ValueError("Configured embedding provider returned a nonfinite or nonnumeric vector")
    if not any(x != 0 for x in vector):
        raise ValueError("Configured embedding provider returned a zero vector")
    return list(vector)


class MemoryBackendBase:
    store_name: str
    kind: str
    backend_description: str
    capabilities = {"durability": "backend-defined", "coordination": "single-writer",
                    "proposals": True, "curation": "retry-idempotent"}

    def read_all(self) -> list[str]:
        raise NotImplementedError

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        all_items = self.read_all()
        if not query_text.strip():
            return all_items[:top_k]
        if self.kind == "Kv":
            exact = [item for item in all_items if re.split(r"\s*[:=]\s*", item, maxsplit=1)[0] == query_text.strip()]
            if exact:
                return exact[:top_k]
        return sorted(all_items, key=lambda x: _lexical_score(query_text, x), reverse=True)[:top_k]

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        raise NotImplementedError

    def propose(self, content: str, author: str) -> None:
        raise NotImplementedError

    def peek_staged(self) -> list[tuple[str, str]]:
        raise NotImplementedError

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        raise NotImplementedError

    def clear_staged(self) -> None:
        raise NotImplementedError

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        raise NotImplementedError("Backend must remove an identified proposal, not rebuild staging")

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        staged = self.peek_staged()
        for i, (_a, e) in enumerate(staged):
            if e == entry:
                return self.curate_staged_at_index(i, promote=True)
        self.write_or_append(None, entry, curator)
        return 1


class InMemoryStoreBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "process", "curation": "atomic"}
    def __init__(self, store_name: str, kind: str):
        self.store_name = store_name
        self.kind = kind
        self.backend_description = "in_memory"
        self._lock = threading.RLock()
        self._canonical: list[str] = []
        self._kv_indices: dict[str, int] = {}
        self._staged: list[tuple[str, str]] = []

    def read_all(self) -> list[str]:
        with self._lock:
            return list(self._canonical)

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        with self._lock:
            rendered = f"{key}: {content}" if key is not None else content
            if self.kind == "Kv" and key is not None:
                if key in self._kv_indices:
                    self._canonical[self._kv_indices[key]] = rendered
                    return
                self._kv_indices[key] = len(self._canonical)
            self._canonical.append(rendered)

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        with self._lock:
            index = self._kv_indices.get(query_text.strip())
            if self.kind == "Kv" and index is not None:
                return [self._canonical[index]]
        return super().query(query_text, top_k)

    def propose(self, content: str, author: str) -> None:
        with self._lock:
            self._staged.append((author, content))

    def peek_staged(self) -> list[tuple[str, str]]:
        with self._lock:
            return list(self._staged)

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        with self._lock:
            promoted = 0
            while self._staged:
                promote = pred is None or pred(self._staged[0][1])
                promoted += self.curate_staged_at_index(0, promote)
            return promoted

    def clear_staged(self) -> None:
        with self._lock:
            self._staged.clear()

    def curate_staged_if_matches(self, index: int, expected: tuple[str, str], promote: bool) -> int | None:
        """Return None on conflict; a successful discard returns zero."""
        with self._lock:
            if not 0 <= index < len(self._staged) or self._staged[index] != expected:
                return None
            return self.curate_staged_at_index(index, promote)

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        with self._lock:
            if index < 0 or index >= len(self._staged):
                return 0
            _author, entry = self._staged[index]
            if promote:
                self._canonical.append(entry)
            del self._staged[index]
            return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        with self._lock:
            self._canonical.append(entry)
            for i, (_a, e) in enumerate(self._staged):
                if e == entry:
                    del self._staged[i]
                    break
            return 1


class _Proposal(tuple):
    def __new__(cls, author: str, entry: str, proposal_id: str | None = None, created_at: str | None = None):
        item = super().__new__(cls, (author, entry))
        item.proposal_id = proposal_id or uuid.uuid4().hex
        item.created_at = created_at or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        return item


def _load_staged_sidecar(sidecar_path: Path) -> list[tuple[str, str]]:
    if not sidecar_path.exists():
        return []
    raw = json.loads(atomic_files.read_text(sidecar_path, "utf-8-sig"))
    return [_Proposal(str(item["ProposedBy"]), str(item["Entry"]), item["Id"], item["CreatedAtUtc"]) for item in raw]


def _save_staged_sidecar(sidecar_path: Path, staged: list[tuple[str, str]]) -> None:
    if not staged:
        if sidecar_path.exists():
            atomic_files.unlink(sidecar_path)
        return
    _atomic_write_text(sidecar_path, json.dumps([
        {"Id": item.proposal_id, "CreatedAtUtc": item.created_at, "ProposedBy": item[0], "Entry": item[1]}
        for item in staged], indent=2))


def _curate_json_at_index(backend: Any, index: int, promote: bool) -> int:
    with backend._lock:
        backend._refresh()
        if index < 0 or index >= len(backend._staged):
            return 0
        item = backend._staged[index]
        if promote:
            backend._add_canonical("curated_" + uuid.uuid4().hex, item["Entry"], item["ProposedBy"])
        del backend._staged[index]
        backend._persist()
        return 1 if promote else 0


def _curate_json(backend: Any, pred: Callable[[str], bool] | None) -> int:
    with backend._lock:
        backend._refresh()
        n = 0
        while backend._staged:
            promote = pred is None or pred(backend._staged[0]["Entry"])
            n += _curate_json_at_index(backend, 0, promote)
        return n


def _parse_store_envelope(
    store_name: str, file_path: Path, expected_canonical_type: type
) -> tuple[Any, list[dict[str, str]]]:
    canonical_shape = "{...}" if expected_canonical_type is dict else "[...]"
    try:
        raw = json.loads(atomic_files.read_text(file_path, "utf-8-sig"))
    except json.JSONDecodeError as ex:
        raise ValueError(f"Invalid JSON in memory store '{store_name}' at '{file_path}': {ex}") from ex
    if (
        not isinstance(raw, dict)
        or not isinstance(raw.get("Canonical"), expected_canonical_type)
        or not isinstance(raw.get("Staged"), list)
    ):
        raise ValueError(
            f"Invalid memory store format for '{store_name}' at '{file_path}': "
            f"expected JSON object with 'Canonical' ({canonical_shape}) and 'Staged' ([...])."
        )
    return raw["Canonical"], raw["Staged"]


class JsonFileKvMemoryBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "atomic-file", "curation": "atomic"}
    def __init__(self, store_name: str, file_path: Path):
        self.store_name = store_name
        self.kind = "Kv"
        self.file_path = file_path
        self.backend_description = f"json_kv ({file_path})"
        self._lock = file_gate(file_path)
        self._data: dict[str, dict[str, Any]] = {}
        self._staged: list[dict[str, str]] = []
        file_path.parent.mkdir(parents=True, exist_ok=True)
        self._refresh()

    def _refresh(self) -> None:
        if not self.file_path.exists():
            self._data = {}
            self._staged = []
            return
        self._data, self._staged = _parse_store_envelope(self.store_name, self.file_path, dict)

    def read_all(self) -> list[str]:
        with self._lock:
            self._refresh()
            return [f"{k} = {v['Value']}" for k, v in self._data.items()]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        with self._lock:
            self._refresh()
            q = query_text.strip()
            if q in self._data:
                v = self._data[q]
                return [f"{q} = {v['Value']}"]
        return super().query(query_text, top_k)

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        with self._lock:
            self._refresh()
            self._add_canonical(key, content, author)
            self._persist()

    def _add_canonical(self, key: str | None, content: str, author: str) -> None:
        k = key if key is not None else f"entry_{len(self._data) + 1}"
        self._data[k] = {"Value": content, "UpdatedBy": author, "UpdatedAt": datetime.now(timezone.utc).isoformat()}

    def propose(self, content: str, author: str) -> None:
        with self._lock:
            self._refresh()
            self._staged.append({"ProposedBy": author, "Entry": content})
            self._persist()

    def peek_staged(self) -> list[tuple[str, str]]:
        with self._lock:
            self._refresh()
            return [(s["ProposedBy"], s["Entry"]) for s in self._staged]

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        return _curate_json(self, pred)

    def clear_staged(self) -> None:
        with self._lock:
            self._refresh()
            self._staged.clear()
            self._persist()

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        return _curate_json_at_index(self, index, promote)

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        with self._lock:
            self._refresh()
            idx = next((i for i, s in enumerate(self._staged) if s["Entry"] == entry), -1)
            if idx >= 0:
                return self.curate_staged_at_index(idx, True)
            self.write_or_append(None, entry, curator)
            return 1

    def _persist(self) -> None:
        try:
            _atomic_write_text(self.file_path, json.dumps({"Canonical": self._data, "Staged": self._staged}, indent=2))
        except BaseException:
            self._refresh()
            raise


class HashChainedJsonlLogBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "append-file", "proposals": False, "curation": "unsupported"}
    def __init__(self, store_name: str, file_path: Path):
        self.store_name = store_name
        self.kind = "Log"
        self.file_path = file_path
        self.backend_description = f"jsonl_hash_log ({file_path})"
        self._lock = file_gate(file_path)
        self._rows: list[dict[str, Any]] = []
        self._last_hash = "GENESIS"
        file_path.parent.mkdir(parents=True, exist_ok=True)
        if file_path.exists():
            for line in atomic_files.read_text(file_path).splitlines():
                if line.strip():
                    row = json.loads(line)
                    self._rows.append(row)
                    self._last_hash = row["EntrySha256"]

    def _refresh(self) -> None:
        self._rows = [json.loads(line) for line in atomic_files.read_text(self.file_path).splitlines() if line.strip()] if self.file_path.exists() else []
        self._last_hash = self._rows[-1]["EntrySha256"] if self._rows else "GENESIS"

    @staticmethod
    def _row_hash(seq: int, author: str, entry: str, prev_hash: str) -> str:
        return hashlib.sha256(f"{seq}|{author}|{entry}|{prev_hash}".encode("utf-8")).hexdigest()

    def read_all(self) -> list[str]:
        with self._lock:
            self._refresh()
            return [f"[#{r['Seq']} sha={r['EntrySha256'][:8]}] {r['Entry']}" for r in self._rows]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        return self.read_all()[-top_k:] if top_k > 0 else []

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        with self._lock:
            self._refresh()
            seq = len(self._rows) + 1
            h = self._row_hash(seq, author, content, self._last_hash)
            row = {
                "Seq": seq,
                "Timestamp": datetime.now(timezone.utc).isoformat(),
                "Author": author,
                "Entry": content,
                "PrevSha256": self._last_hash,
                "EntrySha256": h,
            }
            with atomic_files.while_in_use(lambda: open(self.file_path, "a", encoding="utf-8"), self.file_path) as f:
                f.write(json.dumps(row) + "\n")
                f.flush()
                os.fsync(f.fileno())
            self._rows.append(row)
            self._last_hash = h

    def verify_hash_chain(self) -> bool:
        with self._lock:
            if not self.file_path.exists():
                return True
            prev = "GENESIS"
            for line in atomic_files.read_text(self.file_path).splitlines():
                if not line.strip():
                    continue
                r = json.loads(line)
                if r["PrevSha256"] != prev:
                    return False
                if r["EntrySha256"] != self._row_hash(r["Seq"], r["Author"], r["Entry"], prev):
                    return False
                prev = r["EntrySha256"]
            return True

    def propose(self, content: str, author: str) -> None:
        raise ValueError("Append-only log does not support staging proposals")

    def peek_staged(self) -> list[tuple[str, str]]:
        return []

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        return 0

    def clear_staged(self) -> None:
        pass


class ContentAddressedArtifactBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "atomic-file", "curation": "atomic"}
    def __init__(self, store_name: str, dir_path: Path):
        self.store_name = store_name
        self.kind = "Artifact"
        self.dir_path = dir_path
        self.index_path = dir_path / "index.json"
        self.backend_description = f"artifact_dir ({dir_path})"
        self._lock = file_gate(dir_path)
        self._index: list[dict[str, Any]] = []
        self._staged: list[dict[str, str]] = []
        dir_path.mkdir(parents=True, exist_ok=True)
        self._refresh()

    def _refresh(self) -> None:
        if not self.index_path.exists():
            self._index = []
            self._staged = []
            return
        self._index, self._staged = _parse_store_envelope(self.store_name, self.index_path, list)

    def read_all(self) -> list[str]:
        with self._lock:
            self._refresh()
            out = []
            for m in self._index:
                blob = self.dir_path / f"{m['Sha256']}.txt"
                # Not `read_text`, which would turn "\r\n" into "\n".
                txt = atomic_files.read_bytes(blob).decode("utf-8") if blob.exists() else ""
                out.append(f"[{m['Name']}@{m['Sha256'][:8]}] {txt}")
            return out

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        with self._lock:
            self._refresh()
            self._add_canonical(key, content, author)
            self._persist()

    def _add_canonical(self, key: str | None, content: str, author: str) -> None:
        sha = hashlib.sha256(content.encode("utf-8")).hexdigest()
        blob = self.dir_path / f"{sha}.txt"
        if not blob.exists():
            _atomic_write_text(blob, content)
        name = key if key else f"doc_{len(self._index) + 1}"
        if not any(m["Sha256"] == sha and m["Name"] == name for m in self._index):
            self._index.append({"Name": name, "Sha256": sha, "Author": author, "CreatedAt": datetime.now(timezone.utc).isoformat()})

    def _persist(self) -> None:
        try:
            _atomic_write_text(self.index_path, json.dumps({"Canonical": self._index, "Staged": self._staged}, indent=2))
        except BaseException:
            self._refresh()
            raise

    def propose(self, content: str, author: str) -> None:
        with self._lock:
            self._refresh()
            self._staged.append({"ProposedBy": author, "Entry": content})
            self._persist()

    def peek_staged(self) -> list[tuple[str, str]]:
        with self._lock:
            self._refresh()
            return [(s["ProposedBy"], s["Entry"]) for s in self._staged]

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        return _curate_json(self, pred)

    def clear_staged(self) -> None:
        with self._lock:
            self._refresh()
            self._staged.clear()
            self._persist()

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        return _curate_json_at_index(self, index, promote)

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        with self._lock:
            self._refresh()
            idx = next((i for i, s in enumerate(self._staged) if s["Entry"] == entry), -1)
            if idx >= 0:
                return self.curate_staged_at_index(idx, True)
            self.write_or_append(None, entry, curator)
            return 1


class FoundrySemanticMemoryBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "atomic-file", "curation": "atomic"}
    def __init__(self, store_name: str, file_path: Path, embed_fn: Callable[[str], list[float] | None] | None = None, deployment: str | None = None, dimensions: int | None = None):
        self.store_name = store_name
        self.kind = "Semantic"
        self.file_path = file_path
        self._embed_fn = embed_fn
        self._dimensions = dimensions
        self._lock = file_gate(file_path)
        self.backend_description = f"foundry_embeddings ({deployment} -> {file_path})" if deployment else f"local_semantic ({file_path})"
        self._canonical: list[dict[str, Any]] = []
        self._staged: list[dict[str, str]] = []
        file_path.parent.mkdir(parents=True, exist_ok=True)
        self._refresh()

    def _refresh(self) -> None:
        if not self.file_path.exists():
            self._canonical = []
            self._staged = []
            return
        self._canonical, self._staged = _parse_store_envelope(self.store_name, self.file_path, list)

    def _try_embed(self, text: str) -> list[float] | None:
        if not self._embed_fn:
            return None
        expected = self._dimensions or next((len(c["Embedding"]) for c in self._canonical if c.get("Embedding")), None)
        return validate_embedding(self._embed_fn(text), expected)

    def read_all(self) -> list[str]:
        with self._lock:
            self._refresh()
            return [c["Content"] for c in self._canonical]

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        if top_k <= 0:
            return []
        with self._lock:
            self._refresh()
            qvec = self._try_embed(query_text)
            snap = list(self._canonical)
        if qvec is not None and any(c.get("Embedding") for c in snap):
            ranked = sorted(
                snap,
                key=lambda c: _cosine(qvec, c["Embedding"]) if c.get("Embedding") else _lexical_score(query_text, c["Content"]),
                reverse=True,
            )
            return [c["Content"] for c in ranked[:top_k]]
        return super().query(query_text, top_k)

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        with self._lock:
            self._refresh()
            vec = self._try_embed(content)
            if any(c["Content"] == content for c in self._canonical):
                return
            self._canonical.append({
                "Id": key if key else f"v_{len(self._canonical) + 1}",
                "Content": content,
                "Author": author,
                "Embedding": vec,
            })
            self._persist()

    def propose(self, content: str, author: str) -> None:
        with self._lock:
            self._refresh()
            self._staged.append({"Id": uuid.uuid4().hex, "ProposedBy": author, "Entry": content})
            self._persist()

    def peek_staged(self) -> list[tuple[str, str]]:
        with self._lock:
            self._refresh()
            return [(s["ProposedBy"], s["Entry"]) for s in self._staged]

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        with self._lock:
            self._refresh()
            n = 0
            while self._staged:
                promote = pred is None or pred(self._staged[0]["Entry"])
                n += self.curate_staged_at_index(0, promote)
            return n

    def clear_staged(self) -> None:
        with self._lock:
            self._refresh()
            self._staged.clear()
            self._persist()

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        with self._lock:
            self._refresh()
            if index < 0 or index >= len(self._staged):
                return 0
            target = dict(self._staged[index])
        vec = self._try_embed(target["Entry"]) if promote else None
        with self._lock:
            self._refresh()
            cur_idx = next((i for i, s in enumerate(self._staged) if s["Id"] == target["Id"]), -1)
            if cur_idx < 0:
                return 0
            if promote and not any(c["Content"] == target["Entry"] for c in self._canonical):
                self._canonical.append({
                    "Id": "curated_" + target["Id"],
                    "Content": target["Entry"],
                    "Author": target["ProposedBy"],
                    "Embedding": vec,
                })
            del self._staged[cur_idx]
            self._persist()
            return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        with self._lock:
            self._refresh()
            vec = self._try_embed(entry)
            cur_idx = next((i for i, s in enumerate(self._staged) if s["Entry"] == entry), -1)
            author = self._staged[cur_idx]["ProposedBy"] if cur_idx >= 0 else curator
            if not any(c["Content"] == entry for c in self._canonical):
                self._canonical.append({
                    "Id": f"v_{len(self._canonical) + 1}",
                    "Content": entry,
                    "Author": author,
                    "Embedding": vec,
                })
            if cur_idx >= 0:
                del self._staged[cur_idx]
            self._persist()
            return 1

    def _persist(self) -> None:
        try:
            _atomic_write_text(self.file_path, json.dumps({"Canonical": self._canonical, "Staged": self._staged}, indent=2, allow_nan=False))
        except BaseException:
            raw = json.loads(atomic_files.read_text(self.file_path)) if self.file_path.exists() else {}
            self._canonical = raw.get("Canonical", [])
            self._staged = raw.get("Staged", [])
            raise


class MemoryGrants:
    """Who may use which shared memory under one bundle."""

    def __init__(self, ir: Mapping[str, Any]):
        self._groups = {g["name"]: g["grants"] for g in ir.get("memoryGroups") or []}
        self._memberships: dict[str, list[dict[str, Any]]] = {}
        for member in [*(ir.get("agents") or []), *(ir.get("actors") or [])]:
            self._memberships.setdefault(member["name"], []).extend(map(_membership, member.get("memoryGroups") or []))

    def allow(self, principal: str, claimed: Iterable[Any], store_name: str, mode: str) -> bool:
        """Whether `principal` is a member of one of the groups in `claimed` that grants `mode`. The claim names the groups
        the work began with, which may differ from this bundle's."""
        for claim in map(_membership, claimed):
            modes = self._groups.get(claim["groupName"], {}).get(store_name, [])
            if (_permits(claim, mode) and (mode in modes or (mode == "append" and "write" in modes))
                    and any(member["groupName"] == claim["groupName"] and _permits(member, mode)
                            for member in self._memberships.get(principal, []))):
                return True
        return False


def _membership(group: Any) -> dict[str, Any]:
    return group if isinstance(group, dict) else {"groupName": group}


def _permits(membership: dict[str, Any], mode: str) -> bool:
    attenuated = membership.get("attenuatedPerms")
    return attenuated is None or mode in attenuated


class _OpenBackend:
    """A backend and the operations running on it. It closes once it is retired and the last of them has finished."""

    def __init__(self, instance: MemoryBackendBase):
        self.instance = instance
        self._lock = threading.Lock()
        self._operations = 0
        self._retired = False

    @property
    def is_draining(self) -> bool:
        """Whether it is retired and waits for its last operation."""
        with self._lock:
            return self._retired and self._operations > 0

    def try_keep(self) -> bool:
        """Takes a retirement back. False when it has closed already."""
        with self._lock:
            if self._retired and not self._operations:
                return False
            self._retired = False
            return True

    def try_enter(self) -> bool:
        with self._lock:
            if self._retired:
                return False
            self._operations += 1
            return True

    def exit(self) -> None:
        with self._lock:
            self._operations -= 1
            if self._operations or not self._retired:
                return
        self._close()

    def retire(self) -> None:
        with self._lock:
            self._retired = True
            if self._operations:
                return
        self._close()

    def _close(self) -> None:
        close = getattr(self.instance, "close", None)
        if not callable(close):
            return
        try:
            close()
        except Exception:
            # The backend is out of use already, so neither the upgrade nor the last operation may fail over it.
            _log.exception("Closing memory store '%s' failed", getattr(self.instance, "store_name", "?"))


@dataclass(frozen=True)
class _Store:
    backend: _OpenBackend
    kind: str


@dataclass(frozen=True)
class _Snapshot:
    """The memory of one bundle."""
    grants: MemoryGrants
    shared: dict[str, _Store]
    private: dict[str, _Store]

    @property
    def stores(self) -> list[_Store]:
        return [*self.shared.values(), *self.private.values()]


class MemoryUpgrade:
    """The memory of a bundle that isn't active yet. Leaving the `with` block without `activate` closes the stores it opened."""

    def __init__(self, broker: ScopedMemoryBroker, upcoming: _Snapshot, opened: list[_Store]):
        self._broker, self._next, self._opened = broker, upcoming, opened

    def activate(self) -> None:
        """Puts the bundle's grants and stores in force, then closes the stores it removed. Never fails."""
        previous, self._broker._active = self._broker._active, self._next
        self._opened = []
        self._broker._retire(previous.stores, self._next)

    def __enter__(self) -> MemoryUpgrade:
        return self

    def __exit__(self, *_: Any) -> None:
        self._broker._retire(self._opened, self._broker._active)
        self._opened = []


class ScopedMemoryBroker:
    """Mediates every memory access. The active bundle decides at the moment of each access, whichever bundle the caller's
    work began under."""

    def __init__(
        self,
        bundle: dict[str, Any],
        memory_bindings: Mapping[str, MemoryBindingEntry] | None = None,
        base_dir: Path | None = None,
        embed_factory: Callable[[str], Callable[[str], list[float] | None]] | None = None,
    ):
        self._bindings = memory_bindings or {}
        self._root = base_dir or Path.cwd()
        self._embed_factory = embed_factory
        self._active = _Snapshot(MemoryGrants({}), {}, {})
        # Backends out of use whose last operation may still be running. Only upgrades touch this.
        self._retired: list[_OpenBackend] = []
        with self.prepare_upgrade(bundle) as initial:
            initial.activate()

    def prepare_upgrade(self, bundle: dict[str, Any]) -> MemoryUpgrade:
        """Opens the stores that `bundle` adds, and changes nothing else until `activate`. Raises without a trace when one
        can't be opened. Prepare one upgrade at a time."""
        ir, active, opened = bundle["ir"], self._active, []

        def open_store(current: dict[str, _Store], name: str, kind: str) -> _Store:
            kept = current.get(name)
            if kept is not None and kept.kind == kind:
                return kept
            instance = self._create_backend(name, kind)
            # A plugin may give several stores the same instance, which then closes with the last of them.
            # It may also give back one that an earlier upgrade retired and that is still busy.
            known = [*(s.backend for s in [*active.stores, *opened]), *self._retired]
            shared = (b for b in known if b.instance is instance and b.try_keep())
            store = _Store(next(shared, None) or _OpenBackend(instance), kind)
            opened.append(store)
            return store

        try:
            return MemoryUpgrade(self, _Snapshot(
                MemoryGrants(ir),
                {m["name"]: open_store(active.shared, m["name"], m["kind"]) for m in ir.get("memories") or []},
                {name: open_store(active.private, name, pm["kind"])
                 for agent in ir.get("agents") or [] for pm in agent.get("privateMemories") or []
                 for name in [f"{agent['name']}.{pm['name']}"]}), opened)
        except BaseException:
            self._retire(opened, active)
            raise

    def _retire(self, stores: Iterable[_Store], active: _Snapshot) -> None:
        """Closes the backends that no active store uses any more."""
        unused = {store.backend for store in stores} - {store.backend for store in active.stores}
        for backend in unused:
            backend.retire()
        self._retired = [backend for backend in {*self._retired, *unused} if backend.is_draining]

    def _create_backend(self, store_key: str, kind: str) -> MemoryBackendBase:
        binding, embed_factory = self._bindings.get(store_key), self._embed_factory
        if binding is None or binding.backend == "in_memory":
            return InMemoryStoreBackend(store_key, kind)

        def path(default: str) -> Path:
            return resolve_path(binding.path or default, self._root)

        backend = binding.backend
        if backend == "json_kv":
            return JsonFileKvMemoryBackend(store_key, path(f"data/{store_key}.json"))
        if backend == "jsonl_hash_log":
            return HashChainedJsonlLogBackend(store_key, path(f"data/{store_key}.jsonl"))
        if backend == "artifact_dir":
            return ContentAddressedArtifactBackend(store_key, path(f"data/{store_key}"))
        if backend == "foundry_embeddings":
            deployment = binding.deployment
            if deployment and embed_factory is None:
                raise ValueError("An embedding deployment is configured but no embedding provider is available")
            return FoundrySemanticMemoryBackend(
                store_key, path(f"data/{store_key}.vectors.json"),
                embed_fn=embed_factory(deployment) if embed_factory and deployment else None, deployment=deployment,
                dimensions=SectionReader(f"memories.{store_key}", binding.extra).optional_integer("dimensions", minimum=1))
        if backend == "git_memory_graph":
            from .memory_graph_backend import GitMemoryGraphBackend
            return GitMemoryGraphBackend.from_binding(store_key, binding, self._root)
        from .backends import resolve_memory_backend
        resolved = resolve_memory_backend(backend, store_key, kind, binding, self._root, embed_factory)
        if resolved is not None:
            return resolved
        raise ValueError(f"Unsupported memory backend '{backend}' for '{store_key}'")

    def get_shared_backend(self, store_name: str) -> MemoryBackendBase:
        """The store's backend. It bypasses the grants, and an upgrade that removes the store closes it."""
        return _find_shared(self._active, store_name).backend.instance

    def get_private_backend(self, owner_agent: str, store_name: str) -> MemoryBackendBase:
        """The store's backend, with the caveats of `get_shared_backend`."""
        return self._active.private[f"{owner_agent}.{store_name}"].backend.instance

    @contextmanager
    def _use(self, find: Callable[[_Snapshot], _Store]) -> Iterator[MemoryBackendBase]:
        """Holds the store that `find` authorizes for one operation. Once an upgrade is active, no operation starts under the
        grants before it. One that started already finishes before its store closes."""
        while True:
            active = self._active
            backend = find(active).backend
            if not backend.try_enter():
                continue
            if active is self._active:
                break
            backend.exit()
        try:
            yield backend.instance
        finally:
            backend.exit()

    def use_shared(self, store_name: str) -> ContextManager[MemoryBackendBase]:
        """Holds a store open for host code, without a grant. Raises `UnknownMemoryStoreError` when the active bundle has none."""
        return self._use(lambda active: _find_shared(active, store_name))

    def _use_granted(self, caller: str, group_bindings: list[Any], store_name: str, mode: str) -> ContextManager[MemoryBackendBase]:
        def find(active: _Snapshot) -> _Store:
            store = active.shared.get(store_name)
            if store is None or not active.grants.allow(caller, group_bindings, store_name, mode):
                raise MemoryAccessDeniedError(f"OrgFabric Memory ACL Deny: '{caller}' lacks '{mode}' on '{store_name}'.")
            return store
        return self._use(find)

    def _use_private(self, caller_agent: str, owner_agent: str, store_name: str, verb: str) -> ContextManager[MemoryBackendBase]:
        def find(active: _Snapshot) -> _Store:
            store = active.private.get(f"{owner_agent}.{store_name}")
            if store is None or caller_agent != owner_agent:
                raise MemoryAccessDeniedError(
                    f"OrgFabric Private Memory Isolation Deny: '{caller_agent}' cannot {verb} '{owner_agent}.{store_name}'.")
            return store
        return self._use(find)

    def seed_canonical(self, store_name: str, *entries: str) -> None:
        with self.use_shared(store_name) as backend:
            for e in entries:
                backend.write_or_append(None, e, "seed")

    def seed_kv(self, store_name: str, key: str, value: str) -> None:
        with self.use_shared(store_name) as backend:
            backend.write_or_append(key, value, "seed")

    def read_canonical(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str) -> list[str]:
        with self._use_granted(caller, group_bindings, store_name, "read") as backend:
            return backend.read_all()

    def query_canonical(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str, query: str, top_k: int = 3) -> list[str]:
        with self._use_granted(caller, group_bindings, store_name, "read") as backend:
            return backend.query(query, top_k=top_k)

    def query_graph_filtered(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        query: str | None = None, kind: str | None = None, tag: str | None = None, top_k: int = 5,
    ) -> list[str]:
        from .memory_graph_backend import GraphTraversalCapability
        with self._use_granted(caller, group_bindings, store_name, "read") as backend:
            return _require(backend, GraphTraversalCapability, store_name).query_filtered(query, kind=kind, tag=tag, top_k=top_k)

    def get_graph_neighbors(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        node_id: str, direction: str = "both", edge_label: str | None = None, depth: int = 1,
    ) -> list[Any]:
        from .memory_graph_backend import GraphTraversalCapability
        with self._use_granted(caller, group_bindings, store_name, "read") as backend:
            return _require(backend, GraphTraversalCapability, store_name).get_neighbors(
                node_id, direction=direction, edge_label=edge_label, depth=depth)

    def link_graph_nodes(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        from_node_id: str, edge_label: str, to_node_id: str,
    ) -> str:
        from .memory_graph_backend import GraphMutationCapability
        with self._use_granted(caller, group_bindings, store_name, "write") as backend:
            return _require(backend, GraphMutationCapability, store_name).link_nodes(from_node_id, edge_label, to_node_id)

    def unlink_graph_nodes(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        from_node_id: str, edge_label: str, to_node_id: str,
    ) -> str:
        from .memory_graph_backend import GraphMutationCapability
        with self._use_granted(caller, group_bindings, store_name, "write") as backend:
            return _require(backend, GraphMutationCapability, store_name).unlink_nodes(from_node_id, edge_label, to_node_id)

    def supersede_graph_node(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        old_node_id: str, new_label: str, new_body: str, source_uri: str | None = None,
    ) -> tuple[str, str]:
        from .memory_graph_backend import GraphLineageCapability
        with self._use_granted(caller, group_bindings, store_name, "write") as backend:
            return _require(backend, GraphLineageCapability, store_name).supersede_node(
                old_node_id, new_label, new_body, caller, source_uri=source_uri)

    def list_graph_review_items(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
    ) -> list[str]:
        from .memory_graph_backend import GraphLineageCapability
        with self._use_granted(caller, group_bindings, store_name, "read") as backend:
            return _require(backend, GraphLineageCapability, store_name).list_review_items()

    def write_canonical(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str, key: str | None, content: str) -> None:
        with self._use_granted(caller, group_bindings, store_name, "write") as backend:
            backend.write_or_append(key, content, caller)

    def propose(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str, content: str) -> None:
        with self._use_granted(caller, group_bindings, store_name, "propose") as backend:
            backend.propose(content, caller)

    def append_direct(self, caller: str, group_names: list[str], store_name: str, content: str) -> None:
        with self._use_granted(caller, group_names, store_name, "append") as backend:
            backend.write_or_append(None, content, caller)

    def curate_direct(self, caller: str, group_names: list[str], store_name: str, entry: str) -> int:
        with self._use_granted(caller, group_names, store_name, "curate") as backend:
            return backend.curate_matching_staged(entry, caller)

    def curate_staged_at_index(self, store_name: str, index: int, promote: bool) -> int:
        with self.use_shared(store_name) as backend:
            return backend.curate_staged_at_index(index, promote)

    def read_private(self, caller_agent: str, owner_agent: str, store_name: str) -> list[str]:
        with self._use_private(caller_agent, owner_agent, store_name, "access") as backend:
            return backend.read_all()

    def write_private(self, caller_agent: str, owner_agent: str, store_name: str, key: str | None, content: str) -> None:
        with self._use_private(caller_agent, owner_agent, store_name, "mutate") as backend:
            backend.write_or_append(key, content, caller_agent)

    def peek_canonical(self, store_name: str) -> list[str]:
        with self.use_shared(store_name) as backend:
            return backend.read_all()

    def peek_staged(self, store_name: str) -> list[tuple[str, str]]:
        with self.use_shared(store_name) as backend:
            return backend.peek_staged()

    def curate_staged(self, store_name: str, pred: Callable[[str], bool] | None = None) -> int:
        with self.use_shared(store_name) as backend:
            return backend.curate_staged(pred)


def _find_shared(active: _Snapshot, store_name: str) -> _Store:
    store = active.shared.get(store_name)
    if store is None:
        raise UnknownMemoryStoreError(store_name)
    return store


def _require(backend: MemoryBackendBase, capability: type, store_name: str) -> Any:
    if not isinstance(backend, capability):
        raise NotImplementedError(f"Memory store '{store_name}' backend does not opt into {capability.__name__}.")
    return backend
