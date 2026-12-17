#!/usr/bin/env bash
# Create a small EKS cluster and run aorg-server on it with two rendezvous replicas.
# Creates billable resources: the EKS control plane is billed hourly. Delete with ./teardown.sh.
#
#   IMAGE_URI=<account>.dkr.ecr.<region>.amazonaws.com/aorg-server:<tag> ORG=path/to/org.aorg ./deploy.sh
#
# STACK (default aorg-eks), PROJECT_TAG, NODE_TYPE, NODE_ARCH (x86_64 or arm64 for Graviton NODE_TYPE), NODE_COUNT. AWS_REGION / AWS_PROFILE as for the AWS CLI.
set -euo pipefail
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
STACK="${STACK:-aorg-eks}"
PROJECT_TAG="${PROJECT_TAG:-auto-org}"
: "${IMAGE_URI:?Set IMAGE_URI to an aorg-server image}"
: "${ORG:?Set ORG to a .aorg file}"

aws cloudformation deploy --stack-name "$STACK" --template-file "$DIR/cluster.yaml" \
  --capabilities CAPABILITY_IAM --tags "project=$PROJECT_TAG" \
  --parameter-overrides "ProjectTag=$PROJECT_TAG" "NodeInstanceType=${NODE_TYPE:-t3.medium}" "NodeArchitecture=${NODE_ARCH:-x86_64}" "NodeCount=${NODE_COUNT:-2}"
aws eks update-kubeconfig --name "$STACK"

kubectl apply -f - <<<"$(sed -n '1,/^---$/p' "$DIR/aorg.yaml" | sed '$d')"
if ! kubectl -n aorg get secret aorg-db >/dev/null 2>&1; then
  kubectl -n aorg create secret generic aorg-db \
    --from-literal=password="$(openssl rand -hex 24)" \
    --from-literal=cluster-secret="$(openssl rand -hex 32)" \
    --from-literal=admin-api-key="$(openssl rand -hex 32)"
fi
secret() { kubectl -n aorg get secret aorg-db -o "jsonpath={.data.$1}" | base64 -d; }
bindings="$(mktemp)"
trap 'rm -f "$bindings"' EXIT
cat > "$bindings" <<EOF
[actors]
backend = "postgres"
connection_string = "Host=postgres;Port=5432;Database=aorg;Username=aorg;Password=$(secret password)"

[server]
admin_api_key = "$(secret admin-api-key)"
role_task_mode = "deferred"
EOF
kubectl -n aorg create secret generic aorg-config --from-file=aorg.toml="$bindings" --from-file=org.aorg="$ORG" \
  --dry-run=client -o yaml | kubectl apply -f -
sed "s|IMAGE_URI|$IMAGE_URI|" "$DIR/aorg.yaml" | kubectl apply -f -
kubectl -n aorg rollout restart deployment/aorg-server
kubectl -n aorg rollout status deployment/postgres --timeout=300s
kubectl -n aorg rollout status deployment/aorg-server --timeout=600s
echo "Port-forward: kubectl -n aorg port-forward svc/aorg-server 8080:8080 8081:8081"
echo "Admin key:    kubectl -n aorg get secret aorg-db -o jsonpath={.data.admin-api-key} | base64 -d"
