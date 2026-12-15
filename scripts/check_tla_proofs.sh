#!/usr/bin/env bash
# Check every TLAPS proof module in specs/tla/proofs with tlapm and fail on any unproved obligation.
# Usage: scripts/check_tla_proofs.sh [Module.tla ...]   (TLAPM=/path/to/tlapm to override)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
proofs="$root/specs/tla/proofs"
tlapm="${TLAPM:-$(command -v tlapm || true)}"
if [ -z "$tlapm" ]; then
  echo "tlapm not found: install it from https://github.com/tlaplus/tlapm/releases or set TLAPM" >&2
  exit 2
fi

cd "$proofs"
if [ "$#" -gt 0 ]; then modules=("$@"); else modules=(*.tla); fi

"$tlapm" --version
status=0
for module in "${modules[@]}"; do
  log="$(mktemp)"
  start=$(date +%s)
  if "$tlapm" --cleanfp --strict --threads "${TLAPM_THREADS:-4}" "$module" >"$log" 2>&1 \
      && summary="$(grep -E 'All [0-9]+ obligations? proved' "$log")"; then
    echo "$module: ${summary#*\[INFO\]: } ($(( $(date +%s) - start ))s)"
  else
    echo "$module: FAILED" >&2
    grep -E 'ERROR|Could not prove|obligations? failed|line [0-9]+' "$log" | head -40 >&2 || true
    status=1
  fi
  rm -f "$log"
done
rm -rf "$proofs/.tlacache"
exit "$status"
