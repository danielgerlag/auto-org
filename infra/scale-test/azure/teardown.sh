#!/usr/bin/env bash
set -euo pipefail

STATE_FILE="infra/scale-test/azure/.azure-env.local"
if [[ -f "$STATE_FILE" ]]; then
  # shellcheck disable=SC1090
  source "$STATE_FILE"
fi
RG="${1:-${RG:-rg-autoorg-scale-wus3}}"

echo "Deleting Azure Resource Group '$RG'..."
az group delete -n "$RG" --yes --no-wait
rm -f "$STATE_FILE"
echo "Deletion initiated for '$RG' (runs asynchronously in Azure)."
