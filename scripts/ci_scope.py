#!/usr/bin/env python3
"""Select PR checks from changed paths, or validate the final CI gate."""
from __future__ import annotations

import argparse
from fnmatch import fnmatchcase
import json
import os
from pathlib import Path
import subprocess
import sys

from check_desktop_safeguards import SAFEGUARDS


JOBS = {
    "helm": "helm-chart",
    "orleans": "orleans-providers",
    "persistence": "persistence-contracts",
    "persistence_tla": "persistence-tla",
    "dotnet": "dotnet-and-tla",
    "dotnet_examples": "dotnet-examples",
    "messaging": "messaging-orders",
    "microsaas_macos": "microsaas-macos",
    "python": "python-langgraph",
    "snippets": "documentation-snippets",
    "binaries": "build-binaries",
    "aws_templates": "aws-template-workflows",
    "tlaps": "tlaps-proofs",
    "desktop": "desktop-apps",
    "desktop_safeguards": "desktop-safeguards",
    "windows_arm": "windows-arm",
}
# The mutation suite only needs rerunning when a code line it breaks, or the tests that must notice, change.
SAFEGUARD_INPUTS = {file for _, file, *_ in SAFEGUARDS} | {
    "scripts/check_desktop_safeguards.py", "scripts/test_desktop_safeguards.py",
}
DOTNET = {"dotnet", "dotnet_examples", "snippets", "binaries"}
SHARED_RUNTIME = DOTNET | {"python", "orleans", "persistence", "persistence_tla", "desktop", "windows_arm"}
RULES = (
    (("src/maf/AutoOrg.Plugin.Postgres/*",), {"dotnet", "binaries", "persistence", "desktop", "orleans", "persistence_tla"}),
    (("src/messaging/*", "scripts/package_server_plugin.py", "scripts/package_server_plugins.sh",
      "scripts/check_installed_plugins.py", "scripts/check_server_isolation.py", "scripts/server_plugin_catalog.py", "scripts/publish_server_plugins.sh",
      "src/maf/AutoOrg.Plugin.*/*", ".github/workflows/test-installers.yml",
      ".github/actions/test-installed-plugins/*", ".github/actions/install-pr-artifacts/*"), {"dotnet", "binaries"}),
    (("tests/AutoOrg.Messaging.*.Tests/*", "scripts/test_package_server_plugin.py"), {"dotnet"}),
    (("src/python/autoorg-messaging-*/*",), {"python"}),
    (("src/core/AutoOrg.Plugin.Templates/*", "scripts/check_plugin_sdk.sh"), {"dotnet"}),
    (("src/core/AutoOrg.Plugin.Sdk/*", "src/core/AutoOrg.Core/*", "src/core/AutoOrg.Runtime/*",
      "src/maf/AutoOrg.Runtime.Maf/*"), SHARED_RUNTIME),
    (("src/core/AutoOrg.Cli/*", "src/core/AutoOrg.Verify/*",
      "src/core/AutoOrg.Visualizer/*", "src/mission-control/*"), DOTNET | {"python", "desktop"}),
    (("src/maf/AutoOrg.Server/*",),
     {"dotnet", "orleans", "persistence", "persistence_tla", "binaries", "desktop", "windows_arm"}),
    (("src/maf/AutoOrg.Runtime.Orleans/*",),
     {"dotnet", "orleans", "persistence_tla", "binaries"}),
    # The hosted server keeps everything in Postgres.
    (("src/maf/AutoOrg.Persistence.Postgres/*",),
     {"dotnet", "persistence", "persistence_tla", "binaries", "desktop"}),
    (("src/maf/AutoOrg.Persistence.*/*",),
     {"dotnet", "persistence", "persistence_tla", "binaries"}),
    (("src/maf/AutoOrg.Runtime.Foundry/*",), SHARED_RUNTIME),
    (("src/maf/AutoOrg.Runtime.Bedrock/*", "src/maf/AutoOrg.Runtime.OpenRouter/*",
      "src/maf/AutoOrg.Runtime.Vertex/*", "src/maf/AutoOrg.Runtime.GitHubCopilot/*",
      "src/maf/AutoOrg.Runtime.CopilotSdk/*",
      "src/maf/AutoOrg.Contracts.Generator/*", "src/maf/AutoOrg.Telemetry.Otlp/*",
      "src/maf/AutoOrg.Sandbox.*/*"),
     DOTNET | {"python"}),
    (("src/python/autoorg-core/tests/test_persistence_provider_contracts.py",
      "src/python/autoorg-core/tests/test_cosmos_provider_contracts.py",
      "src/python/autoorg-core/tests/test_persistence_contracts.py",
      "src/python/autoorg-core/tests/inbox_contract.py",
      "src/langgraph/tests/test_persistence_provider_contracts.py",
      "src/langgraph/tests/test_agent_replay.py",
      "src/python/autoorg-core/tests/conftest.py", "src/langgraph/tests/conftest.py"),
     {"python", "persistence"}),
    # desktop-apps also runs the tests of files that another program has open, which only Windows refuses to replace.
    (("src/python/autoorg-core/tests/test_files_in_use.py",), {"python", "desktop"}),
    (("src/python/autoorg-core/autoorg_core/atomic_files.py",), {"python", "persistence", "dotnet", "snippets", "desktop"}),
    (("tests/AutoOrg.Tests/FileInUseTests.cs",), {"dotnet", "desktop"}),
    (("src/python/autoorg-core/tests/*", "src/langgraph/tests/*"), {"python"}),
    # The .NET certification fault suite also drives the Python engine over stdio.
    (("src/python/autoorg-core/*", "src/langgraph/*"), {"python", "persistence", "dotnet", "snippets"}),
    (("tests/AutoOrg.Tests/tck_*fault.py",), {"dotnet"}),
    (("tests/AutoOrg.Tests/OrleansProviderTests.cs",), {"dotnet", "orleans"}),
    (("tests/AutoOrg.Tests/Persistence*Tests.cs",), {"dotnet", "persistence"}),
    (("tests/AutoOrg.Tests/IngressInboxTests*.cs",),
     {"dotnet", "orleans", "persistence"}),
    (("tests/AutoOrg.Tests/*Tests.cs", "tests/AutoOrg.Tests/Fuzz/*"), {"dotnet"}),
    (("tests/fixtures/*",), {"dotnet", "python"}),
    (("specs/tla/proofs/*", "scripts/check_tla_proofs.sh"), {"tlaps"}),
    (("specs/tla/*",), {"dotnet", "persistence_tla"}),
    (("examples/*/maf/*",), {"dotnet", "dotnet_examples", "snippets"}),
    (("examples/*/langgraph/*",), {"python", "dotnet_examples"}),
    (("examples/MicroSaaSCompany/*",), {"dotnet", "dotnet_examples", "python", "snippets", "microsaas_macos"}),
    (("examples/LiveTreasuryBank/*", "examples/GitHubSoftwareFactory/*", "examples/RequestBoard/*"), {"dotnet", "dotnet_examples", "python", "snippets", "desktop"}),
    (("examples/*",), {"dotnet", "dotnet_examples", "python", "snippets"}),
    (("specs/*",), {"dotnet", "dotnet_examples", "python"}),
    (("infra/kubernetes/*",), {"helm", "dotnet", "binaries"}),
    (("infra/hosted/*",), {"desktop"}),
    (("infra/scale-test/server/Dockerfile.acr",), {"dotnet", "python", "persistence", "desktop"}),
    (("infra/aws/ecs/Dockerfile",), {"dotnet", "binaries", "desktop"}),
    (("infra/aws/ecs/aorg-ecs.yaml", "infra/aws/ec2/aorg-ec2.yaml"), {"dotnet", "binaries", "aws_templates"}),
    ((".github/workflows/release.yml", ".github/workflows/publish-aws-templates.yml",
      "scripts/publish-aws-templates.sh", "scripts/test_publish_aws_templates.py"), {"aws_templates"}),
    (("infra/scale-test/*",), {"dotnet", "python", "persistence"}),
    (("infra/*",), {"dotnet", "binaries"}),
    (("scripts/verify_orleans.sh", "scripts/verify_orleans_failover.py", "tests/OrleansFailover/*"), {"orleans"}),
    (("scripts/*verify_persistence.py", "scripts/verify_memory_interop.*",
      "scripts/verify_inbox_interop.*", "scripts/test_verify_actor_takeover.py", "src/core/AutoOrg.Cli/*Interop*.cs",
      "src/core/AutoOrg.Cli/HandoffWorker.cs", "src/langgraph/autoorg/tck_handoff.py",
      "src/python/autoorg-core/autoorg_core/tck_interop.py"),
     {"persistence"}),
    (("scripts/*verify_persistence_tla.py",), {"persistence_tla"}),
    (("scripts/*compare_runtime.py", "scripts/runtime_campaign.py", "tests/recovery-corpus/*", "tests/RecoveryComparison/*", ".github/workflows/runtime-comparison.yml"), {"python"}),
    (("scripts/*verify_examples.py",), {"dotnet_examples", "python", "snippets"}),
    # Both jobs run the whole suite.
    (("tests/desktop/*",), {"desktop", "windows_arm"}),
    (("tools/map-app/*", "templates/*", "packaging/agents/*", "assets/icons/*",
      ".claude-plugin/*", ".agents/plugins/*", "scripts/*verify_templates.py",
      "scripts/*build_agent_packages.py", "scripts/check_desktop_safeguards.py", "scripts/test_desktop_safeguards.py",
      "scripts/test_server_dockerfiles.py", ".dockerignore"), {"desktop"}),
    (("scripts/*check_spec_and_skill_drift.py", "libs/*", "skills/*", "evals/skills/*"), {"snippets"}),
    (("scripts/*build_verification_playground.py",), {"dotnet_examples"}),
    (("scripts/publish_binaries.sh", "scripts/prepare_z3.py", "packaging/z3/*"), {"binaries", "windows_arm"}),
)


def select_jobs(paths: list[str]) -> set[str]:
    selected: set[str] = set()
    for path in paths:
        if path == ".github/workflows/ci.yml" or path in (
            "scripts/ci_scope.py", "scripts/test_ci_scope.py",
        ):
            return set(JOBS)
        if path.endswith(".md"):
            selected.add("snippets")
            continue
        if path.startswith("docs/"):
            continue
        if path in SAFEGUARD_INPUTS or fnmatchcase(path, "tests/desktop/*"):
            selected.add("desktop_safeguards")
        if path.startswith(("examples/EventDrivenOrders/", "src/messaging/", "src/python/autoorg-messaging-",
                            "scripts/package_server_plugin")) or Path(path).stem in {
            "MessagingHost", "MessagingPlugins", "MessagingMapper", "MessagingBindings", "Messaging",
            "messaging_host", "messaging", "BindingsCommand", "ApplianceHostBuilder", "PluginPackages",
        }:
            selected.add("messaging")
        # First match wins: specific infrastructure rules precede the general one.
        for patterns, jobs in RULES:
            if any(fnmatchcase(path, pattern) for pattern in patterns):
                selected.update(jobs)
                break
        else:
            # New or unclassified inputs must not silently lose coverage.
            return set(JOBS)
    return selected


def gate_errors(needs: dict) -> list[str]:
    changes = needs["changes"]
    if changes["result"] != "success":
        return [f"Change detection: {changes['result']}"]
    errors = []
    for key, job in JOBS.items():
        selection = changes["outputs"].get(key)
        result = needs[job]["result"]
        allowed = {"success"} if selection == "true" else {"success", "skipped"}
        if selection not in ("true", "false") or result not in allowed:
            errors.append(f"{job}: selected={selection}, result={result}")
    return errors


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--all", action="store_true")
    mode.add_argument("--base")
    mode.add_argument("--check-results", action="store_true")
    parser.add_argument("--head")
    args = parser.parse_args()
    if args.check_results:
        errors = gate_errors(json.loads(os.environ["NEEDS_JSON"]))
        if errors:
            print("\n".join(errors), file=sys.stderr)
            return 1
        print("All required CI jobs passed; unaffected jobs were skipped.")
        return 0
    if args.all:
        selected = set(JOBS)
    else:
        if not args.head:
            parser.error("--base requires --head")
        changed = subprocess.check_output([
            "git", "diff", "--name-only", "--no-renames", "-z",
            f"{args.base}...{args.head}", "--",
        ])
        selected = select_jobs(os.fsdecode(changed).split("\0")[:-1])
    output = "".join(f"{key}={str(key in selected).lower()}\n" for key in JOBS)
    print(output, end="")
    if destination := os.environ.get("GITHUB_OUTPUT"):
        with Path(destination).open("a") as stream:
            stream.write(output)
    return 0


if __name__ == "__main__":
    sys.exit(main())
