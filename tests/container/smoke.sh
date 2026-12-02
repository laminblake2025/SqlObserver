#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
umask 077
gateway=false
image_ids=
image_overlay=
while (( $# )); do
    case "$1" in
        --gateway) gateway=true; shift ;;
        --photon-images) image_ids=$(realpath -- "${2:?Missing verified image ID file}"); image_overlay=deploy/docker/photon.compose.yml; shift 2 ;;
        --image-ids) image_ids=$(realpath -- "${2:?Missing verified image ID file}"); shift 2 ;;
        *) echo 'Usage: tests/container/smoke.sh [--gateway] [--image-ids FILE | --photon-images FILE]' >&2; exit 2 ;;
    esac
done
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
# Unique project and disposable volumes even if an operator runs this on a deployment host.
project=sqlobserver-smoke-$(basename "$work" | tr -dc '[:alnum:]' | tr '[:upper:]' '[:lower:]')
export SQLOBSERVER_PORT=0
export SQLOBSERVER_TENANT_ID=$(cat /proc/sys/kernel/random/uuid)
export SQLOBSERVER_WEB_CLIENT_ID=$(cat /proc/sys/kernel/random/uuid)
export SQLOBSERVER_API_AUDIENCE=$(cat /proc/sys/kernel/random/uuid)
export SQLOBSERVER_CLIENT_SECRET_FILE="$work/client"
openssl rand -hex 32 >"$work/client"
compose=(docker compose -p "$project" -f docker-compose.production.yml --env-file "$work/secrets/compose.env")
build_option=--build
if [[ -n "$image_ids" ]]; then
    if [[ -z "$image_overlay" ]]; then
        # Docker resolves local image config IDs directly. This override also
        # reaches the gateway certificate tests without using mutable repo tags.
        image_overlay="$work/images.compose.yml"
        echo 'services:' > "$image_overlay"
        for component in server collector migrate mcp-gateway; do
            image_id=$(jq -er --arg component "$component" '.[$component] | select(test("^sha256:[0-9a-f]{64}$"))' "$image_ids")
            [[ $(docker image inspect --format '{{.Id}}' "$image_id") == "$image_id" ]]
            service=sqlobserver-$component
            if [[ $component == migrate ]]; then service=migrate; fi
            printf '  %s:\n    image: "%s"\n    pull_policy: never\n    build: !reset null\n' "$service" "$image_id" >> "$image_overlay"
            if [[ $component == mcp-gateway ]]; then echo '    profiles: [gateway]' >> "$image_overlay"; fi
        done
    fi
    compose+=(-f "$image_overlay")
    build_option=--no-build
fi
verify_container() {
    local service=$1 component=$2 cid image_id
    cid=$(docker ps --all --quiet --filter "label=com.docker.compose.project=$project" \
        --filter "label=com.docker.compose.service=$service" --filter "label=com.docker.compose.oneoff=False")
    image_id=$(jq -er --arg component "$component" '.[$component] | select(test("^sha256:[0-9a-f]{64}$"))' "$image_ids")
    [[ $(docker inspect --format '{{.Image}}' "$cid") == "$image_id" ]]
    [[ $(docker inspect --format '{{json .HostConfig.CapDrop}}' "$cid") == '["ALL"]' ]]
    [[ $(docker inspect --format '{{.Config.User}}' "$cid") == 1654 ]]
    if [[ $service != migrate ]]; then
        # Chiseled images have no shell. Inspect the live process credentials
        # from the disposable PKI fixture image using only the PID namespace.
        docker run --rm --network none --read-only --cap-drop ALL --security-opt no-new-privileges \
            --user 1654:1654 --pid="container:$cid" \
            node:22.22.0-bookworm-slim@sha256:dd9d21971ec4395903fa6143c2b9267d048ae01ca6d3ea96f16cb30df6187d94 \
            sh -ec 'exec awk "$1" /proc/[0-9]*/status' sh '
                /^PPid:/ {
                    service = (FILENAME == "/proc/1/status" || $2 == 1);
                    if (service) processes++;
                }
                service && /^Uid:|^Gid:/ { for (i=2; i<=NF; i++) if ($i != 1654) exit 1; checked++ }
                service && /^Groups:/ { for (i=2; i<=NF; i++) if ($i == 0) exit 1; checked++ }
                service && /^CapEff:|^CapBnd:/ { if ($2 !~ /^0+$/) exit 1; checked++ }
                END { if (processes < 2 || checked != 5 * processes) exit 1 }
            '
    fi
    echo "$service ran verified image $image_id as UID 1654 with all capabilities dropped"
}
cleanup() {
    local result=$?
    if [[ -f $work/secrets/compose.env ]]; then
        if (( result != 0 )); then
            "${compose[@]}" ps --all --format 'table {{.Service}}	{{.State}}	{{.ExitCode}}	{{.Health}}' || true
        fi
        "${compose[@]}" --profile '*' down --volumes --remove-orphans || result=1
        # Compose down removes the volumes in its active mount configuration.
        # The rehearsal used a second mount, including on interrupted restores.
        if [[ -f $work/recovered-key-ring.yml ]]; then
            local extra_volume
            extra_volume=$(docker volume ls -q --filter "label=com.docker.compose.project=$project" \
                --filter 'label=com.docker.compose.volume=key-ring-rehearsal') || result=1
            if [[ -n $extra_volume ]]; then docker volume rm "$extra_volume" || result=1; fi
        fi
    fi
    rm -rf -- "$work"
    exit "$result"
}
trap cleanup EXIT
deploy/docker/configure.sh "$work/secrets"
grep -Eq '^SQLOBSERVER_SECRETS_GID=[1-9][0-9]*$' "$work/secrets/compose.env"
"${compose[@]}" config --quiet
"${compose[@]}" up -d "$build_option" --wait --wait-timeout 600
for service in sqlobserver-server sqlobserver-collector postgres; do
    uid=$("${compose[@]}" exec -T "$service" id -u)
    test "$uid" -gt 0
    echo "$service is healthy and running as UID $uid"
done
port=$("${compose[@]}" port sqlobserver-server 8443 | cut -d: -f2)
endpoint="https://localhost:$port"
for check in live ready; do
    curl --fail --silent --show-error --max-time 10 --cacert "$work/secrets/ca.crt" "$endpoint/health/$check"
done
test "$(curl --silent --show-error --cacert "$work/secrets/ca.crt" -o /dev/null -w '%{http_code}' "$endpoint/api/v1/service")" = 401
"${compose[@]}" exec -T sqlobserver-server test -s /app/dashboard/index.html
database=("${compose[@]}" exec -T postgres)
sql=("${database[@]}" psql -XAtq -v ON_ERROR_STOP=1 -U postgres)
expected=$(wc -l < database/migrations/checksums.sha256)
check_ledger() {
    test "$("${sql[@]}" -d "$1" -c 'SELECT count(*) FROM system.schema_migration')" -eq "$expected"
    echo "$1 contains all $expected migration ledger entries"
}
check_ledger sqlobserver
"${compose[@]}" run --rm --no-deps migrate > "$work/migrate.log" 2>&1
grep -F 'Applied 0 migrations' "$work/migrate.log"
if grep -Fq 'Cannot load library libgssapi_krb5.so' "$work/migrate.log"; then
    echo 'The migration image is missing the PostgreSQL client GSSAPI runtime library.' >&2
    exit 1
fi
echo 'Migration completed without a native GSSAPI loader warning.'
"${database[@]}" pg_dump -U postgres -Fc sqlobserver >"$work/repository.dump"
"${database[@]}" createdb -U postgres -T template0 restore_check
"${database[@]}" pg_restore -U postgres --exit-on-error -d restore_check <"$work/repository.dump"
check_ledger restore_check

# Exercise disaster recovery with the real mounted key ring and a separate empty volume.
cat > "$work/recovered-key-ring.yml" <<'YAML'
services:
  sqlobserver-server:
    volumes: [key-ring-rehearsal:/var/lib/sqlobserver/keys]
volumes:
  key-ring-rehearsal: {}
YAML
recovered=("${compose[@]}" -f "$work/recovered-key-ring.yml")
ring=/var/lib/sqlobserver/keys
"${compose[@]}" stop sqlobserver-server
original=$("${compose[@]}" ps --all --quiet sqlobserver-server)
docker cp -a "$original:$ring/." - > "$work/key-ring.tar"
tar -tf "$work/key-ring.tar" | grep -E '^\./key-[[:xdigit:]-]+\.xml$' > /dev/null
"${recovered[@]}" up --no-start --no-build --no-deps --force-recreate sqlobserver-server
replacement=$("${recovered[@]}" ps --all --quiet sqlobserver-server)
volume=$(docker inspect --format '{{range .Mounts}}{{if and (eq .Destination "/var/lib/sqlobserver/keys") (eq .Type "volume") .RW}}{{.Name}}{{end}}{{end}}' "$replacement")
[[ -n $volume ]]
[[ $(docker volume inspect --format '{{index .Labels "com.docker.compose.volume"}}' "$volume") == key-ring-rehearsal ]]
[[ $(docker volume inspect --format '{{index .Labels "com.docker.compose.project"}}' "$volume") == "$project" ]]
[[ $(docker cp -a "$replacement:$ring/." - | tar -tf -) == './' ]]
docker cp -a - "$replacement:$ring/" < "$work/key-ring.tar"
docker cp -a "$replacement:$ring/." - > "$work/recovered.tar"
python3 - "$work/key-ring.tar" "$work/recovered.tar" <<'PYTHON'
import sys
import tarfile
from hashlib import sha256

def inventory(path):
    with tarfile.open(path) as archive:
        return {entry.name: (entry.uid, entry.gid, entry.mode, entry.type,
                             sha256(archive.extractfile(entry).read()).digest() if entry.isfile() else None)
                for entry in archive}

if inventory(sys.argv[1]) != inventory(sys.argv[2]):
    sys.exit("Restored key-ring contents, ownership or permissions differ")
PYTHON
"${recovered[@]}" up --no-build --no-deps -d --wait --wait-timeout 120 sqlobserver-server
echo 'Restored the persisted key ring into a fresh volume, verified contents/modes/ownership, and reached Server readiness.'
"${compose[@]}" up --no-build --no-deps --force-recreate -d --wait --wait-timeout 120 sqlobserver-server
"${compose[@]}" up --wait --no-build --force-recreate --no-deps -d postgres
check_ledger sqlobserver
check_ledger restore_check
"${compose[@]}" up --wait --no-build --wait-timeout 120 -d
if [[ $gateway == true ]]; then
    tests/container/gateway-smoke.sh "$work" "$project" "$build_option" "$image_overlay"
fi
if [[ -n "$image_ids" ]]; then
    verify_container migrate migrate
    verify_container sqlobserver-collector collector
    verify_container sqlobserver-server server
    if [[ $gateway == true ]]; then verify_container sqlobserver-mcp-gateway mcp-gateway; fi
    "${compose[@]}" exec -T sqlobserver-server sh -ec '
        test "$(TZ=America/New_York date -d 2026-01-01 +%z)" = -0500
        test "$(TZ=America/New_York date -d 2026-07-01 +%z)" = -0400
        test "$(TZ=Australia/Lord_Howe date -d 2026-01-01 +%z)" = +1100
        test "$(TZ=Australia/Lord_Howe date -d 2026-07-01 +%z)" = +1030
        grep -Eq "^CapBnd:[[:space:]]+0+$" /proc/1/status
        grep -Eq "^CapEff:[[:space:]]+0+$" /proc/1/status
    '
    echo 'Verified winter and summer offsets for America/New_York and Australia/Lord_Howe.'
fi
