#!/usr/bin/env bash
set -euo pipefail

RG="${AZURE_RESOURCE_GROUP:-auto-org-rg}"
LOCATION="${AZURE_LOCATION:-westus}"
APP_NAME="${APP_NAME:-auto-org}"
ALLOWED_CIDR="${ALLOWED_CIDR:-}"
if [ -z "$ALLOWED_CIDR" ]; then
  MY_IP="$(curl -fsS https://api.ipify.org)"
  ALLOWED_CIDR="${MY_IP}/32"
fi

PG_PASS="${POSTGRES_ADMIN_PASSWORD:-$(openssl rand -hex 16)}"
ADMIN_KEY="${ADMIN_API_KEY:-$(openssl rand -hex 24)}"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"

az group create --name "$RG" --location "$LOCATION" --output none
az deployment group create \
  --resource-group "$RG" \
  --name "$APP_NAME" \
  --template-file "$SCRIPT_DIR/azuredeploy.json" \
  --parameters \
    appName="$APP_NAME" \
    allowedCidr="$ALLOWED_CIDR" \
    postgresAdminPassword="$PG_PASS" \
    adminApiKey="$ADMIN_KEY" \
    "$@" \
  --query properties.outputs -o table

echo "Admin API key generated for this deployment (store securely; used for /ui login and admin APIs)."
