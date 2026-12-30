"""
Domain-agnostic concrete memory backends & ScopedMemoryBroker for `autoorg-langgraph`.
Mirrors .NET `MemoryBackends.cs` & `ScopedMemoryBroker` so the exact same `aorg.<env>.toml`
`[memories.*]` bindings work identically on both MAF (.NET) and LangGraph (Python).
"""
from __future__ import annotations

from datetime import datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import re
import threading
import uuid
from collections.abc import Mapping
from typing import Any, Callable
from .bindings import MemoryBindingEntry, SectionReader, resolve_path
from .actor_store import file_gate, fsync_dir


def _atomic_write_text(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.parent / f".{path.name}.{uuid.uuid4().hex}.tmp"
    try:
        with tmp.open("w", encoding="utf-8") as handle:
            handle.write(text)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp, path)
        fsync_dir(path.parent)
    finally:
        tmp.unlink(missing_ok=True)


class OrgSecurityViolationError(PermissionError):
    pass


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
    raw = json.loads(sidecar_path.read_text(encoding="utf-8-sig"))
    return [_Proposal(str(item["ProposedBy"]), str(item["Entry"]), item["Id"], item["CreatedAtUtc"]) for item in raw]


def _save_staged_sidecar(sidecar_path: Path, staged: list[tuple[str, str]]) -> None:
    if not staged:
        if sidecar_path.exists():
            sidecar_path.unlink()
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
        raw = json.loads(file_path.read_text(encoding="utf-8-sig"))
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
            for line in file_path.read_text(encoding="utf-8").splitlines():
                if line.strip():
                    row = json.loads(line)
                    self._rows.append(row)
                    self._last_hash = row["EntrySha256"]

    def _refresh(self) -> None:
        self._rows = [json.loads(line) for line in self.file_path.read_text(encoding="utf-8").splitlines() if line.strip()] if self.file_path.exists() else []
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
            with open(self.file_path, "a", encoding="utf-8") as f:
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
            for line in self.file_path.read_text(encoding="utf-8").splitlines():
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
                txt = blob.read_text(encoding="utf-8") if blob.exists() else ""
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
            raw = json.loads(self.file_path.read_text(encoding="utf-8")) if self.file_path.exists() else {}
            self._canonical = raw.get("Canonical", [])
            self._staged = raw.get("Staged", [])
            raise


class ScopedMemoryBroker:
    """Enforces shared memory_group ACLs, propose quarantine, and per-agent private_memory isolation."""

    def __init__(
        self,
        bundle: dict[str, Any],
        memory_bindings: Mapping[str, MemoryBindingEntry] | None = None,
        base_dir: Path | None = None,
        embed_factory: Callable[[str], Callable[[str], list[float] | None]] | None = None,
    ):
        ir = bundle["ir"]
        self._groups = {g["name"]: g["grants"] for g in ir.get("memoryGroups", [])}
        self._shared: dict[str, MemoryBackendBase] = {}
        self._private: dict[str, MemoryBackendBase] = {}
        root = base_dir or Path.cwd()
        bindings = memory_bindings or {}

        def make_backend(store_key: str, kind: str) -> MemoryBackendBase:
            binding = bindings.get(store_key)
            if binding is None or binding.backend == "in_memory":
                return InMemoryStoreBackend(store_key, kind)

            def path(default: str) -> Path:
                return resolve_path(binding.path or default, root)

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
                return GitMemoryGraphBackend.from_binding(store_key, binding, root)
            from .backends import resolve_memory_backend
            resolved = resolve_memory_backend(backend, store_key, kind, binding, root, embed_factory)
            if resolved is not None:
                return resolved
            raise ValueError(f"Unsupported memory backend '{backend}' for '{store_key}'")

        for m in ir.get("memories", []):
            self._shared[m["name"]] = make_backend(m["name"], m["kind"])
        for ag in ir.get("agents", []):
            for pm in (ag.get("privateMemories") or []):
                ckey = f"{ag['name']}.{pm['name']}"
                self._private[ckey] = make_backend(ckey, pm["kind"])

    def get_shared_backend(self, store_name: str) -> MemoryBackendBase:
        return self._shared[store_name]

    def get_private_backend(self, owner_agent: str, store_name: str) -> MemoryBackendBase:
        return self._private[f"{owner_agent}.{store_name}"]

    def seed_canonical(self, store_name: str, *entries: str) -> None:
        for e in entries:
            self._shared[store_name].write_or_append(None, e, "seed")

    def seed_kv(self, store_name: str, key: str, value: str) -> None:
        self._shared[store_name].write_or_append(key, value, "seed")

    def _assert_perm(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str, mode: str) -> None:
        for gb in group_bindings:
            gn = gb["groupName"] if isinstance(gb, dict) else gb
            att = gb.get("attenuatedPerms") if isinstance(gb, dict) else None
            modes = self._groups.get(gn, {}).get(store_name, [])
            if att is not None and mode not in att:
                continue
            if mode in modes or (mode == "append" and "write" in modes):
                return
        raise OrgSecurityViolationError(f"OrgFabric Memory ACL Deny: '{caller}' lacks '{mode}' on '{store_name}'.")

    def read_canonical(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str) -> list[str]:
        self._assert_perm(caller, group_bindings, store_name, "read")
        return self._shared[store_name].read_all()

    def query_canonical(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str, query: str, top_k: int = 3) -> list[str]:
        self._assert_perm(caller, group_bindings, store_name, "read")
        return self._shared[store_name].query(query, top_k=top_k)

    def query_graph_filtered(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        query: str | None = None, kind: str | None = None, tag: str | None = None, top_k: int = 5,
    ) -> list[str]:
        from .memory_graph_backend import GraphTraversalCapability
        self._assert_perm(caller, group_bindings, store_name, "read")
        b = self._shared[store_name]
        if not isinstance(b, GraphTraversalCapability):
            raise NotImplementedError(f"Memory store '{store_name}' backend does not opt into GraphTraversalCapability.")
        return b.query_filtered(query, kind=kind, tag=tag, top_k=top_k)

    def get_graph_neighbors(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        node_id: str, direction: str = "both", edge_label: str | None = None, depth: int = 1,
    ) -> list[Any]:
        from .memory_graph_backend import GraphTraversalCapability
        self._assert_perm(caller, group_bindings, store_name, "read")
        b = self._shared[store_name]
        if not isinstance(b, GraphTraversalCapability):
            raise NotImplementedError(f"Memory store '{store_name}' backend does not opt into GraphTraversalCapability.")
        return b.get_neighbors(node_id, direction=direction, edge_label=edge_label, depth=depth)

    def link_graph_nodes(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        from_node_id: str, edge_label: str, to_node_id: str,
    ) -> str:
        from .memory_graph_backend import GraphMutationCapability
        self._assert_perm(caller, group_bindings, store_name, "write")
        b = self._shared[store_name]
        if not isinstance(b, GraphMutationCapability):
            raise NotImplementedError(f"Memory store '{store_name}' backend does not opt into GraphMutationCapability.")
        return b.link_nodes(from_node_id, edge_label, to_node_id)

    def unlink_graph_nodes(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        from_node_id: str, edge_label: str, to_node_id: str,
    ) -> str:
        from .memory_graph_backend import GraphMutationCapability
        self._assert_perm(caller, group_bindings, store_name, "write")
        b = self._shared[store_name]
        if not isinstance(b, GraphMutationCapability):
            raise NotImplementedError(f"Memory store '{store_name}' backend does not opt into GraphMutationCapability.")
        return b.unlink_nodes(from_node_id, edge_label, to_node_id)

    def supersede_graph_node(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
        old_node_id: str, new_label: str, new_body: str, source_uri: str | None = None,
    ) -> tuple[str, str]:
        from .memory_graph_backend import GraphLineageCapability
        self._assert_perm(caller, group_bindings, store_name, "write")
        b = self._shared[store_name]
        if not isinstance(b, GraphLineageCapability):
            raise NotImplementedError(f"Memory store '{store_name}' backend does not opt into GraphLineageCapability.")
        return b.supersede_node(old_node_id, new_label, new_body, caller, source_uri=source_uri)

    def list_graph_review_items(
        self, caller: str, group_bindings: list[dict[str, Any]], store_name: str,
    ) -> list[str]:
        from .memory_graph_backend import GraphLineageCapability
        self._assert_perm(caller, group_bindings, store_name, "read")
        b = self._shared[store_name]
        if not isinstance(b, GraphLineageCapability):
            raise NotImplementedError(f"Memory store '{store_name}' backend does not opt into GraphLineageCapability.")
        return b.list_review_items()

    def write_canonical(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str, key: str | None, content: str) -> None:
        self._assert_perm(caller, group_bindings, store_name, "write")
        self._shared[store_name].write_or_append(key, content, caller)

    def propose(self, caller: str, group_bindings: list[dict[str, Any]], store_name: str, content: str) -> None:
        self._assert_perm(caller, group_bindings, store_name, "propose")
        self._shared[store_name].propose(content, caller)

    def append_direct(self, caller: str, group_names: list[str], store_name: str, content: str) -> None:
        self._assert_perm(caller, [{"groupName": g, "attenuatedPerms": None} for g in group_names], store_name, "append")
        self._shared[store_name].write_or_append(None, content, caller)

    def curate_direct(self, caller: str, group_names: list[str], store_name: str, entry: str) -> int:
        self._assert_perm(caller, [{"groupName": g, "attenuatedPerms": None} for g in group_names], store_name, "curate")
        return self._shared[store_name].curate_matching_staged(entry, caller)

    def curate_staged_at_index(self, store_name: str, index: int, promote: bool) -> int:
        return self._shared[store_name].curate_staged_at_index(index, promote)

    def read_private(self, caller_agent: str, owner_agent: str, store_name: str) -> list[str]:
        if caller_agent != owner_agent:
            raise OrgSecurityViolationError(f"OrgFabric Private Memory Isolation Deny: '{caller_agent}' cannot access '{owner_agent}.{store_name}'.")
        return self._private[f"{owner_agent}.{store_name}"].read_all()

    def write_private(self, caller_agent: str, owner_agent: str, store_name: str, key: str | None, content: str) -> None:
        if caller_agent != owner_agent:
            raise OrgSecurityViolationError(f"OrgFabric Private Memory Isolation Deny: '{caller_agent}' cannot mutate '{owner_agent}.{store_name}'.")
        self._private[f"{owner_agent}.{store_name}"].write_or_append(key, content, caller_agent)

    def peek_canonical(self, store_name: str) -> list[str]:
        return self._shared[store_name].read_all()

    def peek_staged(self, store_name: str) -> list[tuple[str, str]]:
        return self._shared[store_name].peek_staged()

    def curate_staged(self, store_name: str, pred: Callable[[str], bool] | None = None) -> int:
        return self._shared[store_name].curate_staged(pred)
