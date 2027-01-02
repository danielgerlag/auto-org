#!/usr/bin/env bash
set -euo pipefail

version=${1:?expected version}
registry=${AORG_PLUGIN_REGISTRY:-ghcr.io/danielgerlag/auto-org/plugins}
providers=$(python3 "$(dirname "$0")/server_plugin_catalog.py" list)
cd "${2:-dist-release}"
for provider in $providers; do
  zip="aorg-plugin-$provider-$version.zip"
  oras push "$registry/$provider:$version" \
    --artifact-type application/vnd.autoorg.plugin.v1 \
    --annotation "org.opencontainers.image.source=https://github.com/${GITHUB_REPOSITORY:-danielgerlag/auto-org}" \
    "$zip:application/vnd.autoorg.plugin.v1+zip"
done
