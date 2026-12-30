import os
from pathlib import Path
import tempfile
import unittest

from check_spec_and_skill_drift import (
    ROOT,
    check_implement_skill,
    check_libs,
    check_runtime_target_spec,
    check_skill_hygiene,
    resolve_aorg_cmd,
    run_all_checks,
)


class DriftCheckTests(unittest.TestCase):
    def test_repo_passes_all_drift_checks(self):
        self.assertEqual([], run_all_checks(ROOT, check_fmt=True))

    def test_detects_missing_tck_op_and_contract_prefix(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "docs").mkdir()
            (root / "src/core/AutoOrg.Cli").mkdir(parents=True)
            (root / "src/core/AutoOrg.Verify").mkdir(parents=True)
            (root / "src/core/AutoOrg.Core").mkdir(parents=True)

            (root / "src/core/AutoOrg.Cli/DotNetRuntimeTckAdapter.cs").write_text(
                '  "hello" => ok,\n  "new_secret_op" => ok,\n', encoding="utf-8"
            )
            (root / "src/core/AutoOrg.Verify/RuntimeCertificationHarness.cs").write_text(
                "RunSuite1Async();\nRunSuite2Async();\n", encoding="utf-8"
            )
            (root / "src/core/AutoOrg.Core/OrgBundle.cs").write_text(
                'contractCanonical.Append("ORG:");\ncontractCanonical.Append("NEWPREFIX:");\n', encoding="utf-8"
            )
            (root / "docs/runtime-target-spec.md").write_text(
                "all 1 suites\nThe 1 protocol operations\n`hello`\nORG:\n", encoding="utf-8"
            )

            errors = check_runtime_target_spec(root)
            joined = "\n".join(errors)
            self.assertIn("new_secret_op", joined)
            self.assertIn("all 2 suites", joined)
            self.assertIn("The 2 protocol operations", joined)
            self.assertIn("NEWPREFIX:", joined)

    def test_detects_missing_compaction_strategy_and_oversized_skill(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "skills/auto-org-implement").mkdir(parents=True)
            (root / "src/core/AutoOrg.Core").mkdir(parents=True)

            (root / "src/core/AutoOrg.Core/BindingsConfig.cs").write_text(
                'if (strategy is not ("none" or "sliding_window" or "new_strategy"))\n', encoding="utf-8"
            )
            (root / "skills/auto-org-implement/SKILL.md").write_text(
                "---\nname: auto-org-implement\ndescription: test\n---\n" + ("line\n" * 15), encoding="utf-8"
            )

            impl_errors = check_implement_skill(root)
            self.assertTrue(any("new_strategy" in e for e in impl_errors))
            hygiene_errors = check_skill_hygiene(root, max_lines=10)
            self.assertTrue(any("exceeding cap of 10" in e for e in hygiene_errors))

    def test_detects_stale_vscode_skill_copy(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "skills/auto-org-author").mkdir(parents=True)
            (root / "editors/vscode-aorg").mkdir(parents=True)
            (root / "skills/auto-org-author/SKILL.md").write_text(
                "---\nname: auto-org-author\ndescription: v2\n---\nbody\n", encoding="utf-8"
            )
            (root / "editors/vscode-aorg/aorg-author-skill.md").write_text(
                "---\nname: auto-org-author\ndescription: v1\n---\nold\n", encoding="utf-8"
            )
            errors = check_skill_hygiene(root)
            self.assertTrue(any("out of sync" in e for e in errors))

    def test_detects_invalid_lib_toml(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "libs/broken").mkdir(parents=True)
            (root / "libs/broken/bindings.example.toml").write_text("[tools.Bad\n", encoding="utf-8")
            errors = check_libs(root, check_fmt=False)
            self.assertTrue(any("invalid TOML" in e for e in errors))

    def test_cli_is_the_newest_build_of_this_checkout_or_an_error(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            with self.assertRaisesRegex(RuntimeError, "dotnet build src/core/AutoOrg.Cli"):
                resolve_aorg_cmd(root)
            for age, configuration in enumerate(("Release", "Debug")):
                dll = root / f"src/core/AutoOrg.Cli/bin/{configuration}/net10.0/aorg.dll"
                dll.parent.mkdir(parents=True)
                dll.touch()
                os.utime(dll, (1000 - age, 1000 - age))
            self.assertEqual("Release", Path(resolve_aorg_cmd(root)[1]).parts[-3])


if __name__ == "__main__":
    unittest.main()
