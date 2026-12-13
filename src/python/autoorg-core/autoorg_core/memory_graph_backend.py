"""
Concrete `graph` memory backend powered by `danielgerlag/memory-graph`
(Git-backed Markdown labeled directed graph).

Mirrors `.NET` `AutoOrg.Runtime.Foundry.MemoryGraphMemoryBackend` so the exact same
`[memories.<Store>] backend = "memory_graph"` TOML binding works identically on both
`.NET 10` (MAF/Orleans) and `Python 3.12` (`autoorg-core` / `autoorg-langgraph`).
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import threading
from typing import Any, Callable, Protocol, runtime_checkable
import uuid

from .memory_backends import (
    MemoryBackendBase,
    _load_staged_sidecar,
    _save_staged_sidecar,
    _Proposal,
)
from .actor_store import file_gate, hashed_name


@dataclass
class GitMemoryGraphNode:
    id: str
    label: str
    kind: str
    scope: str
    body: str
    revision: str
    tags: list[str]
    edges: list[tuple[str, str]]


@runtime_checkable
class GraphTraversalCapability(Protocol):
    """Opt-in read-only graph traversal and filtered search capability."""
    def query_filtered(self, query_text: str | None = None, kind: str | None = None, tag: str | None = None, top_k: int = 5) -> list[str]: ...
    def get_neighbors(self, node_id: str, direction: str = "both", edge_label: str | None = None, depth: int = 1) -> list[GitMemoryGraphNode]: ...


@runtime_checkable
class GraphMutationCapability(Protocol):
    """Opt-in graph edge mutation capability (gated by `write` ACL)."""
    def link_nodes(self, from_node_id: str, edge_label: str, to_node_id: str) -> str: ...
    def unlink_nodes(self, from_node_id: str, edge_label: str, to_node_id: str) -> str: ...


@runtime_checkable
class GraphLineageCapability(Protocol):
    """Opt-in claim lineage (supersede + review queue) capability."""
    def supersede_node(self, old_node_id: str, new_label: str, new_body: str, author: str, source_uri: str | None = None) -> tuple[str, str]: ...
    def list_review_items(self) -> list[str]: ...


@runtime_checkable
class GraphRemoteSyncCapability(Protocol):
    """Opt-in remote Git synchronization capability for attached `git_memory_graph` stores."""
    def sync_from_remote(self) -> str: ...
    def publish_operation(self, operation_id: str) -> tuple[str, str, str]: ...
    def list_pending_publications(self) -> list[tuple[str, str]]: ...


def _sanitize(name: str) -> str:
    return re.sub(r"[^A-Za-z0-9_-]", "_", name)


def _derive_label(content: str) -> str:
    first = next((ln.strip() for ln in content.splitlines() if ln.strip()), "Memory Entry")
    return first if len(first) <= 80 else first[:77] + "..."


def _resolve_cli_paths(explicit_python: str | None, explicit_script: str | None) -> tuple[str, str]:
    script = explicit_script or os.environ.get("MEMORY_GRAPH_SCRIPT")
    py = explicit_python or os.environ.get("MEMORY_GRAPH_PYTHON")

    def _find_prepared_venv(script_file: str) -> str | None:
        sp = Path(script_file).resolve()
        skill_dir = sp.parent.parent
        parent_dir = skill_dir.parent
        py_candidates = [
            skill_dir / ".venv" / "bin" / "python",
            skill_dir / ".venv" / "Scripts" / "python.exe",
            parent_dir / ".venv" / "bin" / "python",
            parent_dir / ".venv" / "Scripts" / "python.exe",
        ]
        found_py = next((p for p in py_candidates if p.is_file()), None)
        return str(found_py) if found_py is not None else None

    if not script:
        home = Path.home()
        candidates = [
            home / ".copilot" / "skills" / "memory-graph" / "scripts" / "memory_graph.py",
            home / ".copilot" / "installed-plugins" / "memory-graph-skill" / "memory-graph" / "skills" / "memory-graph" / "scripts" / "memory_graph.py",
            home / ".claude" / "skills" / "memory-graph" / "scripts" / "memory_graph.py",
            home / ".agents" / "skills" / "memory-graph" / "scripts" / "memory_graph.py",
            home / "dev" / "memory-graph" / "memory-graph" / "scripts" / "memory_graph.py",
        ]
        existing = [str(p) for p in candidates if p.is_file()]
        script = next((c for c in existing if _find_prepared_venv(c) is not None), existing[0] if existing else None)

    if not script:
        raise RuntimeError(
            "Could not locate memory_graph.py. Set `script = \"...\"` in [memories.<Store>] or MEMORY_GRAPH_SCRIPT."
        )

    if not py:
        py = _find_prepared_venv(script) or "python3"

    return py, script


class GitMemoryGraphBackend(MemoryBackendBase):
    capabilities = {**MemoryBackendBase.capabilities, "durability": "git-commit", "curation": "retry-idempotent"}
    def __init__(
        self,
        store_name: str,
        store_dir: Path | str,
        python_exe: str | None = None,
        script_path: str | None = None,
        scope: str | None = None,
        node_kind: str = "claim",
        auto_init: bool = True,
        named_store: str | None = None,
        remote_url: str | None = None,
        remote_name: str = "origin",
        remote_mode: str = "propose",
        token: str | None = None,
        sync_on_start: bool = True,
        auto_publish: bool = False,
    ) -> None:
        self.store_name = store_name
        self.kind = "Graph"
        self.store_dir = Path(store_dir).resolve()
        self._named_store = named_store.strip() if isinstance(named_store, str) and named_store.strip() else None
        self._remote_url = remote_url.strip() if isinstance(remote_url, str) and remote_url.strip() else None
        self._remote_name = remote_name.strip() if isinstance(remote_name, str) and remote_name.strip() else "origin"
        self._remote_mode = remote_mode.strip().lower() if isinstance(remote_mode, str) and remote_mode.strip() else "propose"
        self._token = token if (isinstance(token, str) and token.strip()) else None
        self._sync_on_start = bool(sync_on_start)
        self._auto_publish = bool(auto_publish)
        self._remote_bootstrapped = False
        self.last_operation_id: str | None = None
        self.last_published_ref: str | None = None

        self._staged_path = self.store_dir.parent / f"{self.store_dir.name}.staged.{hashed_name(store_name)}.json"
        self._python_exe, self._script_path = _resolve_cli_paths(python_exe, script_path)
        self._scope = (scope.strip() if isinstance(scope, str) and scope.strip() else store_name)
        self._node_kind = (node_kind.strip() if isinstance(node_kind, str) and node_kind.strip() else "claim")
        self._auto_init = bool(auto_init)
        if self._named_store:
            self.backend_description = f"git_memory_graph (store={self._named_store}, scope={self._scope})"
        elif self._remote_url:
            self.backend_description = f"git_memory_graph ({self.store_dir} -> {self._remote_url} [{self._remote_mode}], scope={self._scope})"
        else:
            self.backend_description = f"git_memory_graph ({self.store_dir}, scope={self._scope})"
        self._lock = file_gate(self.store_dir)
        self._staged: list[tuple[str, str]] = _load_staged_sidecar(self._staged_path)

    @classmethod
    def from_binding(cls, store_name: str, binding: dict[str, Any], base_dir: Path) -> GitMemoryGraphBackend:
        rel = binding.get("path") or f"data/{store_name}"
        store_dir = Path(rel) if Path(rel).is_absolute() else (base_dir / rel).resolve()

        def resolve_opt(key: str) -> str | None:
            raw = binding.get(key)
            if not raw or not isinstance(raw, str):
                return None
            if raw.startswith("~/"):
                return str(Path.home() / raw[2:])
            if "/" in raw or "\\" in raw:
                p = Path(raw)
                return str(p if p.is_absolute() else (base_dir / p).resolve())
            return raw

        def as_bool(key: str, default: bool) -> bool:
            raw = binding.get(key, default)
            return raw if isinstance(raw, bool) else str(raw).lower() != "false" if default else str(raw).lower() == "true"

        return cls(
            store_name=store_name,
            store_dir=store_dir,
            python_exe=resolve_opt("python"),
            script_path=resolve_opt("script"),
            scope=binding.get("scope", store_name),
            node_kind=str(binding.get("node_kind") or "claim"),
            auto_init=as_bool("auto_init", True),
            named_store=binding.get("store"),
            remote_url=binding.get("remote"),
            remote_name=str(binding.get("remote_name") or "origin"),
            remote_mode=str(binding.get("mode") or "propose"),
            token=binding.get("token"),
            sync_on_start=as_bool("sync_on_start", True),
            auto_publish=as_bool("auto_publish", False),
        )

    def _is_initialized(self) -> bool:
        return self._named_store is not None or (self.store_dir / ".git").exists()

    def _ensure_ready_for_read_locked(self) -> None:
        if self._remote_url is not None and not self._remote_bootstrapped:
            self._ensure_initialized_locked()

    def _ensure_initialized_locked(self) -> None:
        if self._named_store is not None:
            if self._sync_on_start and not self._remote_bootstrapped:
                self._remote_bootstrapped = True
                try:
                    self._run_cli(["fetch"])
                except Exception:
                    pass
            return

        if self._remote_url is not None:
            if not (self.store_dir / ".git").exists():
                self.store_dir.parent.mkdir(parents=True, exist_ok=True)
                rc, _ = self._run_git(["clone", "--branch", "main", self._remote_url, str(self.store_dir)])
                if rc != 0:
                    if not self._auto_init:
                        raise RuntimeError(f"Failed to clone memory-graph remote '{self._remote_url}' and auto_init=false.")
                    if self.store_dir.exists():
                        shutil.rmtree(self.store_dir, ignore_errors=True)
                    self._run_cli(["init"])
                    rc_add, err_add = self._run_git(["remote", "add", self._remote_name, self._remote_url], cwd=self.store_dir)
                    if rc_add != 0:
                        raise RuntimeError(f"git remote add failed: {err_add}")
                    rc_push, err_push = self._run_git(["push", "-u", self._remote_name, "main"], cwd=self.store_dir)
                    if rc_push != 0:
                        raise RuntimeError(f"git push initial memory-graph main failed: {err_push}")
            if not self._remote_bootstrapped:
                if not (self.store_dir / ".memory-graph" / "remote.json").exists():
                    self._run_cli(["attach", "--remote", self._remote_name, "--mode", self._remote_mode])
                if self._sync_on_start:
                    self._run_cli(["fetch"])
                self._remote_bootstrapped = True
            return

        if self._is_initialized():
            return
        if not self._auto_init:
            raise RuntimeError(f"memory-graph store at '{self.store_dir}' is not initialized and auto_init=false.")
        self.store_dir.parent.mkdir(parents=True, exist_ok=True)
        self._run_cli(["init"])

    def _ephemeral_xdg_env(self) -> tuple[dict[str, str], Path | None]:
        env = dict(os.environ)
        env["GIT_TERMINAL_PROMPT"] = "0"
        if not self._token:
            return env, None
        tmp_xdg = Path(tempfile.mkdtemp(prefix="aorg_mg_xdg_"))
        git_dir = tmp_xdg / "git"
        git_dir.mkdir(parents=True, exist_ok=True)
        if os.name == "nt":
            helper = '\thelper = !cmd /c "echo username=x-access-token& echo password=%AORG_MG_TOKEN%"'
        else:
            helper = '\thelper = !sh -c \'printf "username=x-access-token\\npassword=%s\\n" "$AORG_MG_TOKEN"\''
        (git_dir / "config").write_text(f"[credential]\n{helper}\n", encoding="utf-8")
        env["XDG_CONFIG_HOME"] = str(tmp_xdg)
        env["AORG_MG_TOKEN"] = self._token
        return env, tmp_xdg

    def _run_git(self, git_args: list[str], cwd: Path | None = None) -> tuple[int, str]:
        env, tmp_xdg = self._ephemeral_xdg_env()
        try:
            proc = subprocess.run(
                ["git", *git_args],
                cwd=str(cwd) if cwd else None,
                env=env,
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            return proc.returncode, (proc.stderr or proc.stdout or "").strip()
        finally:
            if tmp_xdg is not None:
                shutil.rmtree(tmp_xdg, ignore_errors=True)

    def _run_cli(self, sub_args: list[str], stdin_obj: dict[str, Any] | None = None) -> dict[str, Any]:
        selector = ["--store", self._named_store] if self._named_store else ["--root", str(self.store_dir)]
        cmd = [self._python_exe, self._script_path, *selector, *sub_args]
        stdin_text = json.dumps(stdin_obj) if stdin_obj is not None else None
        env, tmp_xdg = self._ephemeral_xdg_env()
        try:
            proc = subprocess.run(
                cmd,
                input=stdin_text,
                env=env,
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
        finally:
            if tmp_xdg is not None:
                shutil.rmtree(tmp_xdg, ignore_errors=True)
        out = (proc.stdout or "").strip()
        err = (proc.stderr or "").strip()
        if proc.returncode != 0:
            raise RuntimeError(f"memory-graph CLI failed (exit={proc.returncode}): {out or err}")
        data = json.loads(out)
        if isinstance(data, dict) and data.get("error"):
            raise RuntimeError(f"memory-graph error: {data['error'].get('message') or data['error']}")
        return data

    def sync_from_remote(self) -> str:
        with self._lock:
            self._ensure_initialized_locked()
            res = self._run_cli(["fetch"])
            return str(res.get("fetched_commit") or "")

    def publish_operation(self, operation_id: str) -> tuple[str, str, str]:
        with self._lock:
            self._ensure_initialized_locked()
            res = self._run_cli(["publish", "--operation", operation_id])
            status = str(res.get("status") or "")
            ref = str(res.get("ref") or "")
            commit = str(res.get("commit") or "")
            if ref:
                self.last_published_ref = ref
            return (status, ref, commit)

    def list_pending_publications(self) -> list[tuple[str, str]]:
        with self._lock:
            self._ensure_ready_for_read_locked()
            if not self._is_initialized():
                return []
            res = self._run_cli(["status"])
            return [
                (str(p["ref"]), str(p["commit"]))
                for p in (res.get("pending") or [])
                if isinstance(p, dict) and p.get("ref") and p.get("commit")
            ]

    def _maybe_auto_publish_locked(self, op_id: str, res: dict[str, Any]) -> None:
        self.last_operation_id = op_id
        if self._auto_publish and str(res.get("state") or "").lower() == "prepared":
            pub = self._run_cli(["publish", "--operation", op_id])
            if pub.get("ref"):
                self.last_published_ref = str(pub["ref"])

    def _show_node_locked(self, node_id: str) -> GitMemoryGraphNode | None:
        args = ["show", node_id]
        if self._scope:
            args.extend(["--scope", self._scope])
        res = self._run_cli(args)
        node = res.get("node")
        if not isinstance(node, dict):
            return None
        edges = [
            (str(e["label"]), str(e["to"]))
            for e in (node.get("edges") or [])
            if isinstance(e, dict) and e.get("label") and e.get("to")
        ]
        return GitMemoryGraphNode(
            id=str(node.get("id") or node_id),
            label=str(node.get("label") or ""),
            kind=str(node.get("kind") or self._node_kind),
            scope=str(node.get("scope") or ""),
            body=str(res.get("body") or ""),
            revision=str(res.get("revision") or ""),
            tags=[str(t) for t in (node.get("tags") or [])],
            edges=edges,
        )

    def _format_results_locked(self, find_data: dict[str, Any], top_k: int | None) -> list[str]:
        results = find_data.get("results") or []
        if top_k is not None:
            results = results[:top_k]
        out: list[str] = []
        for item in results:
            nid = item.get("id")
            if not nid:
                continue
            full = self._show_node_locked(str(nid))
            if full is None:
                continue
            edge_str = (
                f" [edges: {', '.join(f'{lbl}->{tgt}' for lbl, tgt in full.edges)}]"
                if full.edges
                else ""
            )
            if full.body:
                out.append(f"[{full.label} | id={full.id}] {full.body}{edge_str}")
            else:
                out.append(f"[{full.label} | id={full.id}]{edge_str}")
        return out

    def read_all(self) -> list[str]:
        with self._lock:
            self._ensure_ready_for_read_locked()
            if not self._is_initialized():
                return []
            args = ["find", "--kind", self._node_kind]
            if self._scope:
                args.extend(["--scope", self._scope])
            return self._format_results_locked(self._run_cli(args), top_k=None)

    def query(self, query_text: str, top_k: int = 5) -> list[str]:
        return self.query_filtered(query_text=query_text, kind=None, tag=None, top_k=top_k)

    def query_filtered(
        self,
        query_text: str | None = None,
        kind: str | None = None,
        tag: str | None = None,
        top_k: int = 5,
    ) -> list[str]:
        if top_k <= 0:
            return []
        has_q = bool(query_text and query_text.strip())
        has_f = bool((kind and kind.strip()) or (tag and tag.strip()))
        if not has_q and not has_f:
            return self.read_all()[:top_k]
        with self._lock:
            self._ensure_ready_for_read_locked()
            if not self._is_initialized():
                return []
            args = ["find"]
            if has_q:
                args.append(query_text.strip())  # type: ignore[union-attr]
            if kind and kind.strip():
                args.extend(["--kind", kind.strip()])
            if tag and tag.strip():
                args.extend(["--tag", tag.strip()])
            if self._scope:
                args.extend(["--scope", self._scope])
            found = self._format_results_locked(self._run_cli(args), top_k=top_k)
            if not found and has_q and " " in query_text.strip():  # type: ignore[union-attr]
                seen: set[str] = set()
                words = sorted(
                    [w for w in re.split(r"[\s,.?!]+", query_text.strip()) if len(w) >= 3 and not (w.lower() in seen or seen.add(w.lower()))],  # type: ignore[union-attr]
                    key=len,
                    reverse=True,
                )[:5]
                for w in words:
                    rargs = ["find", w]
                    if kind and kind.strip():
                        rargs.extend(["--kind", kind.strip()])
                    if tag and tag.strip():
                        rargs.extend(["--tag", tag.strip()])
                    if self._scope:
                        rargs.extend(["--scope", self._scope])
                    found = self._format_results_locked(self._run_cli(rargs), top_k=top_k)
                    if found:
                        break
            return found

    def create_node(
        self,
        label: str,
        body: str,
        author: str,
        kind: str | None = None,
        tags: list[str] | None = None,
        operation_id: str | None = None,
        observed_at: str | None = None,
    ) -> tuple[str, str]:
        with self._lock:
            self._ensure_initialized_locked()
            op_id = operation_id or str(uuid.uuid4())
            all_tags = ["auto-org", self.store_name] + [t for t in (tags or []) if t]
            payload: dict[str, Any] = {
                "label": label,
                "kind": kind or self._node_kind,
                "body": body,
                "tags": all_tags,
                "evidence_mode": "reported",
                "sources": [
                    {
                        "kind": "interaction",
                        "observed_at": observed_at or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
                        "ref": f"auto-org:{author}",
                    }
                ],
            }
            if self._scope:
                payload["scope"] = self._scope
            res = self._run_cli(["create", "--operation", op_id, "--input", "-"], payload)
            self._maybe_auto_publish_locked(op_id, res)
            commit = str(res.get("commit") or "")
            node_ids = (res.get("receipt") or {}).get("node_ids") or []
            return (str(node_ids[0]) if node_ids else "", commit)

    def show_node(self, node_id: str) -> GitMemoryGraphNode | None:
        with self._lock:
            if not self._is_initialized():
                return None
            return self._show_node_locked(node_id)

    def link_nodes(self, from_node_id: str, edge_label: str, to_node_id: str) -> str:
        with self._lock:
            self._ensure_initialized_locked()
            cur = self._show_node_locked(from_node_id)
            if cur is None:
                raise KeyError(f"Node '{from_node_id}' not found in git_memory_graph store '{self.store_name}'.")
            op_id = str(uuid.uuid4())
            payload = {
                "id": from_node_id,
                "expected_revision": cur.revision,
                "edge": {"label": edge_label, "to": to_node_id},
            }
            res = self._run_cli(["link", "--operation", op_id, "--input", "-"], payload)
            self._maybe_auto_publish_locked(op_id, res)
            return str(res.get("commit") or "")

    def unlink_nodes(self, from_node_id: str, edge_label: str, to_node_id: str) -> str:
        with self._lock:
            self._ensure_initialized_locked()
            cur = self._show_node_locked(from_node_id)
            if cur is None:
                raise KeyError(f"Node '{from_node_id}' not found in git_memory_graph store '{self.store_name}'.")
            op_id = str(uuid.uuid4())
            payload = {
                "id": from_node_id,
                "expected_revision": cur.revision,
                "edge": {"label": edge_label, "to": to_node_id},
            }
            res = self._run_cli(["unlink", "--operation", op_id, "--input", "-"], payload)
            self._maybe_auto_publish_locked(op_id, res)
            return str(res.get("commit") or "")

    def supersede_node(
        self,
        old_node_id: str,
        new_label: str,
        new_body: str,
        author: str,
        source_uri: str | None = None,
    ) -> tuple[str, str]:
        with self._lock:
            self._ensure_initialized_locked()
            cur = self._show_node_locked(old_node_id)
            if cur is None:
                raise KeyError(f"Node '{old_node_id}' not found in git_memory_graph store '{self.store_name}'.")
            op_id = str(uuid.uuid4())
            now_iso = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
            sources: list[dict[str, Any]] = [
                {"kind": "interaction", "observed_at": now_iso, "ref": f"auto-org:{author}"}
            ]
            if source_uri and source_uri.strip():
                sources.append({"kind": "web", "observed_at": now_iso, "uri": source_uri.strip(), "mutable": True})
            replacement: dict[str, Any] = {
                "label": new_label,
                "kind": self._node_kind,
                "body": new_body,
                "tags": ["auto-org", self.store_name],
                "evidence_mode": "reported",
                "sources": sources,
            }
            if self._scope:
                replacement["scope"] = self._scope
            payload = {
                "id": old_node_id,
                "expected_revision": cur.revision,
                "replacement": replacement,
            }
            res = self._run_cli(["supersede", "--operation", op_id, "--input", "-"], payload)
            self._maybe_auto_publish_locked(op_id, res)
            commit = str(res.get("commit") or "")
            receipt = res.get("receipt") or {}
            gen = (receipt.get("generated_ids") or {}).get("replacement")
            node_ids = receipt.get("node_ids") or []
            new_id = str(gen or (node_ids[0] if node_ids else ""))
            return (new_id, commit)

    def list_review_items(self) -> list[str]:
        with self._lock:
            if not self._is_initialized():
                return []
            args = ["review"]
            if self._scope:
                args.extend(["--scope", self._scope])
            res = self._run_cli(args)
            return [
                f"[{item.get('status', '')}] {item.get('label', '')} (id={item.get('id', '')})"
                for item in (res.get("results") or [])
            ]

    def get_neighbors(
        self,
        node_id: str,
        direction: str = "both",
        edge_label: str | None = None,
        depth: int = 1,
    ) -> list[GitMemoryGraphNode]:
        with self._lock:
            if not self._is_initialized():
                return []
            args = ["neighbors", node_id, "--direction", direction, "--depth", str(depth)]
            if self._scope:
                args.extend(["--scope", self._scope])
            if edge_label:
                args.extend(["--label", edge_label])
            res = self._run_cli(args)
            nodes: list[GitMemoryGraphNode] = []
            for item in (res.get("results") or []):
                nid = item.get("id")
                if nid:
                    full = self._show_node_locked(str(nid))
                    if full is not None:
                        nodes.append(full)
            return nodes

    def write_or_append(self, key: str | None, content: str, author: str) -> None:
        label = key.strip() if (key and key.strip()) else _derive_label(content)
        self.create_node(label, content, author)

    def propose(self, content: str, author: str) -> None:
        with self._lock:
            staged = _load_staged_sidecar(self._staged_path) + [_Proposal(author, content)]
            _save_staged_sidecar(self._staged_path, staged)
            self._staged = staged

    def peek_staged(self) -> list[tuple[str, str]]:
        with self._lock:
            self._staged = _load_staged_sidecar(self._staged_path)
            return list(self._staged)

    def clear_staged(self) -> None:
        with self._lock:
            _save_staged_sidecar(self._staged_path, [])
            self._staged.clear()

    def curate_staged(self, pred: Callable[[str], bool] | None = None) -> int:
        promoted = 0
        with self._lock:
            self._staged = _load_staged_sidecar(self._staged_path)
            while self._staged:
                promote = pred is None or pred(self._staged[0][1])
                promoted += self.curate_staged_at_index(0, promote)
        return promoted

    def curate_staged_at_index(self, index: int, promote: bool) -> int:
        with self._lock:
            self._staged = _load_staged_sidecar(self._staged_path)
            if index < 0 or index >= len(self._staged):
                return 0
            proposal = self._staged[index]
            author, entry = proposal
            if promote:
                self.create_node(_derive_label(entry), entry, author,
                                 operation_id=str(uuid.UUID(proposal.proposal_id)), observed_at=proposal.created_at)
            remaining = list(self._staged)
            del remaining[index]
            _save_staged_sidecar(self._staged_path, remaining)
            self._staged = remaining
            return 1 if promote else 0

    def curate_matching_staged(self, entry: str, curator: str) -> int:
        if entry == "*":
            return self.curate_staged()
        with self._lock:
            self._staged = _load_staged_sidecar(self._staged_path)
            idx = next((i for i, (_a, e) in enumerate(self._staged) if e == entry), -1)
            if idx >= 0:
                return self.curate_staged_at_index(idx, True)
            self.create_node(_derive_label(entry), entry, curator)
            return 1
