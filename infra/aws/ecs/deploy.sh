#!/usr/bin/env bash
# Deploy aorg-server on ECS Fargate, an internet-facing ALB, and RDS PostgreSQL 16.
# Creates billable resources. A NAT Gateway is created only with PrivateTasksWithNat=true.
# That path was not exercised.
#
#   ./deploy.sh
#   ./deploy.sh DesiredCount=2 AlbIdleTimeout=3600
#
# STACK (default aorg-ecs), IMAGE_TAG (default v1), SERVER_REPO, SINK_REPO,
# PROJECT_TAG (default auto-org). AWS_REGION and AWS_PROFILE fall through to the CLI.
# Push the images first: PUSH=1 ./build.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lib.sh
source "$SCRIPT_DIR/../lib.sh"

STACK="${STACK:-aorg-ecs}"
IMAGE_TAG="${IMAGE_TAG:-v1}"
SERVER_REPO="${SERVER_REPO:-aorg-server}"
SINK_REPO="${SINK_REPO:-tool-sink}"
PROJECT_TAG="${PROJECT_TAG:-auto-org}"

REGION="$(resolve_region)" || exit 1
ACCOUNT="$(aws_cli sts get-caller-identity --query Account --output text)"
REG="${ACCOUNT}.dkr.ecr.${REGION}.amazonaws.com"

SINK_OVERRIDE="__unset__"
for arg in "$@"; do
  if [[ "$arg" == ToolSinkImageUri=* ]]; then
    SINK_OVERRIDE="${arg#ToolSinkImageUri=}"
  fi
done
require_ecr_image "$SERVER_REPO" "$IMAGE_TAG"
if [[ "$SINK_OVERRIDE" == "__unset__" ]]; then
  require_ecr_image "$SINK_REPO" "$IMAGE_TAG"
fi

aws_cli cloudformation deploy \
  --stack-name "$STACK" \
  --template-file "$SCRIPT_DIR/aorg-ecs.yaml" \
  --capabilities CAPABILITY_IAM \
  --tags "project=${PROJECT_TAG}" \
  --no-fail-on-empty-changeset \
  --parameter-overrides \
    "ImageUri=${REG}/${SERVER_REPO}:${IMAGE_TAG}" \
    "ToolSinkImageUri=${REG}/${SINK_REPO}:${IMAGE_TAG}" \
    "ProjectTag=${PROJECT_TAG}" \
    "$@"

aws_cli cloudformation describe-stacks \
  --stack-name "$STACK" \
  --query 'Stacks[0].Outputs' \
  --output table
