"""
GitHubSoftwareFactory — LangGraph (Python 3.12) Runner.
Connects to any real GitHub repo (`--repo owner/name`, `--issue N`), triages issues,
fixes bugs / implements features, runs real unit tests + cross-vendor review, and opens real PRs!
"""
import argparse
import json
import os
from pathlib import Path
import subprocess

from autoorg import AutoOrgLangGraphEngine
from contracts import GitHubIssueEvent, GitHubSoftwareFactoryNames
from tools import RepoClonePool, build_github_factory_tools

HERE = Path(__file__).parent


def fetch_github_issues(repo: str, issue_nums: list[int]) -> list[tuple[int, str, str]]:
    if issue_nums:
        out = []
        for n in issue_nums:
            p = subprocess.run(
                ["gh", "issue", "view", str(n), "--repo", repo, "--json", "number,title,body"],
                capture_output=True, text=True, check=True,
            )
            d = json.loads(p.stdout)
            out.append((int(d["number"]), d["title"], d["body"]))
        return out
    p = subprocess.run(
        ["gh", "issue", "list", "--repo", repo, "--state", "open", "--json", "number,title,body"],
        capture_output=True, text=True, check=True,
    )
    items = sorted(json.loads(p.stdout), key=lambda d: int(d["number"]))
    return [(int(d["number"]), d["title"], d["body"]) for d in items]


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repo", default="danielgerlag/auto-org-factory-demo")
    parser.add_argument("--bindings", default=str(HERE.parent / "bindings" / "aorg.deepagents.toml"))
    parser.add_argument("--issue", type=int, action="append", default=[])
    args = parser.parse_args()

    pool = RepoClonePool(args.repo, runtime_tag="langgraph")
    try:
        tools_map, opened_prs = build_github_factory_tools(pool)
        bindings_path = Path(args.bindings).resolve()
        engine = AutoOrgLangGraphEngine.from_files(
            bundle_path=HERE / "github-factory.orgir.json",
            bindings_path=bindings_path,
            tools=tools_map,
        )
        if engine.sandboxes is not None:
            profiles = (engine.sandboxes.cfg.get("profiles") or {})
            profile_name = "gh-builder" if "gh-builder" in profiles else next(iter(profiles), None)
            if profile_name and isinstance(profiles.get(profile_name), dict):
                prof_cfg = profiles[profile_name]
                pool.attach_sandboxes(engine.sandboxes, profile_name, prof_cfg)
                print(f"Sandbox: {engine.sandboxes.cfg.get('backend')} (profile={profile_name}, egress={prof_cfg.get('egress', 'deny_all')})")
                for cred in prof_cfg.get("credentials") or []:
                    env_name = str(cred.get("secret_env") or "")
                    if env_name and not os.environ.get(env_name):
                        print(f'  ⚠ Host env `{env_name}` is unset — run `export {env_name}="$(gh auth token)"` so the egress proxy can inject `{cred.get("name")}` credentials.')

        builder_tier = engine.bindings.get("models", {}).get("tiers", {}).get("builder-llm", {})
        print(f"Bindings: {bindings_path.name} (builder-llm={builder_tier.get('provider')}/{builder_tier.get('deployment')})")

        issues = fetch_github_issues(args.repo, args.issue)
        print(f"Processing {len(issues)} GitHub issue(s) on `{args.repo}` via LangGraph...\n")
        for num, title, body in issues:
            issue_id = f"GH-{num}"
            print(f"--- Issue #{num}: {title} ---")
            before = len(engine.flight_log)
            before_sbx = len(engine.sandboxes.get_audit_events(limit=1000)) if engine.sandboxes is not None else 0
            ev: GitHubIssueEvent = {"issue_id": issue_id, "issue_number": num, "title": title, "body": body}
            engine.submit_external(issue_id, "GitHubWebhook", GitHubSoftwareFactoryNames.Actors.TriageActor, "GitHubIssueEvent", dict(ev))
            for fl in engine.flight_log[before:]:
                print(f"  • {fl['event_kind']:24s} | {fl['principal']:34s} | {fl['detail']}")
            if engine.sandboxes is not None:
                sbx_events = engine.sandboxes.get_audit_events(limit=1000)[before_sbx:]
                if sbx_events:
                    print("  Sandbox & Egress Audit:")
                    for se in sbx_events:
                        print(f"    [{se.kind:13s}] {se.agent_name}/{se.thread_key} | {se.summary}")
            print()

        print(f"Opened PRs (LangGraph): {opened_prs}")
    finally:
        pool.cleanup()


if __name__ == "__main__":
    main()
