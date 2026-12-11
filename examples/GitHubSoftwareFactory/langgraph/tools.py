"""
Plane 3 Python Tool Adapters for `GitHubSoftwareFactory` (LangGraph target).
Maps 1:1 to the 3 `tool` declarations in `github-factory.aorg`:
  • `GitWorkspace` -> git_workspace_tool(op, ctx, args)
  • `TestRunner`   -> test_runner_tool(op, ctx, args)
  • `GitHubApi`    -> github_api_tool(op, ctx, args)  [external_irreversible, denied from agents!]
"""
from __future__ import annotations

import hashlib
from pathlib import Path
import shutil
import subprocess
import tempfile
from typing import Any


def _run(cmd: list[str], cwd: Path) -> tuple[int, str, str]:
    p = subprocess.run(cmd, cwd=str(cwd), capture_output=True, text=True, timeout=90)
    return p.returncode, p.stdout.strip(), p.stderr.strip()


class RepoClonePool:
    def __init__(self, repo_slug: str, runtime_tag: str = "langgraph"):
        self.repo_slug = repo_slug
        self.runtime_tag = runtime_tag
        self._clones: dict[str, Path] = {}

    def ensure_clone(self, correlation_id: str) -> Path:
        if correlation_id in self._clones:
            return self._clones[correlation_id]
        safe = "".join(c if (c.isalnum() or c == "-") else "_" for c in correlation_id)
        tmp = Path(tempfile.mkdtemp(prefix=f"aorg-gh-{self.runtime_tag}-{safe}-"))
        rc, _, err = _run(["gh", "repo", "clone", self.repo_slug, str(tmp), "--", "--depth=1"], tmp.parent)
        if rc != 0:
            raise RuntimeError(f"gh repo clone {self.repo_slug} failed: {err}")
        self._clones[correlation_id] = tmp
        return tmp

    def cleanup(self) -> None:
        for d in self._clones.values():
            shutil.rmtree(d, ignore_errors=True)
        self._clones.clear()


def build_github_factory_tools(pool: RepoClonePool) -> tuple[dict[str, Any], list[str]]:
    executed: dict[str, str] = {}
    opened_prs: list[str] = []

    def safe_path(root: Path, rel: str) -> Path | None:
        clean = rel.strip().lstrip("/\\")
        if not clean:
            return None
        full = (root / clean).resolve()
        return full if str(full).startswith(str(root.resolve())) else None

    def git_diff(cid: str) -> str:
        root = pool.ensure_clone(cid)
        _run(["git", "add", "-N", "."], root)
        _, diff, _ = _run(["git", "diff", "HEAD", "--", ".", ":(exclude)__pycache__"], root)
        return diff or "(no changes)"

    # 1. `tool GitWorkspace`
    def git_workspace_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        cid = ctx["correlation_id"]
        root = pool.ensure_clone(cid)
        if op == "list_files":
            rels = sorted(
                str(p.relative_to(root))
                for p in root.rglob("*")
                if p.is_file() and ".git" not in p.parts and "__pycache__" not in p.parts
            )
            return "\n".join(rels)
        if op == "read_file":
            fp = safe_path(root, str(args["path"]))
            return fp.read_text(encoding="utf-8") if (fp is not None and fp.is_file()) else f"FILE_NOT_FOUND: {args['path']}"
        if op == "write_file":
            fp = safe_path(root, str(args["path"]))
            if fp is None:
                return f"INVALID_PATH: {args['path']}"
            fp.parent.mkdir(parents=True, exist_ok=True)
            content = str(args["content"])
            fp.write_text(content, encoding="utf-8")
            return f"Wrote {len(content)} chars to {args['path']}"
        if op == "git_diff":
            return git_diff(cid)
        if op == "compute_diff_hash":
            return hashlib.sha256(git_diff(cid).encode("utf-8")).hexdigest()[:12]
        raise ValueError(f"Unknown GitWorkspace op: {op}")

    # 2. `tool TestRunner`
    def test_runner_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        assert op == "run_tests"
        root = pool.ensure_clone(ctx["correlation_id"])
        rc, out, err = _run(["python3", "-m", "unittest", "-v"], root)
        return "Passed" if rc == 0 else f"Failed:\n{out}\n{err}"

    # 3. `tool GitHubApi` (`effect: external_irreversible` -> post-commit Outbox with ctx["idempotency_key"]!)
    def github_api_tool(op: str, ctx: dict[str, Any], args: dict[str, Any]) -> str:
        if op == "label_and_comment":
            num = int(args["issue_number"])
            label = str(args["label"])
            idem = ctx.get("idempotency_key") or f"{ctx['correlation_id']}:label:{num}:{label}"
            if idem in executed:
                return executed[idem]
            body = f"{args['comment']}\n\n_(Runtime: `{pool.runtime_tag}` | IdempotencyKey: `{idem}`)_"
            edit_rc, _, edit_err = _run(["gh", "issue", "edit", str(num), "--repo", pool.repo_slug, "--add-label", label], Path.cwd())
            cmt_rc, url, cmt_err = _run(["gh", "issue", "comment", str(num), "--repo", pool.repo_slug, "--body", body], Path.cwd())
            if edit_rc != 0 or cmt_rc != 0:
                raise RuntimeError(f"GitHub label/comment failed for #{num}: edit=({edit_rc}:{edit_err}) comment=({cmt_rc}:{cmt_err})")
            res = f"Labeled #{num} [{label}] -> {url}"
            executed[idem] = res
            return res

        if op == "push_branch_and_open_pr":
            num = int(args["issue_number"])
            diff_hash = str(args["diff_hash"])
            idem = ctx.get("idempotency_key") or f"{ctx['correlation_id']}:pr:{num}:{diff_hash}"
            if idem in executed:
                return executed[idem]
            root = pool.ensure_clone(ctx["correlation_id"])
            clean_branch = f"{pool.runtime_tag}/{str(args['branch']).lstrip('/')}-{diff_hash[:6]}".replace(" ", "-")
            _run(["git", "checkout", "-b", clean_branch], root)
            _run(["git", "add", "--", ".", ":(exclude)__pycache__"], root)
            _run(["git", "commit", "-m", f"{args['title']} (#{num})"], root)
            rc, _, err = _run(["git", "push", "-u", "origin", clean_branch], root)
            if rc != 0:
                raise RuntimeError(f"git push failed: {err}")

            pr_body = (
                f"Closes #{num}\n\n{args['body']}\n\n---\n"
                f"- **Runtime**: `{pool.runtime_tag}` (`.aorg` verified Plane 1 `OrgBundle`)\n"
                f"- **Verified `diff_hash`**: `{diff_hash}` (matched `TestRunner` + cross-vendor `ReviewerAgent`)\n"
                f"- **Outbox `IdempotencyKey`**: `{idem}`"
            )
            pr_rc, pr_url, pr_err = _run([
                "gh", "pr", "create", "--repo", pool.repo_slug, "--base", "main", "--head", clean_branch,
                "--title", f"[{pool.runtime_tag}] {args['title']}", "--body", pr_body,
            ], root)
            if pr_rc != 0:
                raise RuntimeError(f"gh pr create failed: {pr_err}")
            opened_prs.append(pr_url)
            executed[idem] = pr_url
            return pr_url

        raise ValueError(f"Unknown GitHubApi op: {op}")

    return {
        "GitWorkspace": git_workspace_tool,
        "TestRunner": test_runner_tool,
        "GitHubApi": github_api_tool,
    }, opened_prs
