#!/usr/bin/env bash
set -euo pipefail

RG="${AZURE_RESOURCE_GROUP:-auto-org-vm-rg}"
LOCATION="${AZURE_LOCATION:-westus}"
VM_NAME="${VM_NAME:-auto-org-vm}"
ALLOWED_CIDR="${ALLOWED_CIDR:-}"
if [ -z "$ALLOWED_CIDR" ]; then
  MY_IP="$(curl -fsS https://api.ipify.org)"
  ALLOWED_CIDR="${MY_IP}/32"
fi

SSH_PUB_KEY="${SSH_PUBLIC_KEY:-$(cat ~/.ssh/id_ed25519.pub 2>/dev/null || cat ~/.ssh/id_rsa.pub)}"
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
  --name "$VM_NAME" \
  --template-file "$SCRIPT_DIR/azuredeploy.json" \
  --parameters \
    vmName="$VM_NAME" \
    allowedCidr="$ALLOWED_CIDR" \
    sshPublicKey="$SSH_PUB_KEY" \
    adminApiKey="$ADMIN_KEY" \
    "$@" \
  --query properties.outputs -o table

if [ "$ADMIN_KEY_GENERATED" = "true" ]; then
  echo
  echo "Generated admin API key (used for /ui login and admin APIs). This script does not save it;"
  echo "save it in a password manager or secret store now, or redeploy with ADMIN_API_KEY set:"
  echo "  ADMIN_API_KEY=$ADMIN_KEY"
fi
