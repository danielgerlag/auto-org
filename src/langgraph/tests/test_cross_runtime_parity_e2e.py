"""Run the same actor conformance fixture through both live runtime adapters."""
import json
from pathlib import Path
import subprocess
import sys

import pytest

CLI = Path(__file__).resolve().parents[3] / "src" / "core" / "AutoOrg.Cli"


def test_actor_features_certify_across_runtimes():
    def certify(*target):
        result = subprocess.run(
            ["dotnet", "run", "--no-build", "--project", str(CLI), "--",
             "certify", *target, "--suite", "actor-features", "--json"],
            capture_output=True, text=True, timeout=90,
        )
        assert result.returncode == 0, result.stdout + result.stderr
        report = json.loads(result.stdout)
        assert report["passed"]
        return {c["id"]: c["detail"] for c in report["suites"][0]["checks"]}

    dotnet = certify("--builtin", "dotnet")
    python = certify("--adapter", f'"{sys.executable}" -m autoorg.tck_adapter')
    for check in ("11.3", "11.4", "11.5", "11.7", "11.8", "11.9", "11.10", "11.11", "11.12", "11.13"):
        assert python[check] == dotnet[check]


@pytest.mark.parametrize("name", ["len", "count", "size"])
def test_string_length_uses_utf16_but_lists_count_elements(name):
    from autoorg_core.kernel import eval_expr

    def measure(value):
        return eval_expr({"$type": "call", "funcName": name, "args": [{"$type": "lit", "value": value}]}, {})

    assert measure("a\U0001F600") == 3
    assert measure(["a", "\U0001F600"]) == 2