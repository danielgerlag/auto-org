#!/usr/bin/env bash
# Delete the aorg-server EKS stack created by deploy.sh.
set -euo pipefail
STACK="${STACK:-aorg-eks}"
kubectl delete namespace aorg --ignore-not-found --wait=true || true
aws cloudformation delete-stack --stack-name "$STACK"
aws cloudformation wait stack-delete-complete --stack-name "$STACK"
echo "Deleted $STACK."
