#!/usr/bin/env bash
set -euo pipefail
python3 "$(dirname "$0")/server_plugin_catalog.py" "${1:?expected version}"
