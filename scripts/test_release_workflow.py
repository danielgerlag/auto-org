import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[1]
WORKFLOWS = ROOT / ".github" / "workflows"
TAG = "v0.1.0-preview.14"


def workflow(name):
    # BaseLoader preserves GitHub's "on" key (YAML 1.1 otherwise reads it as true).
    return yaml.load((WORKFLOWS / name).read_text(encoding="utf-8"), Loader=yaml.BaseLoader)


def step(job, name):
    return next(item for item in job["steps"] if item.get("name") == name)


class ReleaseWiringTests(unittest.TestCase):
    def setUp(self):
        self.release = workflow("release.yml")

    def test_release_publishes_binaries_and_cloudformation_templates(self):
        jobs = self.release["jobs"]
        release = jobs["publish-github-release"]
        publish = step(release, "Publish binaries to GitHub Release")
        attach = step(release, "Attach CloudFormation templates")
        checksums = step(release, "Build desktop-agent packages")
        self.assertEqual("build-binaries", release["needs"])
        self.assertEqual("${{ steps.ver.outputs.tag }}", release["outputs"]["tag"])
        self.assertEqual("${{ github.event_name != 'workflow_dispatch' || !inputs.dry_run }}", publish["if"])
        self.assertEqual("${{ github.token }}", publish["env"]["GH_TOKEN"])
        self.assertIn('gh release create "$TAG"', publish["run"])
        self.assertIn("--verify-tag", publish["run"])
        self.assertIn('gh release upload "$TAG"', publish["run"])
        self.assertLess(publish["run"].index("gh release create"), publish["run"].index("gh release upload"))
        self.assertIn("sha256sum aorg-*", checksums["run"])
        self.assertLess(release["steps"].index(checksums), release["steps"].index(attach))
        self.assertIn("cp infra/aws/ecs/aorg-ecs.yaml dist-release/aorg-ecs.yaml", attach["run"])
        self.assertIn("cp infra/aws/ec2/aorg-ec2.yaml dist-release/aorg-ec2.yaml", attach["run"])
        self.assertNotIn("publish-aws-templates", jobs)
        self.assertNotIn("AWS_ROLE_ARN", str(self.release))
        self.assertFalse((WORKFLOWS / "publish-aws-templates.yml").exists())
        self.assertFalse((ROOT / "scripts" / "publish-aws-templates.sh").exists())

    def test_manual_release_requires_exact_tag_before_any_publication_job(self):
        jobs = self.release["jobs"]
        verify = jobs["verify"]
        preflight = step(verify, "Require an existing tag for manual publication")
        self.assertEqual("${{ github.event_name == 'workflow_dispatch' && !inputs.dry_run }}", preflight["if"])
        self.assertEqual("${{ inputs.version }}", preflight["env"]["VERSION"])
        self.assertEqual(verify["steps"][0], {"uses": "actions/checkout@v4"})
        self.assertEqual(preflight, verify["steps"][1])
        for name in ("publish-nuget", "publish-pypi", "build-binaries"):
            self.assertEqual("verify", jobs[name]["needs"])
        self.assertIn("--verify-tag", step(jobs["publish-github-release"], "Publish binaries to GitHub Release")["run"])

        bash = shutil.which("bash")
        if not bash:
            self.skipTest("bash is required to run the tag check")
        with tempfile.TemporaryDirectory() as directory:
            calls = Path(directory) / "git"
            setup = """
git() {
  printf '%s\\n' "$*" >> "$GIT_CALLS"
  [[ "$MOCK_TAG" == "exists" ]]
}
"""
            for outcome, version, code in (("exists", "0.1.0-preview.14", 0),
                                            ("missing", "0.1.0-preview.14", 1),
                                            ("exists", "bad/tag", 1)):
                with self.subTest(outcome=outcome, version=version):
                    calls.write_text("", encoding="utf-8")
                    env = dict(os.environ, GIT_CALLS=str(calls), MOCK_TAG=outcome, VERSION=version)
                    result = subprocess.run([bash, "-c", setup + preflight["run"]], env=env,
                                            capture_output=True, text=True)
                    self.assertEqual(code, result.returncode, result.stderr)
                    if version == "bad/tag":
                        self.assertFalse(calls.read_text())
                    else:
                        self.assertEqual([f"ls-remote --exit-code origin refs/tags/{TAG}"],
                                         calls.read_text().splitlines())
                    if outcome == "missing":
                        self.assertIn(f"Tag {TAG} must already exist", result.stderr)

    def test_release_keeps_marketplace_publication_independent(self):
        jobs = self.release["jobs"]
        release = jobs["publish-github-release"]
        marketplace = jobs["publish-agent-plugins"]
        build = step(release, "Build desktop-agent packages")
        upload = step(release, "Upload marketplace for publishing")
        download = step(marketplace, "Download marketplace")
        extract = step(marketplace, "Extract marketplace")
        publish = step(marketplace, "Publish plugins to the marketplace branch")
        self.assertIn("tar -czf dist-agents/marketplace.tar.gz -C dist-agents marketplace", build["run"])
        self.assertEqual("${{ github.event_name != 'workflow_dispatch' || !inputs.dry_run }}", upload["if"])
        self.assertEqual("true", upload["continue-on-error"])
        self.assertEqual("agent-marketplace-${{ steps.ver.outputs.tag }}", upload["with"]["name"])
        self.assertEqual("dist-agents/marketplace.tar.gz", upload["with"]["path"])
        self.assertEqual("error", upload["with"]["if-no-files-found"])
        self.assertEqual("publish-github-release", marketplace["needs"])
        self.assertEqual("${{ github.event_name != 'workflow_dispatch' || !inputs.dry_run }}", marketplace["if"])
        self.assertEqual("agent-marketplace-${{ needs.publish-github-release.outputs.tag }}", download["with"]["name"])
        self.assertEqual("dist-agents", download["with"]["path"])
        self.assertEqual("tar -xzf dist-agents/marketplace.tar.gz -C dist-agents", extract["run"])
        self.assertEqual("${{ needs.publish-github-release.outputs.tag }}", publish["env"]["TAG"])
        self.assertIn("bash scripts/publish_agent_plugins.sh dist-agents/marketplace", publish["run"])

    def test_marketplace_archive_preserves_hidden_files_and_launcher_modes(self):
        bash = shutil.which("bash")
        if not bash:
            self.skipTest("bash is required to run tar")
        release = self.release["jobs"]["publish-github-release"]
        marketplace = self.release["jobs"]["publish-agent-plugins"]
        build = step(release, "Build desktop-agent packages")
        archive = next(line.strip() for line in build["run"].splitlines() if "tar -czf" in line)
        extract = step(marketplace, "Extract marketplace")["run"]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            tree = root / "dist-agents" / "marketplace"
            launchers = tree / "claude" / "launcher"
            launchers.mkdir(parents=True)
            (launchers / "aorg-mcp").write_text("launcher\n", encoding="utf-8")
            (launchers / "server.pin").write_text("pin\n", encoding="utf-8")
            hidden = tree / ".claude-plugin"
            hidden.mkdir()
            (hidden / "plugin.json").write_text("{}", encoding="utf-8")
            subprocess.run([bash, "-c", "chmod 755 dist-agents/marketplace/claude/launcher/aorg-mcp && "
                           f"chmod 644 dist-agents/marketplace/claude/launcher/server.pin && {archive}"],
                           cwd=root, check=True)
            with tarfile.open(root / "dist-agents" / "marketplace.tar.gz") as packed:
                if os.name != "nt":
                    self.assertEqual(0o755, packed.getmember("marketplace/claude/launcher/aorg-mcp").mode)
                self.assertEqual(0o644, packed.getmember("marketplace/claude/launcher/server.pin").mode)
                self.assertIn("marketplace/.claude-plugin/plugin.json", packed.getnames())
            shutil.rmtree(tree)
            subprocess.run([bash, "-c", extract], cwd=root, check=True)
            self.assertEqual("{}", (hidden / "plugin.json").read_text(encoding="utf-8"))
            if os.name != "nt":
                self.assertEqual(0o755, (launchers / "aorg-mcp").stat().st_mode & 0o777)
                self.assertEqual(0o644, (launchers / "server.pin").stat().st_mode & 0o777)


if __name__ == "__main__":
    unittest.main()
