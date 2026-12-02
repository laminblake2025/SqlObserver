#!/bin/sh
set -eu
umask 077
# PostgreSQL requires the key to be owned by its operating-system account.
# Keep the copy on tmpfs, with the original read-only mount supplied by the operator.
key_dir=$(mktemp -d /tmp/postgres-tls.XXXXXX)
cp /run/secrets/postgres.key "$key_dir/server.key"
chmod 600 "$key_dir/server.key"
exec docker-entrypoint.sh postgres -c ssl=on -c ssl_min_protocol_version=TLSv1.2 \
    -c ssl_cert_file=/run/secrets/postgres.crt -c "ssl_key_file=$key_dir/server.key"
