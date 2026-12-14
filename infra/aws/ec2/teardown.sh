#!/usr/bin/env bash
# Delete the EC2 quick-start stack, including the instance and its root volume.
# ECR repositories are not in the stack and stay.
#
# STACK (default aorg-ec2). AWS_REGION and AWS_PROFILE fall through to the CLI.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lib.sh
source "$SCRIPT_DIR/../lib.sh"

STACK="${STACK:-aorg-ec2}"
aws_cli cloudformation delete-stack --stack-name "$STACK"
aws_cli cloudformation wait stack-delete-complete --stack-name "$STACK"
aws_cli secretsmanager delete-secret \
  --secret-id "${STACK}/azure-client-secret" \
  --force-delete-without-recovery >/dev/null 2>&1 || true
echo "Stack ${STACK} deleted. ECR repositories were not part of the stack and were left in place."
