#!/bin/sh
# Applies the Orleans ADO.NET PostgreSQL scripts (Main, Clustering, Persistence, Reminders) once,
# under an advisory lock. Every silo runs it before it starts; silos after the first find the schema
# in place. The scripts match the Orleans version in aorg-server and are mounted from the chart.
#
# The target database comes from either:
#   ORLEANS_STORAGE_CONN  the Npgsql connection string the silos use (Host, Port, Database, Username,
#                         Password, SSL Mode), so the schema lands in the database the silos connect to; or
#   PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD, PGSSLMODE (an Npgsql SSL Mode name is accepted).
set -eu

lower() { printf '%s' "$1" | tr 'A-Z' 'a-z'; }

# Maps an Npgsql SSL Mode (Disable, Allow, Prefer, Require, VerifyCA, VerifyFull) to libpq's sslmode.
libpq_sslmode() {
  case "$(lower "$1" | tr -d ' _-')" in
    disable) echo disable ;;
    allow) echo allow ;;
    prefer) echo prefer ;;
    require) echo require ;;
    verifyca) echo verify-ca ;;
    verifyfull) echo verify-full ;;
    *) echo "error: unsupported SSL Mode '$1'. Use Disable, Allow, Prefer, Require, VerifyCA, or VerifyFull." >&2; return 1 ;;
  esac
}

trim() {
  v=$1
  v=${v#"${v%%[![:space:]]*}"}
  v=${v%"${v##*[![:space:]]}"}
  case "$v" in
    \"*\") v=${v#\"}; v=${v%\"} ;;
    \'*\') v=${v#\'}; v=${v%\'} ;;
  esac
  printf '%s' "$v"
}

if [ -n "${ORLEANS_STORAGE_CONN:-}" ]; then
  set -f
  old_ifs=$IFS
  IFS=';'
  for pair in $ORLEANS_STORAGE_CONN; do
    IFS=$old_ifs
    case "$pair" in *=*) ;; *) IFS=';'; continue ;; esac
    key=$(lower "$(trim "${pair%%=*}")" | tr -d ' _')
    val=$(trim "${pair#*=}")
    case "$key" in
      host|server) PGHOST=$val; export PGHOST ;;
      port) PGPORT=$val; export PGPORT ;;
      database|db) PGDATABASE=$val; export PGDATABASE ;;
      username|userid|uid|user) PGUSER=$val; export PGUSER ;;
      password|pwd) PGPASSWORD=$val; export PGPASSWORD ;;
      sslmode) PGSSLMODE=$val; export PGSSLMODE ;;
    esac
    IFS=';'
  done
  IFS=$old_ifs
  set +f
fi

if [ -n "${PGSSLMODE:-}" ]; then
  PGSSLMODE=$(libpq_sslmode "$PGSSLMODE")
  export PGSSLMODE
fi

cd "${SCHEMA_DIR:-/schema}"
until pg_isready -q; do sleep 2; done
psql -q -v ON_ERROR_STOP=1 <<'E'
SET client_min_messages = warning;
BEGIN;
SELECT pg_advisory_xact_lock(1104210) \gset
SELECT to_regclass('orleansquery') IS NULL AS need \gset
\if :need
\i PostgreSQL-Main.sql
\i PostgreSQL-Clustering.sql
\i PostgreSQL-Persistence.sql
\i PostgreSQL-Reminders.sql
\echo Orleans schema installed.
\else
\echo Orleans schema already present.
\endif
COMMIT;
E
