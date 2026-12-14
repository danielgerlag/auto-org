#!/bin/sh
# Applies the Orleans 10.4.2 ADO.NET PostgreSQL scripts once, under an advisory lock.
# Every silo runs it before start; silos after the first find the schema in place.
set -eu
cd /tmp
b=https://raw.githubusercontent.com/dotnet/orleans/v10.4.2/src/AdoNet
for f in Shared/PostgreSQL-Main.sql Orleans.Clustering.AdoNet/PostgreSQL-Clustering.sql Orleans.Persistence.AdoNet/PostgreSQL-Persistence.sql Orleans.Reminders.AdoNet/PostgreSQL-Reminders.sql; do
  wget -q -O "${f##*/}" "$b/$f"
done
cat > sums <<'E'
623c15320e640cdd3e84d0668dcae481312f2631ac4977bf2eb8cf22e05deb8b  PostgreSQL-Main.sql
39dff7cbb72a390223cd48a9bc7d4a90252092dcba5677318bd510cc9fc1af08  PostgreSQL-Clustering.sql
5c8a808d5a475e3c53841cc21dddb67e0e5b4b69a7bdc3b34e8cb1de3f9a1f4d  PostgreSQL-Persistence.sql
3debf0bed0ca0b057bb7d3ec18d826dce6fb52b92b4de69a2100b5a2b3691bd9  PostgreSQL-Reminders.sql
E
sha256sum -c sums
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
