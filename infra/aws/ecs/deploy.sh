#!/usr/bin/env bash
# Deploy aorg-server on ECS Fargate, an internet-facing ALB, and RDS PostgreSQL 16.
# Creates billable resources. A NAT Gateway is created only with PrivateTasksWithNat=true.
# That path was not exercised.
#
#   ALLOWED_CIDR=203.0.113.4/32 ./deploy.sh DesiredCount=2 AlbIdleTimeout=3600
#
# ALLOWED_CIDR is required unless an AllowedCidr= override is passed.
# The ALB has no 0.0.0.0/0 default: unsigned POST /v1/ingress is accepted, and
# admin_api_key does not cover it. The 2026-12-13 run passed 0.0.0.0/0.
# STACK, IMAGE_TAG, SERVER_REPO, SINK_REPO, PROJECT_TAG.
# AWS_REGION, then AWS_DEFAULT_REGION, then the CLI config.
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

EXTRA=()
if ! parameter_override ImageUri "$@" >/dev/null; then
  require_ecr_image "$SERVER_REPO" "$IMAGE_TAG"
fi
if ! parameter_override ToolSinkImageUri "$@" >/dev/null; then
  require_ecr_image "$SINK_REPO" "$IMAGE_TAG"
fi
if ! parameter_override AllowedCidr "$@" >/dev/null; then
  if [[ -z "${ALLOWED_CIDR:-}" ]]; then
    echo "Set ALLOWED_CIDR to the client IPv4 CIDR that may reach the ALB (example: 203.0.113.4/32)." >&2
    echo "There is no 0.0.0.0/0 default. Unsigned POST /v1/ingress is accepted; admin_api_key does not cover it." >&2
    exit 1
  fi
  EXTRA+=("AllowedCidr=${ALLOWED_CIDR}")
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
    "OrgSource=image" \
    "ProjectTag=${PROJECT_TAG}" \
    "${EXTRA[@]}" \
    "$@"

aws_cli cloudformation describe-stacks \
  --stack-name "$STACK" \
  --query 'Stacks[0].Outputs' \
  --output table
