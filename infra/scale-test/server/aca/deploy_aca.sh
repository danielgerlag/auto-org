#!/usr/bin/env bash
set -euo pipefail

# Provisions a self-contained Azure Container Apps (ACA) + Azure Postgres 16 Flexible Server
# environment in westus3 for live horizontal scale testing of `aorg-server` (Appliance + API modes).
# Run `./teardown_aca.sh` when finished so zero Azure resources linger.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../../../.." && pwd)"
ENV_FILE="$SCRIPT_DIR/.aca-env.json"

RG="${ACA_RG:-rg-autoorg-aca-wus3}"
LOC="${ACA_LOCATION:-westus3}"
SUFFIX="${ACA_SUFFIX:-$(date +%m%d%H%M)}"
ACR_NAME="${ACA_ACR:-aorgaca${SUFFIX}}"
PG_NAME="${ACA_PG:-pg-aorg-aca-${SUFFIX}}"
VNET_NAME="vnet-aorg-aca-${SUFFIX}"
ENV_NAME="cae-aorg-aca-${SUFFIX}"
PG_USER="aorgadmin"
PG_PASS="AorgScale!$(openssl rand -hex 6)"
ADMIN_KEY="aca-scale-admin-$(openssl rand -hex 8)"

echo "==> 1. Ensuring Resource Group $RG in $LOC..."
az group create -n "$RG" -l "$LOC" -o none

echo "==> 2. Provisioning VNet + delegated /23 ACA Env, ACR image builds, and Azure Postgres 16 in parallel..."
(
  az network vnet create -g "$RG" -n "$VNET_NAME" -l "$LOC" --address-prefix 10.20.0.0/16 -o none
  az network vnet subnet create -g "$RG" --vnet-name "$VNET_NAME" -n snet-aca \
    --address-prefixes 10.20.0.0/23 --delegations Microsoft.App/environments -o none
  SUBNET_ID=$(az network vnet subnet show -g "$RG" --vnet-name "$VNET_NAME" -n snet-aca --query id -o tsv)
  echo "  [ok] Delegated /23 subnet ready; creating VNet-injected ACA Environment ($ENV_NAME)..."
  az containerapp env create -g "$RG" -n "$ENV_NAME" -l "$LOC" \
    --infrastructure-subnet-resource-id "$SUBNET_ID" \
    --logs-destination none -o none
  echo "  [ok] ACA Environment $ENV_NAME ready"
) &
PID_ENV=$!

(
  if ! az acr show -g "$RG" -n "$ACR_NAME" -o none 2>/dev/null; then
    az acr create -g "$RG" -n "$ACR_NAME" --sku Basic --admin-enabled true -o none
  fi
  echo "  [ok] ACR $ACR_NAME ready; staging minimal build context and building linux/amd64 images..."
  CTX=$(mktemp -d)
  trap 'rm -rf "$CTX"' EXIT
  rsync -a --exclude 'bin/' --exclude 'obj/' --exclude '.venv/' --exclude '__pycache__/' "$REPO_ROOT/src/" "$CTX/src/"
  cp "$REPO_ROOT/infra/scale-test/order-mesh.aorg" "$CTX/order-mesh.aorg"
  cp "$REPO_ROOT/infra/scale-test/server/aorg.aca.toml" "$CTX/aorg.aca.toml"
  cp "$REPO_ROOT/infra/scale-test/server/Dockerfile.acr" "$CTX/Dockerfile"

  az acr build -r "$ACR_NAME" -t "aorg-server:aca" -f "$CTX/Dockerfile" "$CTX" --no-logs -o none &
  P1=$!
  az acr build -r "$ACR_NAME" -t "tool-sink:aca" -f "$REPO_ROOT/infra/scale-test/server/tool-sink/Dockerfile" "$REPO_ROOT/infra/scale-test/server/tool-sink" --no-logs -o none &
  P2=$!
  wait $P1
  echo "  [ok] Image aorg-server:aca built"
  wait $P2
  echo "  [ok] Image tool-sink:aca built"
) &
PID_ACR=$!

(
  if az postgres flexible-server show -g "$RG" -n "$PG_NAME" -o none 2>/dev/null; then
    echo "  [ok] Reusing Postgres $PG_NAME (refreshing admin password)..."
    az postgres flexible-server update -g "$RG" -n "$PG_NAME" --admin-password "$PG_PASS" -o none
  else
    az postgres flexible-server create \
      -g "$RG" -n "$PG_NAME" -l "$LOC" \
      --tier GeneralPurpose --sku-name Standard_D2s_v3 --version 16 \
      --storage-size 32 --admin-user "$PG_USER" --admin-password "$PG_PASS" \
      --public-access 0.0.0.0 --yes -o none
  fi
  echo "  [ok] Postgres $PG_NAME ready; ensuring aorg_appliance and aorg_api databases..."
  az postgres flexible-server db create -g "$RG" -s "$PG_NAME" -d aorg_appliance -o none 2>/dev/null || \
    az postgres flexible-server db create -g "$RG" -s "$PG_NAME" -n aorg_appliance -o none
  az postgres flexible-server db create -g "$RG" -s "$PG_NAME" -d aorg_api -o none 2>/dev/null || \
    az postgres flexible-server db create -g "$RG" -s "$PG_NAME" -n aorg_api -o none
) &
PID_PG=$!

wait $PID_ACR
wait $PID_PG
wait $PID_ENV

ACR_SERVER="${ACR_NAME}.azurecr.io"
ACR_USER=$(az acr credential show -n "$ACR_NAME" --query username -o tsv)
ACR_PASS=$(az acr credential show -n "$ACR_NAME" --query "passwords[0].value" -o tsv)
PG_HOST="${PG_NAME}.postgres.database.azure.com"
PG_CONN_APP="Host=${PG_HOST};Port=5432;Database=aorg_appliance;Username=${PG_USER};Password=${PG_PASS};SSL Mode=Require;Trust Server Certificate=true"
PG_CONN_API="Host=${PG_HOST};Port=5432;Database=aorg_api;Username=${PG_USER};Password=${PG_PASS};SSL Mode=Require;Trust Server Certificate=true"

echo "==> 4. Deploying tool-sink Container App (1 replica)..."
az containerapp create \
  -g "$RG" -n tool-sink --environment "$ENV_NAME" \
  --image "${ACR_SERVER}/tool-sink:aca" \
  --registry-server "$ACR_SERVER" --registry-username "$ACR_USER" --registry-password "$ACR_PASS" \
  --ingress external --target-port 9000 \
  --cpu 0.5 --memory 1.0Gi --min-replicas 1 --max-replicas 1 -o none

SINK_FQDN=$(az containerapp show -g "$RG" -n tool-sink --query properties.configuration.ingress.fqdn -o tsv)
SINK_URL="https://${SINK_FQDN}"
echo "  [ok] tool-sink URL: $SINK_URL"

echo "==> 5. Deploying aorg-appliance (3 replicas) and aorg-api (2 replicas) in parallel..."
az containerapp create \
  -g "$RG" -n aorg-appliance --environment "$ENV_NAME" \
  --image "${ACR_SERVER}/aorg-server:aca" \
  --registry-server "$ACR_SERVER" --registry-username "$ACR_USER" --registry-password "$ACR_PASS" \
  --ingress external --target-port 8080 \
  --cpu 0.5 --memory 1.0Gi --min-replicas 3 --max-replicas 3 \
  --secrets "pg-conn=${PG_CONN_APP}" "admin-key=${ADMIN_KEY}" \
  --env-vars "AORG_HOST=0.0.0.0" "AORG_MODE=appliance" "AORG_SPEC=/app/order-mesh.aorg" "AORG_BINDINGS=/app/aorg.aca.toml" "AORG_CLUSTER=none" "AORG_PORT=8080" "AORG_ROLE_TASKS=deferred" "POSTGRES_CONN=secretref:pg-conn" "ADMIN_API_KEY=secretref:admin-key" "TOOL_SINK_URL=${SINK_URL}" -o none &
PID_APP1=$!

az containerapp create \
  -g "$RG" -n aorg-api --environment "$ENV_NAME" \
  --image "${ACR_SERVER}/aorg-server:aca" \
  --registry-server "$ACR_SERVER" --registry-username "$ACR_USER" --registry-password "$ACR_PASS" \
  --ingress external --target-port 8080 \
  --cpu 0.5 --memory 1.0Gi --min-replicas 2 --max-replicas 2 \
  --secrets "pg-conn=${PG_CONN_API}" "admin-key=${ADMIN_KEY}" \
  --env-vars "AORG_HOST=0.0.0.0" "AORG_MODE=api" "AORG_BINDINGS=/app/aorg.aca.toml" "AORG_CLUSTER=none" "AORG_PORT=8080" "AORG_ROLE_TASKS=deferred" "POSTGRES_CONN=secretref:pg-conn" "AORG_REGISTRY_POSTGRES=secretref:pg-conn" "ADMIN_API_KEY=secretref:admin-key" "TOOL_SINK_URL=${SINK_URL}" -o none &
PID_APP2=$!

wait $PID_APP1
wait $PID_APP2

APP_FQDN=$(az containerapp show -g "$RG" -n aorg-appliance --query properties.configuration.ingress.fqdn -o tsv)
API_FQDN=$(az containerapp show -g "$RG" -n aorg-api --query properties.configuration.ingress.fqdn -o tsv)

cat > "$ENV_FILE" <<EOF
{
  "resourceGroup": "${RG}",
  "location": "${LOC}",
  "acrName": "${ACR_NAME}",
  "postgresServer": "${PG_NAME}",
  "environment": "${ENV_NAME}",
  "adminApiKey": "${ADMIN_KEY}",
  "toolSinkUrl": "${SINK_URL}",
  "applianceUrl": "https://${APP_FQDN}",
  "apiUrl": "https://${API_FQDN}"
}
EOF

echo "==> ACA environment deployed! Metadata saved to $ENV_FILE"
cat "$ENV_FILE"
