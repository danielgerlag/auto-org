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
ADMIN_KEY_GENERATED=false
if [ -n "${ADMIN_API_KEY:-}" ]; then
  ADMIN_KEY="$ADMIN_API_KEY"
else
  ADMIN_KEY="$(openssl rand -hex 24)"
  ADMIN_KEY_GENERATED=true
fi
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

if [ "$ADMIN_KEY_GENERATED" = "true" ]; then
  echo
  echo "Generated admin API key (used for /ui login and admin APIs). This script does not save it;"
  echo "save it in a password manager or secret store now, or redeploy with ADMIN_API_KEY set:"
  echo "  ADMIN_API_KEY=$ADMIN_KEY"
fi
