#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
COMPOSE_FILE="$ROOT_DIR/infra/docker-compose.emulators.yml"

cleanup() {
  echo "==> Stopping Dockerized emulators..."
  docker compose -f "$COMPOSE_FILE" --profile cosmos down -v >/dev/null 2>&1 || true
}
trap cleanup EXIT

if command -v mise >/dev/null 2>&1; then
  eval "$(mise activate bash)"
fi

echo "==> 1. Verifying infra/e2e specs with Static + Z3 + BFS + TLA+ TLC..."
dotnet run --project "$ROOT_DIR/src/core/AutoOrg.Cli" -- verify "$ROOT_DIR/infra/e2e/full-stack.aorg" --backend tlc
dotnet run --project "$ROOT_DIR/src/core/AutoOrg.Cli" -- build "$ROOT_DIR/infra/e2e/full-stack.aorg" --backend tlc -o "$ROOT_DIR/infra/e2e/full-stack.orgir.json"
dotnet run --project "$ROOT_DIR/src/core/AutoOrg.Cli" -- verify "$ROOT_DIR/infra/e2e/maf-agent-mcp.aorg" --backend tlc
dotnet run --project "$ROOT_DIR/src/core/AutoOrg.Cli" -- build "$ROOT_DIR/infra/e2e/maf-agent-mcp.aorg" --backend tlc -o "$ROOT_DIR/infra/e2e/maf-agent-mcp.orgir.json"
dotnet run --project "$ROOT_DIR/src/core/AutoOrg.Cli" -- build "$ROOT_DIR/infra/e2e/llm-mock.aorg" --backend bfs -o "$ROOT_DIR/infra/e2e/llm-mock.orgir.json"

echo "==> 2. Starting Dockerized dependencies (Azurite, Postgres+pgvector, Jaeger, MCP, llm-mock)..."
docker compose -f "$COMPOSE_FILE" up -d

echo "==> Waiting for HTTP MCP (18120), Jaeger (16686), and llm-mock (18130)..."
for i in $(seq 1 40); do
  if curl -sf http://127.0.0.1:18120/health >/dev/null 2>&1 \
    && curl -sf http://127.0.0.1:16686/ >/dev/null 2>&1 \
    && curl -sf http://127.0.0.1:18130/health >/dev/null 2>&1; then
    break
  fi
  sleep 0.5
done
curl -fsS http://127.0.0.1:18130/health >/dev/null

echo "==> 3. Running .NET 10 full-stack Docker + MCP E2E suite..."
AUTOORG_RUN_EMULATORS=1 dotnet test "$ROOT_DIR/AutoOrg.slnx" --verbosity minimal

echo "==> 4. Running Python 3.12 full-stack Docker + MCP + cross-runtime replay E2E suite..."
(cd "$ROOT_DIR/src/langgraph" && AUTOORG_RUN_EMULATORS=1 .venv/bin/pytest -v)

echo "==> ALL DOCKERIZED END-TO-END TESTS PASSED!"
