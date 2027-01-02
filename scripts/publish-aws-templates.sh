#!/usr/bin/env bash
# Upload the ECS and EC2 CloudFormation templates to the public template bucket.
#
#   AWS_REGION=us-west-2 scripts/publish-aws-templates.sh
#   BUCKET=auto-org-templates PREFIX=aws VERSION=v0.1.0 scripts/publish-aws-templates.sh
#   VERSION=v0.1.0 scripts/publish-aws-templates.sh --version-only
#
# Writes:
#   s3://$BUCKET/$PREFIX/ecs/latest/aorg-ecs.yaml
#   s3://$BUCKET/$PREFIX/ec2/latest/aorg-ec2.yaml
# and, when VERSION is set or HEAD is an exact git tag, the same keys under that version.
# --version-only (or VERSION_ONLY=true) skips latest and requires a version.
# Versioned templates pin the ImageUri default to $IMAGE:$VERSION, the tag that
# .github/workflows/publish-aorg-server-image.yml pushes for a v* git tag, so
# VERSION must be that git tag name (for example v0.1.0).
# The bucket must allow public s3:GetObject on these keys. This script does not publish container images.
set -euo pipefail

BUCKET="${BUCKET:-auto-org-templates}"
PREFIX="${PREFIX:-aws}"
IMAGE="${IMAGE:-ghcr.io/danielgerlag/aorg-server}"
REGION="${AWS_REGION:-${AWS_DEFAULT_REGION:-us-west-2}}"
VERSION_ONLY="${VERSION_ONLY:-false}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TEMPLATE_ROOT="${TEMPLATE_ROOT:-$ROOT}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --bucket) BUCKET="$2"; shift 2 ;;
    --prefix) PREFIX="$2"; shift 2 ;;
    --region) REGION="$2"; shift 2 ;;
    --version) VERSION="$2"; shift 2 ;;
    --version-only) VERSION_ONLY=true; shift ;;
    *) echo "Unknown argument: $1" >&2; exit 1 ;;
  esac
done

PREFIX="${PREFIX#/}"
PREFIX="${PREFIX%/}"

if [[ -z "${VERSION:-}" ]]; then
  VERSION="$(git -C "$TEMPLATE_ROOT" describe --tags --exact-match 2>/dev/null || true)"
fi

if [[ "$VERSION_ONLY" != "true" && "$VERSION_ONLY" != "false" ]]; then
  echo "VERSION_ONLY must be true or false, got '$VERSION_ONLY'." >&2
  exit 1
fi
if [[ -n "$VERSION" && ! "$VERSION" =~ ^[A-Za-z0-9_.-]+$ ]]; then
  echo "VERSION must be a git tag name such as v0.1.0, got '$VERSION'." >&2
  exit 1
fi
if [[ "$VERSION_ONLY" == "true" && -z "$VERSION" ]]; then
  echo "VERSION is required with --version-only." >&2
  exit 1
fi

upload() {
  local src="$1"
  local key="$2"
  echo "s3://${BUCKET}/${key}"
  aws s3 cp "$src" "s3://${BUCKET}/${key}" \
    --region "$REGION" \
    --content-type "text/yaml" \
    --cache-control "public, max-age=300"
}

if [[ "$VERSION_ONLY" == "false" ]]; then
  upload "$TEMPLATE_ROOT/infra/aws/ecs/aorg-ecs.yaml" "${PREFIX}/ecs/latest/aorg-ecs.yaml"
  upload "$TEMPLATE_ROOT/infra/aws/ec2/aorg-ec2.yaml" "${PREFIX}/ec2/latest/aorg-ec2.yaml"
fi

upload_versioned() {
  local src="$1"
  local key="$2"
  local from="Default: ${IMAGE}:latest"
  local to="Default: ${IMAGE}:${VERSION}"
  if ! grep -qF "$from" "$src"; then
    echo "$src has no '$from' line to pin to ${VERSION}." >&2
    exit 1
  fi
  echo "s3://${BUCKET}/${key} (ImageUri ${IMAGE}:${VERSION})"
  sed "s|${from}\$|${to}|" "$src" | aws s3 cp - "s3://${BUCKET}/${key}" \
    --region "$REGION" \
    --content-type "text/yaml" \
    --cache-control "public, max-age=300"
}

if [[ -n "${VERSION:-}" ]]; then
  upload_versioned "$TEMPLATE_ROOT/infra/aws/ecs/aorg-ecs.yaml" "${PREFIX}/ecs/${VERSION}/aorg-ecs.yaml"
  upload_versioned "$TEMPLATE_ROOT/infra/aws/ec2/aorg-ec2.yaml" "${PREFIX}/ec2/${VERSION}/aorg-ec2.yaml"
fi
