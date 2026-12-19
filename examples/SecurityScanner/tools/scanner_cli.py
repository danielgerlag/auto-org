#!/usr/bin/env python3
"""
Declarative CLI tool backend for `SecurityScanner` when hosted in `aorg-server` (Mission Control UI).
Uses Python 3 stdlib + `gh` CLI only (no extra dependencies).
Set `SECURITY_SCANNER_DRY_RUN=1` to preview collated issues without creating them on GitHub.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

SKIPPED_DIRS = {
    ".git", "node_modules", "bin", "obj", "__pycache__", ".venv", "venv", "dist", "build", ".next", "target"
}
MAX_LISTED_FILES = 150
MAX_READ_CHARS = 6_000
MAX_SEARCH_MATCHES = 20
MAX_WORKSPACE_CALLS_PER_AGENT = 8


def _validate_repo_slug(slug: str) -> str:
    slug = slug.strip()
    parts = [p for p in slug.split("/") if p]
    if len(parts) != 2 or not all(c.isalnum() or c in "/-_." for c in slug):
        raise ValueError(f"Invalid GitHub repository slug '{slug}'. Expected 'owner/repo'.")
    return slug


def _run(cmd: list[str], cwd: Path) -> tuple[int, str, str]:
    p = subprocess.run(cmd, cwd=str(cwd), capture_output=True, text=True, timeout=90)
    return p.returncode, p.stdout.strip(), p.stderr.strip()


def _state_root() -> Path:
    root = Path(tempfile.gettempdir()) / "aorg-secscan-cli"
    root.mkdir(parents=True, exist_ok=True)
    return root


def _ensure_clone(corr: str, repo: str) -> Path:
    repo = _validate_repo_slug(repo)
    key = hashlib.sha256(f"{corr}:{repo}".encode("utf-8")).hexdigest()[:16]
    clone_dir = _state_root() / f"repo-{key}"
    if (clone_dir / ".git").is_dir():
        return clone_dir
    tmp_dir = _state_root() / f"repo-{key}-{os.getpid()}"
    rc, _, err = _run(["gh", "repo", "clone", repo, str(tmp_dir), "--", "--depth=1"], _state_root())
    if rc != 0:
        raise RuntimeError(f"gh repo clone {repo} failed: {err}")
    try:
        tmp_dir.rename(clone_dir)
    except OSError:
        if not (clone_dir / ".git").is_dir():
            raise
    return clone_dir


def _consume_budget(corr: str, caller: str) -> tuple[bool, int]:
    key = hashlib.sha256(f"{corr}:{caller}".encode("utf-8")).hexdigest()[:16]
    path = _state_root() / f"budget-{key}.json"
    count = 0
    if path.exists():
        try:
            count = int(json.loads(path.read_text(encoding="utf-8")).get("count", 0))
        except Exception:
            count = 0
    count += 1
    path.write_text(json.dumps({"count": count}), encoding="utf-8")
    return count <= MAX_WORKSPACE_CALLS_PER_AGENT, count


def _with_budget_note(text: str, used: int) -> str:
    if used >= MAX_WORKSPACE_CALLS_PER_AGENT:
        return (
            f"{text}\n[Budget: {MAX_WORKSPACE_CALLS_PER_AGENT}/{MAX_WORKSPACE_CALLS_PER_AGENT} "
            "workspace calls used — stop exploring and emit your report now.]"
        )
    return text


def _iter_source_files(root: Path):
    for p in sorted(root.rglob("*")):
        if not p.is_file():
            continue
        rel_parts = p.relative_to(root).parts
        if any(part in SKIPPED_DIRS for part in rel_parts[:-1]):
            continue
        yield p


def _safe_path(root: Path, rel: str) -> Path | None:
    clean = rel.strip().lstrip("/\\")
    if not clean:
        return None
    resolved_root = root.resolve()
    full = (resolved_root / clean).resolve()
    try:
        full.relative_to(resolved_root)
    except ValueError:
        return None
    return full


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--corr", required=True)
    parser.add_argument("--caller", default="")
    sub = parser.add_subparsers(dest="op", required=True)

    p_ls = sub.add_parser("list_files")
    p_ls.add_argument("--repo", required=True)

    p_rf = sub.add_parser("read_file")
    p_rf.add_argument("--repo", required=True)
    p_rf.add_argument("--path", required=True)

    p_sc = sub.add_parser("search_code")
    p_sc.add_argument("--repo", required=True)
    p_sc.add_argument("--query", required=True)

    p_oi = sub.add_parser("open_issue")
    p_oi.add_argument("--scan-id", required=True)
    p_oi.add_argument("--repo", required=True)
    p_oi.add_argument("--title", required=True)
    p_oi.add_argument("--body", required=True)
    p_oi.add_argument("--severity", required=True)

    args = parser.parse_args()

    if args.op in ("list_files", "read_file", "search_code"):
        allowed, used = _consume_budget(args.corr, args.caller)
        if not allowed:
            print(
                f"Workspace call budget reached ({MAX_WORKSPACE_CALLS_PER_AGENT}/{MAX_WORKSPACE_CALLS_PER_AGENT}). "
                "Stop reading or searching files and immediately emit your report now."
            )
            return 0
        root = _ensure_clone(args.corr, args.repo)

        if args.op == "list_files":
            files = [p.relative_to(root).as_posix() for p in _iter_source_files(root)]
            if not files:
                print(_with_budget_note("(empty repository)", used))
                return 0
            out = files[:MAX_LISTED_FILES]
            if len(files) > MAX_LISTED_FILES:
                out.append(f"... ({len(files) - MAX_LISTED_FILES} more files omitted)")
            print(_with_budget_note("\n".join(out), used))
            return 0

        if args.op == "read_file":
            full = _safe_path(root, args.path)
            if full is None or not full.is_file():
                print(_with_budget_note(f"Error: file not found: {args.path}", used))
                return 0
            if full.stat().st_size > 512_000:
                print(_with_budget_note(f"Error: file '{args.path}' is too large to read inline.", used))
                return 0
            lines = full.read_text(encoding="utf-8", errors="replace").splitlines()
            out: list[str] = []
            total = 0
            for idx, line in enumerate(lines, start=1):
                entry = f"{idx:4d}: {line}"
                if total + len(entry) + 1 > MAX_READ_CHARS:
                    out.append(f"... (truncated after {idx - 1} lines)")
                    break
                out.append(entry)
                total += len(entry) + 1
            print(_with_budget_note("\n".join(out), used))
            return 0

        if args.op == "search_code":
            needle = args.query.strip().lower()
            if not needle:
                print(_with_budget_note("Error: search query cannot be empty.", used))
                return 0
            matches: list[str] = []
            for p in _iter_source_files(root):
                if p.stat().st_size > 512_000:
                    continue
                try:
                    text = p.read_text(encoding="utf-8", errors="replace")
                except OSError:
                    continue
                rel = p.relative_to(root).as_posix()
                for idx, line in enumerate(text.splitlines(), start=1):
                    if needle in line.lower():
                        snippet = line.strip()
                        if len(snippet) > 120:
                            snippet = snippet[:120] + "..."
                        matches.append(f"{rel}:{idx}: {snippet}")
                        if len(matches) >= MAX_SEARCH_MATCHES:
                            print(_with_budget_note("\n".join(matches) + f"\n... (capped at {MAX_SEARCH_MATCHES} matches)", used))
                            return 0
            print(_with_budget_note("\n".join(matches) if matches else f"No matches for '{args.query}'.", used))
            return 0

    if args.op == "open_issue":
        repo = _validate_repo_slug(args.repo)
        dry_run = os.environ.get("SECURITY_SCANNER_DRY_RUN", "").strip().lower() in ("1", "true", "yes")
        if dry_run:
            print(f"[DRY-RUN] Would open issue on {repo}: [{args.severity}] {args.title}")
            return 0
        formatted_body = (
            f"{args.body}\n\n---\n"
            f"*Opened by `auto-org` SecurityScanner (`{args.scan_id}`, severity: `{args.severity}`).*"
        )
        rc, stdout, stderr = _run(
            ["gh", "issue", "create", "--repo", repo, "--title", args.title, "--body", formatted_body],
            _state_root(),
        )
        if rc != 0:
            print(f"gh issue create failed on {repo}: {stderr}", file=sys.stderr)
            return 1
        print(stdout)
        return 0

    return 1


if __name__ == "__main__":
    raise SystemExit(main())
