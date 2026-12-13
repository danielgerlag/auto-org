#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ENV_FILE="$SCRIPT_DIR/.aca-env.json"

if [[ -f "$ENV_FILE" ]]; then
  RG=$(python3 -c "import json; print(json.load(open('$ENV_FILE'))['resourceGroup'])")
else
  RG="${ACA_RG:-rg-autoorg-aca-wus3}"
fi

echo "==> Deleting Azure Resource Group $RG (async)..."
az group delete -n "$RG" --yes --no-wait
rm -f "$ENV_FILE"
echo "==> Teardown initiated for $RG."
