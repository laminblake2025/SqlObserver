#!/usr/bin/env bash
set -euo pipefail
umask 077
cd "$(dirname "$0")/../.."
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
export SQLOBSERVER_TENANT_ID=00000000-0000-4000-8000-000000000001
export SQLOBSERVER_WEB_CLIENT_ID=00000000-0000-4000-8000-000000000002
export SQLOBSERVER_API_AUDIENCE=00000000-0000-4000-8000-000000000003
export SQLOBSERVER_CLIENT_SECRET_FILE="$work/client"
openssl rand -hex 32 >"$SQLOBSERVER_CLIENT_SECRET_FILE"
configure=deploy/docker/configure.sh
unset SQLOBSERVER_SECRETS_GID
for invalid in '' 0 -1 4294967295 invalid; do
    if SQLOBSERVER_SECRETS_GID="$invalid" "$configure" "$work/invalid" >/dev/null 2>&1; then exit 1; fi
    test ! -e "$work/invalid"
done
if [[ $EUID != 0 && " $(id -G) " != *" 4294967294 "* ]]; then
    if SQLOBSERVER_SECRETS_GID=4294967294 "$configure" "$work/nonmember" >/dev/null 2>&1; then exit 1; fi
    test ! -e "$work/nonmember"
fi
verify_install() {
    local dest=$1 expected=$2
    "$configure" "$dest" >/dev/null
    test "$(stat -c '%a:%g' "$dest")" = "2700:$expected"
    grep -Fxq "SQLOBSERVER_SECRETS_GID=$expected" "$dest/compose.env"
    for mounted in server.json collector.json postgres.key server.crt live_activity_key client_secret; do
        test "$(stat -c '%a:%g' "$dest/$mounted")" = "440:$expected"
    done
    test "$(stat -c %a "$dest/ca.key")" = 600
    touch "$dest/gateway.json"
    test "$(stat -c %g "$dest/gateway.json")" = "$expected"
    local prior
    prior=$(sha256sum "$dest/live_activity_key")
    if "$configure" "$dest" >/dev/null 2>&1; then exit 1; fi
    test "$prior" = "$(sha256sum "$dest/live_activity_key")"
}
primary=$(id -g)
expected=$primary
if [[ $primary == 0 ]]; then expected=1654; fi
verify_install "$work/default" "$expected"
if [[ $EUID == 0 ]]; then
    SQLOBSERVER_SECRETS_GID=19191 verify_install "$work/custom" 19191
fi
echo "Secret provisioning, group inheritance, private file permissions and existing-directory protection passed for GID $primary."
