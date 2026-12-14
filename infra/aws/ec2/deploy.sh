#!/usr/bin/env bash
# One EC2 instance running aorg-server, Postgres 16, and the tool sink.
# Creates billable resources. No SSH key; use SSM.
#
#   ./deploy.sh
#   ALLOWED_CIDR=203.0.113.4/32 ./deploy.sh
#
# When ALLOWED_CIDR is unset, the security group uses the address from
# checkip.amazonaws.com. A rotating egress address will not match that rule.
# STACK (default aorg-ec2), IMAGE_TAG, SERVER_REPO, SINK_REPO, PROJECT_TAG.
# Push the images first: PUSH=1 infra/aws/ecs/build.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lib.sh
source "$SCRIPT_DIR/../lib.sh"

STACK="${STACK:-aorg-ec2}"
IMAGE_TAG="${IMAGE_TAG:-v1}"
SERVER_REPO="${SERVER_REPO:-aorg-server}"
SINK_REPO="${SINK_REPO:-tool-sink}"
PROJECT_TAG="${PROJECT_TAG:-auto-org}"

REGION="$(resolve_region)" || exit 1
ACCOUNT="$(aws_cli sts get-caller-identity --query Account --output text)"
REG="${ACCOUNT}.dkr.ecr.${REGION}.amazonaws.com"

if ! parameter_override ImageUri "$@" >/dev/null; then
  require_ecr_image "$SERVER_REPO" "$IMAGE_TAG"
fi
if ! parameter_override ToolSinkImageUri "$@" >/dev/null; then
  require_ecr_image "$SINK_REPO" "$IMAGE_TAG"
fi

if [[ -z "${ALLOWED_CIDR:-}" ]]; then
  MYIP="$(curl -fsS https://checkip.amazonaws.com | tr -d '\n')"
  ALLOWED_CIDR="${MYIP}/32"
  echo "AllowedCidr=${ALLOWED_CIDR} from checkip.amazonaws.com."
  echo "If this address rotates, set ALLOWED_CIDR or use SSM port forwarding. The security group will not follow a new address."
fi

aws_cli cloudformation deploy \
  --stack-name "$STACK" \
  --template-file "$SCRIPT_DIR/aorg-ec2.yaml" \
  --capabilities CAPABILITY_IAM \
  --tags "project=${PROJECT_TAG}" \
  --no-fail-on-empty-changeset \
  --parameter-overrides \
    "AllowedCidr=${ALLOWED_CIDR}" \
    "ImageUri=${REG}/${SERVER_REPO}:${IMAGE_TAG}" \
    "ToolSinkImageUri=${REG}/${SINK_REPO}:${IMAGE_TAG}" \
    "OrgSource=image" \
    "ProjectTag=${PROJECT_TAG}" \
    "$@"

aws_cli cloudformation describe-stacks \
  --stack-name "$STACK" \
  --query 'Stacks[0].Outputs' \
  --output table
echo "CloudFormation finishes before user data does. On the instance, AORG_QUICKSTART_READY means local /healthz returned 200."
