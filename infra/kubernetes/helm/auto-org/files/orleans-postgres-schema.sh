#!/bin/sh
# Applies the Orleans ADO.NET PostgreSQL scripts (Main, Clustering, Persistence, Reminders) once,
# under an advisory lock. Every silo runs it before it starts; silos after the first find the schema
# in place. The scripts match the Orleans version in aorg-server and are mounted from the chart.
set -eu
cd /schema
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
