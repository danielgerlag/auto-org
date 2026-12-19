"""
Plane 3 Python Tool Adapters for `SecurityScanner` (LangGraph target).
Maps 1:1 to the 2 `tool` declarations in `scanner.aorg`:
  • `RepoWorkspace` -> repo_workspace_tool(op, ctx, args)  [readonly]
  • `GitHubIssues`  -> github_issues_tool(op, ctx, args)   [irreversible, denied from agents!]
"""
from __future__ import annotations

from pathlib import Path
import shutil
import subprocess
import tempfile
from typing import Any

SKIPPED_DIRS = {
    ".git", "node_modules", "bin", "obj", "__pycache__", ".venv", "venv", "dist", "build", ".next", "target"
}
MAX_LISTED_FILES = 150
MAX_READ_CHARS = 6_000
MAX_SEARCH_MATCHES = 20
MAX_WORKSPACE_CALLS_PER_AGENT = 8


def validate_repo_slug(slug: str) -> None:
    parts = [p for p in slug.split("/") if p]
    if len(parts) != 2 or not all(c.isalnum() or c in "/-_." for c in slug):
        raise ValueError(f"Invalid GitHub repository slug '{slug}'. Expected 'owner/repo'.")


def _run(cmd: list[str], cwd: Path) -> tuple[int, str, str]:
    p = subprocess.run(cmd, cwd=str(cwd), capture_output=True, text=True, timeout=90)
    return p.returncode, p.stdout.strip(), p.stderr.strip()


class RepoClonePool:
    def __init__(self, repo_slug: str):
        validate_repo_slug(repo_slug)
        self.repo_slug = repo_slug
        self._clones: dict[str, Path] = {}

    def ensure_clone(self, correlation_id: str) -> Path:
        if correlation_id in self._clones:
            return self._clones[correlation_id]
        safe = "".join(c if (c.isalnum() or c == "-") else "_" for c in correlation_id)[:16]
        tmp = Path(tempfile.mkdtemp(prefix=f"aorg-secscan-{safe}-"))
        rc, _, err = _run(["gh", "repo", "clone", self.repo_slug, str(tmp), "--", "--depth=1"], tmp.parent)
        if rc != 0:
            shutil.rmtree(tmp, ignore_errors=True)
            raise RuntimeError(f"gh repo clone {self.repo_slug} failed: {err}")
        self._clones[correlation_id] = tmp
        return tmp

    def cleanup(self) -> None:
        for d in self._clones.values():
            shutil.rmtree(d, ignore_errors=True)
        self._clones.clear()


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


def build_security_scanner_tools(
    pool: RepoClonePool, *, dry_run: bool = False
) -> tuple[dict[str, Any], list[tuple[str, str, str]]]:
    idempotent_results: dict[str, str] = {}
    opened_issues: list[tuple[str, str, str]] = []
    call_counts: dict[tuple[str, str], int] = {}

    def with_budget_note(result: str, used: int) -> str:
        if used >= MAX_WORKSPACE_CALLS_PER_AGENT:
            return (
                f"{result}\n[Budget: {MAX_WORKSPACE_CALLS_PER_AGENT}/{MAX_WORKSPACE_CALLS_PER_AGENT} "
                "workspace calls used — stop exploring and emit your report now.]"
            )
        return result

    def repo_workspace_tool(op: str, ctx: dict, args: dict) -> str:
        cid = ctx["correlation_id"]
        caller = str(ctx.get("caller_principal", ""))
        used = call_counts.get((cid, caller), 0) + 1
        call_counts[(cid, caller)] = used
        if used > MAX_WORKSPACE_CALLS_PER_AGENT:
            return (
                f"Workspace call budget reached ({MAX_WORKSPACE_CALLS_PER_AGENT}/{MAX_WORKSPACE_CALLS_PER_AGENT}). "
                "Stop reading or searching files and immediately emit your report now."
            )

        root = pool.ensure_clone(cid)

        if op == "list_files":
            files = [p.relative_to(root).as_posix() for p in _iter_source_files(root)]
            if not files:
                return with_budget_note("(empty repository)", used)
            out = files[:MAX_LISTED_FILES]
            if len(files) > MAX_LISTED_FILES:
                out.append(f"... ({len(files) - MAX_LISTED_FILES} more files omitted)")
            return with_budget_note("\n".join(out), used)

        if op == "read_file":
            rel = str(args.get("path", ""))
            full = _safe_path(root, rel)
            if full is None or not full.is_file():
                return with_budget_note(f"Error: file not found: {rel}", used)
            if full.stat().st_size > 512_000:
                return with_budget_note(f"Error: file '{rel}' is {full.stat().st_size} bytes (too large to read inline).", used)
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
            return with_budget_note("\n".join(out), used)

        if op == "search_code":
            query = str(args.get("query", "")).strip()
            if not query:
                return with_budget_note("Error: search query cannot be empty.", used)
            needle = query.lower()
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
                            return with_budget_note(
                                "\n".join(matches) + f"\n... (capped at {MAX_SEARCH_MATCHES} matches)", used
                            )
            return with_budget_note("\n".join(matches) if matches else f"No matches for '{query}'.", used)

        raise ValueError(f"Unknown RepoWorkspace operation: {op}")

    def github_issues_tool(op: str, ctx: dict, args: dict) -> str:
        if op != "open_issue":
            raise ValueError(f"Unknown GitHubIssues operation: {op}")

        scan_id = str(args["scan_id"])
        repo = str(args["repo"])
        title = str(args["title"])
        body = str(args["body"])
        severity = str(args["severity"])

        idem_key = ctx.get("idempotency_key") or f"{scan_id}:{repo}:{title}"
        if idem_key in idempotent_results:
            return idempotent_results[idem_key]

        validate_repo_slug(repo)
        formatted_body = (
            f"{body}\n\n---\n"
            f"*Opened by `auto-org` SecurityScanner (`{scan_id}`, severity: `{severity}`).*"
        )

        if dry_run:
            result = f"[DRY-RUN] Would open issue on {repo}: [{severity}] {title}"
        else:
            rc, stdout, stderr = _run(
                ["gh", "issue", "create", "--repo", repo, "--title", title, "--body", formatted_body],
                Path(tempfile.gettempdir()),
            )
            if rc != 0:
                raise RuntimeError(f"gh issue create failed on {repo}: {stderr}")
            result = stdout

        idempotent_results[idem_key] = result
        opened_issues.append((severity, title, result))
        return result

    return {"RepoWorkspace": repo_workspace_tool, "GitHubIssues": github_issues_tool}, opened_issues
