# Backup and recovery for a Compose repository

Start with the same Compose project, files, and private environment file used for deployment. Store encrypted backups off the Docker host. The dump can contain sensitive monitoring data. Role dumps include password verifiers. Capture the approved image digests and the release's checksum manifest.

Set `BACKUP_DIR` to a new backup location and use the same Bash session for the commands below. Add the deployment's project name and any image overrides to the `dc` array.

```bash
set -euo pipefail
umask 077
dc=(docker compose --env-file deploy/docker/secrets/compose.env -f docker-compose.production.yml)
mkdir -- "${BACKUP_DIR:?Set BACKUP_DIR to a new private directory}"
"${dc[@]}" exec -T postgres pg_dump -U postgres -d sqlobserver -Fc > "$BACKUP_DIR/repository.dump"
"${dc[@]}" exec -T postgres pg_dumpall -U postgres --globals-only > "$BACKUP_DIR/roles.sql"
"${dc[@]}" exec -T postgres pg_restore --list < "$BACKUP_DIR/repository.dump" > "$BACKUP_DIR/catalog.txt"
```

### Back up the Server key ring

Use a maintenance window and stop every Server instance that writes this key ring. The example uses one Compose Server. Use a host with Docker and tar. The Docker archive stream preserves numeric ownership and permission bits without extracting key material onto the host. Use a private, encrypted backup destination.

```bash
(
  set -euo pipefail
  umask 077
  "${dc[@]}" stop sqlobserver-server
  trap '"${dc[@]}" start sqlobserver-server' EXIT
  server=$("${dc[@]}" ps --all --quiet sqlobserver-server)
  docker cp -a "$server:/var/lib/sqlobserver/keys/." - > "$BACKUP_DIR/key-ring.tar.partial"
  tar -tf "$BACKUP_DIR/key-ring.tar.partial" > /dev/null
  mv "$BACKUP_DIR/key-ring.tar.partial" "$BACKUP_DIR/key-ring.tar"
)
(cd "$BACKUP_DIR" && sha256sum repository.dump roles.sql key-ring.tar > SHA256SUMS)
```

Verify readiness after restarting the Server. Retain the checksums with the authenticated backup records.

Back up the private configuration/secret directory through your secret backup system, including all historical certificate private keys needed to unwrap the key ring. Save the current and past password, query-content, live-activity and identity key material according to your organization's recovery policy. Handle Windows DPAPI-protected values with the original machine or service identity and its recovery mechanism. A PostgreSQL dump alone cannot transfer machine-bound credentials to Linux. Re-enroll them or migrate them under an approved rewrapping process.

Include numeric ownership and modes in the backup. After restoring, verify that the configuration directory is owner-only with its setgid bit set, the bind-mounted files have mode `0440`, and their group equals the nonzero `SQLOBSERVER_SECRETS_GID` in `compose.env`. Preserve owner-only access to the CA signing key.

## Restore rehearsal in a separate database

Point `dc` at the isolated recovery deployment before running the following commands. On its PostgreSQL 18 cluster, establish the original PostgreSQL roles and memberships from the reviewed globals backup first. An initialized cluster already has its bootstrap superuser. Reconcile duplicate bootstrap roles before replaying globals. Keep `sqlobserver_migrator` and other function owner identities intact. Disable application and notification workers during the rehearsal. A clean database name is required.

```bash
"${dc[@]}" exec -T postgres createdb -U postgres -T template0 sqlobserver_rehearsal
"${dc[@]}" exec -T postgres pg_restore -U postgres --exit-on-error \
    -d sqlobserver_rehearsal < "$BACKUP_DIR/repository.dump"
"${dc[@]}" exec -T postgres psql -XAt -U postgres -d sqlobserver_rehearsal \
    -c 'SELECT count(*), max(migration_number) FROM system.schema_migration'
```

Supply restored credentials and trust roots, update all three database connections to the rehearsal database, and use the matching release to run the migration/ledger check. Confirm the runtime logins cannot write the ledger.

### Restore the key ring

Keep every Server replica stopped during restoration. Use an isolated Compose project or a fresh key-ring volume for the restored Server. Preserve the original volume for rollback. For a rehearsal under the same project, create a private override file with a fresh named volume for each attempt.

```yaml
services:
  sqlobserver-server:
    volumes: [key-ring-rehearsal:/var/lib/sqlobserver/keys]
volumes:
  key-ring-rehearsal: {}
```

In the following Bash example, set the Compose arguments to the exact release, project name, configuration and private environment file used for the recovery deployment. Append the recovery override last. Use only the backup and checksums from the trusted recovery set. Docker can copy into the mounted volume of a stopped container. The final command starts the Server after the restore.

```bash
set -euo pipefail
umask 077
dc=(docker compose --env-file deploy/docker/secrets/compose.env -f docker-compose.production.yml)
restore=("${dc[@]}" -f "$RECOVERY_OVERRIDE")
(cd "$BACKUP_DIR" && sha256sum --check SHA256SUMS)
"${dc[@]}" stop sqlobserver-server
"${restore[@]}" up --no-start --no-deps --no-build --force-recreate sqlobserver-server
server=$("${restore[@]}" ps --all --quiet sqlobserver-server)
ring=/var/lib/sqlobserver/keys
# Match the destination, writable volume type, logical volume name and Compose project.
volume=$(docker inspect --format '{{range .Mounts}}{{if and (eq .Destination "/var/lib/sqlobserver/keys") (eq .Type "volume") .RW}}{{.Name}}{{end}}{{end}}' "$server")
[[ -n $volume ]]
[[ $(docker volume inspect --format '{{index .Labels "com.docker.compose.volume"}}' "$volume") == key-ring-rehearsal ]]
project=$(docker inspect --format '{{index .Config.Labels "com.docker.compose.project"}}' "$server")
[[ -n $project && $(docker volume inspect --format '{{index .Labels "com.docker.compose.project"}}' "$volume") == "$project" ]]
[[ $(docker cp -a "$server:$ring/." - | tar -tf -) == './' ]]
docker cp -a - "$server:$ring/" < "$BACKUP_DIR/key-ring.tar"
"${restore[@]}" up --no-deps --no-build -d --wait --wait-timeout 120 sqlobserver-server
```

Keep the override with the deployment if this volume becomes active. To roll back a rehearsal, stop the recovered Server and re-create it with its original Compose files, matching database and wrapping certificates. The original named volume remains available. Verify the mount name and readiness before directing traffic to the recovered service.

Check a known historical sample, target permissions, readiness, and protected data using the recovered keys. Verify upstream endpoint names and TLS identity before enabling collectors. Compare timestamps and determine the recovery point before routing production traffic. Never run old and replacement collectors against different copies of the production repository simultaneously. For lower recovery-point objectives configure PostgreSQL base backups, encrypted WAL archiving, and point-in-time restore with tested retention outside the Compose host.
