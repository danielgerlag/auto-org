#!/usr/bin/env bash
# Shared setup script for AutoOrg Dev Containers & GitHub Codespaces.
# Builds the aorg CLI & server, links them onto PATH, preinstalls the local
# VS Code `.aorg` extension, and optionally builds a demo project or Python venv.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

WITH_PYTHON=0
EXTRA_PROJECTS=()
for arg in "$@"; do
  if [ "$arg" = "--with-python" ]; then
    WITH_PYTHON=1
  else
    EXTRA_PROJECTS+=("$arg")
  fi
done

echo "[devcontainer] Building aorg CLI & aorg-server..."
dotnet build src/core/AutoOrg.Cli/AutoOrg.Cli.csproj --nologo -v:q
dotnet build src/maf/AutoOrg.Server/AutoOrg.Server.csproj --nologo -v:q

for proj in "${EXTRA_PROJECTS[@]}"; do
  echo "[devcontainer] Prebuilding $proj..."
  dotnet build "$proj" --nologo -v:q
done

mkdir -p "$HOME/.local/bin"
ln -sfn "$REPO_ROOT/src/core/AutoOrg.Cli/bin/Debug/net10.0/aorg" "$HOME/.local/bin/aorg"
ln -sfn "$REPO_ROOT/src/maf/AutoOrg.Server/bin/Debug/net10.0/aorg-server" "$HOME/.local/bin/aorg-server"

# Preinstall the local zero-dependency VS Code extension (Desktop Remote & Codespaces Web)
EXT_VER="$(node -e "console.log(require('$REPO_ROOT/editors/vscode-aorg/package.json').version)" 2>/dev/null || echo "1.3.0")"
for ext_root in "$HOME/.vscode-server/extensions" "$HOME/.vscode-remote/extensions" "$HOME/.vscode/extensions"; do
  mkdir -p "$ext_root"
  ln -sfn "$REPO_ROOT/editors/vscode-aorg" "$ext_root/auto-org.aorg-$EXT_VER"
done
echo "[devcontainer] Preinstalled auto-org.aorg-$EXT_VER VS Code extension."

if [ "$WITH_PYTHON" -eq 1 ] && command -v python3 >/dev/null 2>&1; then
  if [ ! -d "$REPO_ROOT/src/langgraph/.venv" ]; then
    echo "[devcontainer] Setting up Python LangGraph venv..."
    python3 -m venv "$REPO_ROOT/src/langgraph/.venv"
  fi
  "$REPO_ROOT/src/langgraph/.venv/bin/pip" install --quiet -e "$REPO_ROOT/src/python/autoorg-core" -e "$REPO_ROOT/src/langgraph[dev]"
fi

echo "[devcontainer] Setup complete."
