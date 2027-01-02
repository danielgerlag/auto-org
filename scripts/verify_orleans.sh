#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

# Only disposable containers created by this invocation are removed.
name="aorg-orleans-$$"
pg=""
redis=""
cleanup() {
    if [[ -n "$pg" ]]; then docker rm -fv "$pg" >/dev/null 2>&1 || true; fi
    if [[ -n "$redis" ]]; then docker rm -fv "$redis" >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT

pg=$(docker run -d --name "${name}-pg" -e POSTGRES_PASSWORD=orleans-test -e POSTGRES_DB=orleans \
    -p 127.0.0.1::5432 docker.io/library/postgres:17)
redis=$(docker run -d --name "${name}-redis" -p 127.0.0.1::6379 docker.io/library/redis:7 \
    redis-server --appendonly yes --appendfsync always --maxmemory-policy noeviction)

ready=false
for ((i=0; i<60; i++)); do
    if docker exec "$pg" pg_isready -U postgres -d orleans >/dev/null 2>&1 \
        && docker exec "$redis" redis-cli ping | grep -q PONG; then
        ready=true
        break
    fi
    sleep 1
done
if [[ "$ready" != true ]]; then
    docker logs "$pg"
    docker logs "$redis"
    exit 1
fi

# These scripts must match the Orleans package version used by the server.
base="https://raw.githubusercontent.com/dotnet/orleans/v10.4.2/src/AdoNet"
for schema in Shared/PostgreSQL-Main.sql \
    Orleans.Clustering.AdoNet/PostgreSQL-Clustering.sql \
    Orleans.Persistence.AdoNet/PostgreSQL-Persistence.sql \
    Orleans.Reminders.AdoNet/PostgreSQL-Reminders.sql; do
    curl --fail --silent --show-error --retry 3 "$base/$schema" \
        | docker exec -i "$pg" psql -v ON_ERROR_STOP=1 -U postgres -d orleans >/dev/null
done

pg_port=$(docker port "$pg" 5432/tcp | head -1 | awk -F: '{print $NF}')
redis_port=$(docker port "$redis" 6379/tcp | head -1 | awk -F: '{print $NF}')
export AUTOORG_RUN_ORLEANS=1
export AUTOORG_ORLEANS_POSTGRES="Host=127.0.0.1;Port=$pg_port;Database=orleans;Username=postgres;Password=orleans-test"
export AUTOORG_ORLEANS_REDIS="127.0.0.1:$redis_port"
dotnet test tests/AutoOrg.Tests/AutoOrg.Tests.csproj \
    --filter 'FullyQualifiedName~OrleansProviderTests' --logger 'console;verbosity=normal'

# Keep the durable failover run distinct from the in-memory certification score.
reports="${RUNNER_TEMP:-${TMPDIR:-/tmp}}/orleans-failover"
mkdir -p "$reports"
echo "Orleans failover evidence: $reports/$name"
python3 scripts/verify_orleans_failover.py --report-dir "$reports/$name"
