#!/usr/bin/env bash
# Commit the plugin tree built by build_agent_packages.py to the marketplace branch.
set -euo pipefail

if [ "$#" -ne 3 ]; then
  echo "Usage: $0 <tree> <remote> <release tag>" >&2
  exit 1
fi

TREE="$1"
REMOTE="$2"
TAG="$3"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BRANCH="$(python3 -c 'import json, sys; print(json.load(open(sys.argv[1]))["marketplace"]["branch"])' \
  "$ROOT/packaging/agents/manifest.json")"

cd "$TREE"
git init --quiet --initial-branch "$BRANCH"
git config user.name "github-actions[bot]"
git config user.email "41898282+github-actions[bot]@users.noreply.github.com"
# The branch does not exist before the first release. If the fetch fails for another reason, the
# push below is rejected rather than replacing history.
if git fetch --quiet --depth 1 "$REMOTE" "$BRANCH"; then
  git reset --quiet --soft FETCH_HEAD
fi
git add --all
if git diff --cached --quiet; then
  echo "Plugins are already up to date for ${TAG}."
  exit 0
fi
git commit --quiet -m "auto-org ${TAG}: update plugins"
git push --quiet "$REMOTE" "HEAD:refs/heads/${BRANCH}"
echo "Published plugins for ${TAG} to ${BRANCH}."
