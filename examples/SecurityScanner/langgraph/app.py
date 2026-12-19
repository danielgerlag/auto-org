"""
SecurityScanner — LangGraph (Python 3.12) Runner.
Points at any GitHub repository (`--repo owner/repo`), runs parallel Foundry security audits
with Kimi K3 and DeepSeek, collates findings, and opens GitHub issues via ScanCoordinator.
"""
import argparse
from datetime import datetime, timezone
from pathlib import Path

from autoorg import AutoOrgLangGraphEngine
from contracts import ScanRequested, SecurityScannerNames
from tools import RepoClonePool, build_security_scanner_tools

HERE = Path(__file__).parent


def main() -> None:
    parser = argparse.ArgumentParser(description="Run the SecurityScanner auto-org example on a GitHub repository.")
    parser.add_argument("--repo", required=True, help="Target GitHub repository slug (owner/repo)")
    parser.add_argument("--bindings", default=str(HERE.parent / "bindings" / "aorg.dev.toml"))
    parser.add_argument("--dry-run", action="store_true", help="Preview collated issues without creating them on GitHub")
    args = parser.parse_args()

    pool = RepoClonePool(args.repo)
    try:
        tools_map, opened_issues = build_security_scanner_tools(pool, dry_run=args.dry_run)
        engine = AutoOrgLangGraphEngine.from_files(
            bundle_path=HERE / "scanner.orgir.json",
            bindings_path=Path(args.bindings).resolve(),
            tools=tools_map,
        )

        tiers = engine.bindings.get("models", {}).get("tiers", {})
        print(
            f"Models: kimi-scanner={tiers.get('kimi-scanner', {}).get('deployment')}, "
            f"deepseek-scanner={tiers.get('deepseek-scanner', {}).get('deployment')}, "
            f"collator-llm={tiers.get('collator-llm', {}).get('deployment')}"
        )

        scan_id = f"SCAN-{datetime.now(timezone.utc):%Y%m%d%H%M%S}"
        print(f"\n--- Starting security scan `{scan_id}` on `{args.repo}` (dry_run={args.dry_run}) ---")
        req: ScanRequested = {"scan_id": scan_id, "repo": args.repo}
        engine.submit_external(
            scan_id,
            "ScanTrigger",
            SecurityScannerNames.Actors.ScanCoordinator,
            "ScanRequested",
            dict(req),
        )

        for ev in [f for f in engine.flight_log if f["correlation_id"] == scan_id]:
            print(f"  • {ev['event_kind']:<24} | {ev['principal']:<30} | {ev['detail']}")

        label = "previewed (dry-run)" if args.dry_run else "opened"
        print(f"\nIssues {label} ({len(opened_issues)}):")
        for severity, title, result in opened_issues:
            print(f"  [{severity}] {title} -> {result}")
    finally:
        pool.cleanup()


if __name__ == "__main__":
    main()
