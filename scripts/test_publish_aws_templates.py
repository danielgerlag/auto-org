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
IMAGE = "ghcr.io/danielgerlag/aorg-server"


def workflow(name):
    # BaseLoader preserves GitHub's "on" key (YAML 1.1 otherwise reads it as true).
    return yaml.load((WORKFLOWS / name).read_text(encoding="utf-8"), Loader=yaml.BaseLoader)


def step(job, name):
    return next(item for item in job["steps"] if item.get("name") == name)


class ReleaseWiringTests(unittest.TestCase):
    def setUp(self):
        self.release = workflow("release.yml")
        self.templates = workflow("publish-aws-templates.yml")

    def test_release_calls_templates_after_publication_without_a_token_event(self):
        jobs = self.release["jobs"]
        release = jobs["publish-github-release"]
        publish = step(release, "Publish binaries to GitHub Release")
        call = jobs["publish-aws-templates"]
        self.assertEqual("build-binaries", release["needs"])
        self.assertEqual("${{ steps.ver.outputs.tag }}", release["outputs"]["tag"])
        self.assertEqual("${{ github.event_name != 'workflow_dispatch' || !inputs.dry_run }}", publish["if"])
        self.assertEqual("${{ github.token }}", publish["env"]["GH_TOKEN"])
        self.assertIn('gh release create "$TAG"', publish["run"])
        self.assertIn('--verify-tag', publish["run"])
        self.assertIn('gh release upload "$TAG"', publish["run"])
        self.assertLess(publish["run"].index("gh release create"), publish["run"].index("gh release upload"))
        self.assertEqual("publish-github-release", call["needs"])
        self.assertEqual(publish["if"], call["if"])
        self.assertEqual("./.github/workflows/publish-aws-templates.yml", call["uses"])
        self.assertEqual({"tag": "${{ needs.publish-github-release.outputs.tag }}"}, call["with"])
        self.assertEqual({"AWS_ROLE_ARN": "${{ secrets.AWS_ROLE_ARN }}"}, call["secrets"])
        self.assertEqual({"contents": "read", "id-token": "write", "packages": "read"}, call["permissions"])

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
        self.assertIn('--verify-tag', step(jobs["publish-github-release"], "Publish binaries to GitHub Release")["run"])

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

    def test_release_keeps_marketplace_failure_independent_from_template_publication(self):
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
        self.assertEqual(jobs["publish-aws-templates"]["if"], marketplace["if"])
        self.assertEqual("agent-marketplace-${{ needs.publish-github-release.outputs.tag }}", download["with"]["name"])
        self.assertEqual("dist-agents", download["with"]["path"])
        self.assertEqual("tar -xzf dist-agents/marketplace.tar.gz -C dist-agents", extract["run"])
        self.assertEqual("${{ needs.publish-github-release.outputs.tag }}", publish["env"]["TAG"])
        self.assertIn("bash scripts/publish_agent_plugins.sh dist-agents/marketplace", publish["run"])

    def test_standalone_events_manual_tag_and_reusable_inputs_are_preserved(self):
        triggers = self.templates["on"]
        self.assertEqual({"branches": ["main"], "paths": [
            "infra/aws/ecs/aorg-ecs.yaml", "infra/aws/ec2/aorg-ec2.yaml",
        ]}, triggers["push"])
        self.assertEqual({"types": ["published"]}, triggers["release"])
        self.assertEqual({"tag": {"description": "Optional existing Git tag to publish versioned templates for (e.g. v0.1.0)",
                                  "required": "false", "type": "string"}},
                         triggers["workflow_dispatch"]["inputs"])
        self.assertEqual({"tag": {"description": "Git tag to publish versioned templates for",
                                  "required": "true", "type": "string"}},
                         triggers["workflow_call"]["inputs"])
        self.assertEqual({"AWS_ROLE_ARN": {"required": "false"}}, triggers["workflow_call"]["secrets"])
        self.assertEqual({"contents": "read", "id-token": "write", "packages": "read"}, self.templates["permissions"])

        publish = self.templates["jobs"]["publish"]
        publisher, checkout = publish["steps"][:2]
        self.assertEqual("${{ github.workflow_sha }}", publisher["with"]["ref"])
        self.assertEqual("${{ inputs.tag && format('refs/tags/{0}', inputs.tag) || github.event.release.tag_name && format('refs/tags/{0}', github.event.release.tag_name) || github.sha }}",
                         checkout["with"]["ref"])
        self.assertEqual("0", checkout["with"]["fetch-depth"])
        self.assertEqual("template-source", checkout["with"]["path"])
        resolve = step(publish, "Resolve template tag")
        self.assertEqual("${{ inputs.tag || github.event.release.tag_name }}", resolve["env"]["TAG"])
        self.assertIn("git -C template-source describe --tags --exact-match", resolve["run"])
        version = step(publish, "Publish templates")
        self.assertEqual("${{ steps.version.outputs.tag }}", version["env"]["VERSION"])
        self.assertEqual("${{ github.event_name == 'workflow_dispatch' && (inputs.tag != '' || github.ref_type == 'tag') }}",
                         version["env"]["VERSION_ONLY"])
        self.assertEqual("${{ github.workspace }}/template-source", version["env"]["TEMPLATE_ROOT"])
        self.assertEqual("scripts/publish-aws-templates.sh", version["run"])
        role = step(publish, "Skip when the OIDC role is not configured")
        credentials = step(publish, "Configure AWS credentials")
        login = step(publish, "Log in to GHCR")
        image = step(publish, "Verify versioned server image")
        self.assertIn("configured=false", role["run"])
        self.assertIn("configured=true", role["run"])
        self.assertEqual("steps.role.outputs.configured == 'true'", credentials["if"])
        self.assertEqual(credentials["if"], version["if"])
        self.assertEqual("${{ secrets.AWS_ROLE_ARN }}", credentials["with"]["role-to-assume"])
        self.assertEqual("steps.role.outputs.configured == 'true' && steps.version.outputs.tag != ''", login["if"])
        self.assertEqual(login["if"], image["if"])
        self.assertEqual("${{ github.token }}", login["with"]["password"])
        self.assertEqual("${{ steps.version.outputs.tag }}", image["env"]["VERSION"])
        self.assertEqual(IMAGE, image["env"]["IMAGE"])
        self.assertLess(publish["steps"].index(image), publish["steps"].index(version))

    def test_versioned_image_retries_and_fails_explicitly(self):
        bash = shutil.which("bash")
        if not bash:
            self.skipTest("bash is required to run the image check")
        verify = step(self.templates["jobs"]["publish"], "Verify versioned server image")
        with tempfile.TemporaryDirectory() as directory:
            calls = Path(directory) / "docker"
            sleeps = Path(directory) / "sleep"
            setup = """
docker() {
  printf '%s\\n' "$*" >> "$DOCKER_CALLS"
  if [[ "$MOCK_IMAGE" == "available" ]]; then return 0; fi
  if [[ "$MOCK_IMAGE" == "eventual" && "$(wc -l < "$DOCKER_CALLS")" -ge 3 ]]; then return 0; fi
  echo "manifest unknown" >&2
  return 1
}
sleep() { printf '%s\\n' "$*" >> "$SLEEPS"; }
"""
            for outcome, expected_code, expected_calls, expected_sleeps in (
                ("available", 0, 1, 0), ("eventual", 0, 3, 2), ("missing", 1, 31, 29),
            ):
                with self.subTest(outcome=outcome):
                    calls.write_text("", encoding="utf-8")
                    sleeps.write_text("", encoding="utf-8")
                    env = dict(os.environ, DOCKER_CALLS=str(calls), SLEEPS=str(sleeps),
                               MOCK_IMAGE=outcome, IMAGE=IMAGE, VERSION=TAG)
                    result = subprocess.run([bash, "-c", setup + verify["run"]], env=env,
                                            capture_output=True, text=True)
                    self.assertEqual(expected_code, result.returncode, result.stderr)
                    self.assertEqual(expected_calls, len(calls.read_text().splitlines()))
                    self.assertEqual(expected_sleeps, len(sleeps.read_text().splitlines()))
                    self.assertTrue(all(line == f"manifest inspect {IMAGE}:{TAG}" for line in calls.read_text().splitlines()))
                    if outcome == "missing":
                        self.assertIn("templates were not published", result.stderr)
                        self.assertIn("manifest unknown", result.stderr)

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


class PublisherTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.bin = Path(self.temp.name)
        self.log = self.bin / "calls"
        aws = self.bin / "aws"
        aws.write_text("""#!/usr/bin/env bash
set -euo pipefail
{
  printf 'CALL'
  printf ' <%s>' "$@"
  printf '\\n'
  if [[ "$3" == "-" ]]; then cat; fi
} >> "$AWS_TEST_LOG"
""", encoding="utf-8")
        aws.chmod(0o755)

    def run_publisher(self, version="", git_tag="", version_only="false", args=(), expected=0, template_root=""):
        bash = shutil.which("bash")
        if not bash:
            self.skipTest("bash is required to run the publisher")
        env = dict(os.environ, PATH=str(self.bin) + os.pathsep + os.environ["PATH"],
                   AWS_TEST_LOG=str(self.log), AWS_TEST_TAG=git_tag, VERSION=version,
                   VERSION_ONLY=version_only, TEMPLATE_ROOT=template_root,
                   AWS_REGION="us-west-2", BUCKET="test-bucket", PREFIX="aws")
        git = 'git() { if [[ -n "${AWS_TEST_TAG:-}" ]]; then printf "%s\\n" "$AWS_TEST_TAG"; else return 1; fi; }'
        result = subprocess.run([bash, "-c", f'{git}; export -f git; bash scripts/publish-aws-templates.sh "$@"',
                                 "_", *args],
                                cwd=ROOT, env=env,
                                capture_output=True, text=True)
        self.assertEqual(expected, result.returncode, result.stderr)
        if expected:
            return result.stderr
        return self.log.read_text(encoding="utf-8")

    def assert_latest(self, output):
        for target in ("ecs", "ec2"):
            self.assertIn(f"infra/aws/{target}/aorg-{target}.yaml", output)
            self.assertIn(f"s3://test-bucket/aws/{target}/latest/aorg-{target}.yaml", output)

    def test_explicit_release_tag_pins_both_templates(self):
        output = self.run_publisher(version=TAG)
        self.assert_latest(output)
        for target in ("ecs", "ec2"):
            self.assertIn(f"s3://test-bucket/aws/{target}/{TAG}/aorg-{target}.yaml", output)
        self.assertEqual(2, output.count(f"Default: {IMAGE}:{TAG}"))
        self.assertNotIn(f"Default: {IMAGE}:latest", output)
        self.assertEqual(4, output.count("CALL"))

    def test_push_to_main_publishes_only_latest_when_head_is_not_tagged(self):
        output = self.run_publisher()
        self.assert_latest(output)
        self.assertEqual(2, output.count("CALL"))
        self.assertNotIn(f"Default: {IMAGE}:", output)

    def test_manual_run_on_exact_tag_also_publishes_versioned_templates(self):
        output = self.run_publisher(git_tag=TAG)
        self.assert_latest(output)
        self.assertIn(f"s3://test-bucket/aws/ecs/{TAG}/aorg-ecs.yaml", output)
        self.assertIn(f"s3://test-bucket/aws/ec2/{TAG}/aorg-ec2.yaml", output)
        self.assertEqual(4, output.count("CALL"))

    def test_manual_backfill_publishes_only_versioned_templates(self):
        output = self.run_publisher(version=TAG, version_only="true")
        self.assertNotIn("/latest/", output)
        self.assertIn(f"s3://test-bucket/aws/ecs/{TAG}/aorg-ecs.yaml", output)
        self.assertIn(f"s3://test-bucket/aws/ec2/{TAG}/aorg-ec2.yaml", output)
        self.assertEqual(2, output.count(f"Default: {IMAGE}:{TAG}"))
        self.assertEqual(2, output.count("CALL"))

    def test_version_only_flag_requires_a_tag_before_any_upload(self):
        output = self.run_publisher(args=("--version-only",), expected=1)
        self.assertIn("VERSION is required with --version-only", output)
        self.assertFalse(self.log.exists())

    def test_invalid_version_cannot_overwrite_latest(self):
        output = self.run_publisher(version="bad/tag", expected=1)
        self.assertIn("VERSION must be a git tag name", output)
        self.assertFalse(self.log.exists())

    def test_backfill_uses_current_publisher_and_templates_from_historical_checkout(self):
        historical = self.bin / "historical"
        for target in ("ecs", "ec2"):
            template = Path("infra") / "aws" / target / f"aorg-{target}.yaml"
            destination = historical / template
            destination.parent.mkdir(parents=True)
            shutil.copyfile(ROOT / template, destination)
        old_publisher = historical / "scripts" / "publish-aws-templates.sh"
        old_publisher.parent.mkdir()
        old_publisher.write_text('echo "historical publisher must not run" >&2\nexit 99\n', encoding="utf-8")
        output = self.run_publisher(version=TAG, version_only="true", template_root=str(historical))
        self.assertNotIn("/latest/", output)
        self.assertNotIn("historical publisher must not run", output)
        for target in ("ecs", "ec2"):
            self.assertIn(f"s3://test-bucket/aws/{target}/{TAG}/aorg-{target}.yaml", output)
        self.assertEqual(2, output.count(f"Default: {IMAGE}:{TAG}"))


if __name__ == "__main__":
    unittest.main()
