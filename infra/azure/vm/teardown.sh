#!/usr/bin/env bash
set -euo pipefail

RG="${AZURE_RESOURCE_GROUP:-auto-org-vm-rg}"
az group delete --name "$RG" --yes --no-wait
echo "Delete initiated for resource group '$RG'."
