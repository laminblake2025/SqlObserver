#!/bin/sh
set -eu
# pg_ctl uses the Unix socket during initialisation. All TCP clients must use TLS.
sed -i -E 's/^([[:space:]]*)host([[:space:]])/\1hostssl\2/' "$PGDATA/pg_hba.conf"
psql -X --set ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" --file /run/secrets/init_logins.sql
