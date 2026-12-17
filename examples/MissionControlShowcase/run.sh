#!/usr/bin/env bash
set -euo pipefail
PORT="${PORT:-8080}"
RATE="${RATE:-60}"
CONCURRENCY="${CONCURRENCY:-24}"
REG="${REG:-/tmp/aorg-showcase-registry}"
mkdir -p "$REG"

dotnet run --no-build --project src/maf/AutoOrg.Server -- \
  --mode api --registry-dir "$REG" --mock-tools --ui --port "$PORT" &
SRV_PID=$!
trap 'kill $SRV_PID 2>/dev/null || true' EXIT

for _ in $(seq 1 40); do
  if curl -sf "http://127.0.0.1:$PORT/healthz" >/dev/null 2>&1; then break; fi
  sleep 0.5
done

echo "Mission Control: http://127.0.0.1:$PORT/mission"
node examples/MissionControlShowcase/traffic.mjs --url "http://127.0.0.1:$PORT" --rate "$RATE" --concurrency "$CONCURRENCY"
