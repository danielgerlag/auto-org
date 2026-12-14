#!/usr/bin/env bash
# Delete the ECS stack, including RDS (no final snapshot) and the log group.
# ECR repositories are not in the stack and stay. After the stack is gone,
# force-delete the generated secrets so the same stack name can be created again.
# Secrets Manager otherwise keeps deleted secrets for 7 days.
#
# STACK (default aorg-ecs). AWS_REGION and AWS_PROFILE fall through to the CLI.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../lib.sh
source "$SCRIPT_DIR/../lib.sh"

STACK="${STACK:-aorg-ecs}"
aws_cli cloudformation delete-stack --stack-name "$STACK"
aws_cli cloudformation wait stack-delete-complete --stack-name "$STACK"
for name in "${STACK}/db" "${STACK}/admin-api-key" "${STACK}/cluster-secret" "${STACK}/azure-client-secret" "${STACK}/orleans-conn" "${STACK}/redis-auth"; do
  aws_cli secretsmanager delete-secret \
    --secret-id "$name" \
    --force-delete-without-recovery >/dev/null 2>&1 || true
done
echo "Stack ${STACK} deleted. ECR repositories were not part of the stack and were left in place."
echo "INACTIVE ECS task definitions can remain listed after the stack is gone."
