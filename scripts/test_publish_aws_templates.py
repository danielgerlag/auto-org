import os
from pathlib import Path
import shutil
import subprocess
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
        self.assertIn('gh release upload "$TAG"', publish["run"])
        self.assertLess(publish["run"].index("gh release create"), publish["run"].index("gh release upload"))
        self.assertEqual("publish-github-release", call["needs"])
        self.assertEqual(publish["if"], call["if"])
        self.assertEqual("./.github/workflows/publish-aws-templates.yml", call["uses"])
        self.assertEqual({"tag": "${{ needs.publish-github-release.outputs.tag }}"}, call["with"])
        self.assertEqual({"AWS_ROLE_ARN": "${{ secrets.AWS_ROLE_ARN }}"}, call["secrets"])
        self.assertEqual({"contents": "read", "id-token": "write"}, call["permissions"])

    def test_release_keeps_marketplace_failure_independent_from_template_publication(self):
        jobs = self.release["jobs"]
        release = jobs["publish-github-release"]
        marketplace = jobs["publish-agent-plugins"]
        upload = step(release, "Upload marketplace for publishing")
        download = step(marketplace, "Download marketplace")
        publish = step(marketplace, "Publish plugins to the marketplace branch")
        self.assertEqual("${{ github.event_name != 'workflow_dispatch' || !inputs.dry_run }}", upload["if"])
        self.assertEqual("true", upload["continue-on-error"])
        self.assertEqual("agent-marketplace-${{ steps.ver.outputs.tag }}", upload["with"]["name"])
        self.assertEqual("dist-agents/marketplace/", upload["with"]["path"])
        self.assertEqual("true", upload["with"]["include-hidden-files"])
        self.assertEqual("error", upload["with"]["if-no-files-found"])
        self.assertEqual("publish-github-release", marketplace["needs"])
        self.assertEqual(jobs["publish-aws-templates"]["if"], marketplace["if"])
        self.assertEqual("agent-marketplace-${{ needs.publish-github-release.outputs.tag }}", download["with"]["name"])
        self.assertEqual("dist-agents/marketplace", download["with"]["path"])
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
        self.assertEqual({"contents": "read", "id-token": "write"}, self.templates["permissions"])

        publish = self.templates["jobs"]["publish"]
        checkout = publish["steps"][0]
        self.assertEqual("${{ inputs.tag || github.event.release.tag_name || github.sha }}", checkout["with"]["ref"])
        self.assertEqual("0", checkout["with"]["fetch-depth"])
        version = step(publish, "Publish templates")
        self.assertEqual("${{ inputs.tag || github.event.release.tag_name }}", version["env"]["VERSION"])
        self.assertEqual("scripts/publish-aws-templates.sh", version["run"])
        role = step(publish, "Skip when the OIDC role is not configured")
        credentials = step(publish, "Configure AWS credentials")
        self.assertIn("configured=false", role["run"])
        self.assertIn("configured=true", role["run"])
        self.assertEqual("steps.role.outputs.configured == 'true'", credentials["if"])
        self.assertEqual(credentials["if"], version["if"])
        self.assertEqual("${{ secrets.AWS_ROLE_ARN }}", credentials["with"]["role-to-assume"])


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

    def run_publisher(self, version="", git_tag=""):
        bash = shutil.which("bash")
        if not bash:
            self.skipTest("bash is required to run the publisher")
        env = dict(os.environ, PATH=str(self.bin) + os.pathsep + os.environ["PATH"],
                   AWS_TEST_LOG=str(self.log), AWS_TEST_TAG=git_tag, VERSION=version,
                   AWS_REGION="us-west-2", BUCKET="test-bucket", PREFIX="aws")
        git = 'git() { if [[ -n "${AWS_TEST_TAG:-}" ]]; then printf "%s\\n" "$AWS_TEST_TAG"; else return 1; fi; }'
        result = subprocess.run([bash, "-c", f'{git}; export -f git; bash scripts/publish-aws-templates.sh'],
                                cwd=ROOT, env=env,
                                capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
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


if __name__ == "__main__":
    unittest.main()
