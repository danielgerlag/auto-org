#!/bin/bash
# Runs on each VM under systemd. Downloads the bindings and the org from the config bucket,
# reads the secrets from Secret Manager into an env file (mode 600), applies the Orleans
# PostgreSQL schema when the stack asks for it, opens the server ports in the host firewall, and
# starts aorg-server with host networking.
set -euo pipefail

md=http://metadata.google.internal/computeMetadata/v1
attr() { curl -fsS -H 'Metadata-Flavor: Google' "$md/instance/attributes/$1"; }
token() {
  curl -fsS -H 'Metadata-Flavor: Google' "$md/instance/service-accounts/default/token" |
    sed -n 's/.*"access_token" *: *"\([^"]*\)".*/\1/p'
}

cd /var/lib/aorg

# Container-Optimized OS drops inbound TCP except SSH. Open the HTTP, admin, silo, and gateway
# ports; the VPC firewall rules decide who can reach them.
for port in 8080 8081 11111 30000; do
  iptables -C INPUT -p tcp --dport "$port" -j ACCEPT 2>/dev/null ||
    iptables -A INPUT -p tcp --dport "$port" -j ACCEPT
done
project="$(attr aorg-project)"
bucket="$(attr aorg-bucket)"
image="$(attr aorg-image)"
org_object="$(attr aorg-org-object || true)"
auth="Authorization: Bearer $(token)"

umask 022
mkdir -p config
curl -fsS -H "$auth" -o config/aorg.toml "https://storage.googleapis.com/storage/v1/b/$bucket/o/aorg.toml?alt=media"
if [ -n "$org_object" ]; then
  curl -fsS -H "$auth" -o "config/$org_object" "https://storage.googleapis.com/storage/v1/b/$bucket/o/$org_object?alt=media"
fi
chmod 755 config
chmod 644 config/*

umask 077
attr aorg-env > env
printf '\n' >> env
printf 'POD_IP=%s\n' "$(curl -fsS -H 'Metadata-Flavor: Google' "$md/instance/network-interfaces/0/ip")" >> env
printf 'POD_NAME=%s\n' "$(hostname)" >> env
attr aorg-secrets | while IFS='=' read -r name id || [ -n "$name" ]; do
  [ -n "$name" ] || continue
  data="$(curl -fsS -H "$auth" "https://secretmanager.googleapis.com/v1/projects/$project/secrets/$id/versions/latest:access" |
    sed -n 's/.*"data" *: *"\([^"]*\)".*/\1/p')"
  printf '%s=%s\n' "$name" "$(printf '%s' "$data" | base64 -d)" >> env
done

case "$image" in
  *-docker.pkg.dev/*) docker-credential-gcr configure-docker --registries="${image%%/*}" >/dev/null ;;
esac

schema="$(attr aorg-orleans-schema || true)"
if [ -n "$schema" ]; then
  printf '%s\n' "$schema" > orleans-schema.sh
  sed -n 's/^PG_HOST=/PGHOST=/p; s/^PG_DATABASE=/PGDATABASE=/p; s/^PG_USER=/PGUSER=/p; s/^PG_PASSWORD=/PGPASSWORD=/p' env > pgenv
  printf 'PGSSLMODE=require\n' >> pgenv
  docker run --rm --network host --env-file pgenv \
    -v /var/lib/aorg/orleans-schema.sh:/schema.sh:ro \
    mirror.gcr.io/library/postgres:16-alpine sh /schema.sh
fi

docker rm -f aorg-server >/dev/null 2>&1 || true
exec docker run --name aorg-server --network host --env-file env \
  --log-driver gcplogs \
  -v /var/lib/aorg/config:/config:ro \
  "$image"
