#!/usr/bin/env bash
# Build the reference aorg-server and tool-sink images.
# The repo .dockerignore excludes infra/, so this stages a context instead of
# building from the repository root.
#
#   ./build.sh
#   PUSH=1 ./build.sh
#
# IMAGE_TAG (default v1), PLATFORM (default linux/amd64),
# SERVER_REPO (default aorg-server), SINK_REPO (default tool-sink).
# AWS_REGION and AWS_PROFILE are used only when PUSH=1.
# linux/amd64 matches the default Fargate CpuArchitecture X86_64.
# Set PLATFORM=linux/arm64 and CpuArchitecture=ARM64 together.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lib.sh
source "$SCRIPT_DIR/../lib.sh"
REPO_ROOT="$(cd "$SCRIPT_DIR/../../.." && pwd)"
IMAGE_TAG="${IMAGE_TAG:-v1}"
PLATFORM="${PLATFORM:-linux/amd64}"
SERVER_REPO="${SERVER_REPO:-aorg-server}"
SINK_REPO="${SINK_REPO:-tool-sink}"

CTX="$(mktemp -d)"
trap 'rm -rf "$CTX"' EXIT
mkdir -p "$CTX/src"
rsync -a --exclude 'bin/' --exclude 'obj/' --exclude '.venv/' --exclude '__pycache__/' \
  "$REPO_ROOT/src/" "$CTX/src/"
cp "$REPO_ROOT/infra/scale-test/order-mesh.aorg" "$CTX/order-mesh.aorg"
cp "$SCRIPT_DIR/aorg.aws.toml" "$CTX/aorg.aws.toml"
cp "$SCRIPT_DIR/Dockerfile" "$CTX/Dockerfile"

docker build --platform "$PLATFORM" -t "${SERVER_REPO}:${IMAGE_TAG}" "$CTX"
docker build --platform "$PLATFORM" -t "${SINK_REPO}:${IMAGE_TAG}" \
  "$REPO_ROOT/infra/scale-test/server/tool-sink"

if [[ "${PUSH:-0}" != "1" ]]; then
  echo "Built ${SERVER_REPO}:${IMAGE_TAG} and ${SINK_REPO}:${IMAGE_TAG} (${PLATFORM})."
  echo "Re-run with PUSH=1 to create the ECR repositories if needed and push."
  exit 0
fi

REGION="$(resolve_region)" || exit 1
ACCOUNT="$(aws_cli sts get-caller-identity --query Account --output text)"
REG="${ACCOUNT}.dkr.ecr.${REGION}.amazonaws.com"

for repo in "$SERVER_REPO" "$SINK_REPO"; do
  aws_cli ecr describe-repositories --repository-names "$repo" >/dev/null 2>&1 \
    || aws_cli ecr create-repository --repository-name "$repo" >/dev/null
  docker tag "${repo}:${IMAGE_TAG}" "${REG}/${repo}:${IMAGE_TAG}"
done
aws_cli ecr get-login-password | docker login --username AWS --password-stdin "$REG"
docker push "${REG}/${SERVER_REPO}:${IMAGE_TAG}"
docker push "${REG}/${SINK_REPO}:${IMAGE_TAG}"
echo "Pushed ${REG}/${SERVER_REPO}:${IMAGE_TAG} and ${REG}/${SINK_REPO}:${IMAGE_TAG}"
