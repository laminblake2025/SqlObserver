#!/usr/bin/env bash
# Invoked by smoke.sh against its own disposable project and certificate authority.
set -euo pipefail
work=$1
project=$2
build_option=${3:---build}
image_overlay=${4:-}
[[ "$project" == sqlobserver-smoke-* && -d "$work/secrets" ]]
secrets=$work/secrets
export GATEWAY_PORT=0
umask 077

openssl req -new -newkey rsa:2048 -nodes -keyout "$secrets/gateway.key" -out "$work/gateway.csr" \
    -subj '/CN=localhost' 2>/dev/null
openssl x509 -req -in "$work/gateway.csr" -CA "$secrets/ca.crt" -CAkey "$secrets/ca.key" \
    -CAcreateserial -out "$secrets/gateway.crt" -days 1 \
    -extfile <(printf 'subjectAltName=DNS:localhost\nextendedKeyUsage=serverAuth\n') 2>/dev/null
# A real deployment supplies its platform's approved public and private roots.
cp "$secrets/ca.crt" "$secrets/ca-bundle.crt"
cat > "$secrets/gateway.json" <<JSON
{"Gateway": {
    "ClientId": "$(cat /proc/sys/kernel/random/uuid)",
    "ManagedIdentityClientId": "$(cat /proc/sys/kernel/random/uuid)",
    "TenantId": "$SQLOBSERVER_TENANT_ID",
    "UpstreamScope": "api://$SQLOBSERVER_API_AUDIENCE/Mcp.Read",
    "UpstreamUrl": "https://sqlobserver-server:8443/mcp"
}}
JSON
chmod 0440 "$secrets"/gateway.{crt,key,json} "$secrets/ca-bundle.crt"

# A static, signed DER CRL is the sole file accessible to this disposable HTTP responder.
mkdir "$work/pki"
: > "$work/pki/index"
echo 01 > "$work/pki/crlnumber"
cat > "$work/pki/openssl.cnf" <<CONF
[ca]
default_ca=local
[local]
database=$work/pki/index
crlnumber=$work/pki/crlnumber
private_key=$secrets/ca.key
certificate=$secrets/ca.crt
default_crl_days=1
default_md=sha256
CONF
openssl ca -gencrl -config "$work/pki/openssl.cnf" -out "$work/pki/list.pem" 2>/dev/null
openssl crl -in "$work/pki/list.pem" -outform DER -out "$work/pki/list.crl"
chmod 0444 "$work/pki/list.crl"

cat > "$work/pki.compose.yml" <<'YAML'
services:
  sqlobserver-mcp-gateway:
    environment:
      NO_PROXY: certificate-status,sqlobserver-server
      no_proxy: certificate-status,sqlobserver-server
  certificate-status:
    image: node:22.22.0-bookworm-slim@sha256:dd9d21971ec4395903fa6143c2b9267d048ae01ca6d3ea96f16cb30df6187d94
    user: "65534:65534"
    read_only: true
    cap_drop: [ALL]
    security_opt: [no-new-privileges:true]
    networks: [app]
    volumes: ["${SQLOBSERVER_TEST_CRL:?}:/list.crl:ro"]
    command:
      - node
      - -e
      - |
        const crl = require('fs').readFileSync('/list.crl');
        require('http').createServer((req, res) => {
          res.writeHead(200, { 'Content-Type': 'application/pkix-crl' });
          res.end(crl);
        }).listen(9080, '0.0.0.0');
YAML
export SQLOBSERVER_TEST_CRL="$work/pki/list.crl"
compose=(docker compose -p "$project" -f docker-compose.production.yml -f deploy/docker/gateway.compose.yml
    -f "$work/pki.compose.yml" --env-file "$secrets/compose.env" --profile gateway)
if [[ -n $image_overlay ]]; then
    compose+=(-f "$image_overlay")
fi
"${compose[@]}" up -d "$build_option" sqlobserver-mcp-gateway certificate-status
port=$("${compose[@]}" port sqlobserver-mcp-gateway 8443 | cut -d: -f2)
endpoint="https://localhost:$port"
check() {
    curl --silent --max-time 7 --cacert "$secrets/ca.crt" --output /dev/null --write-out '%{http_code}' "$@"
}
await_status() {
    local path=$1 expected=$2
    for attempt in {1..20}; do
        if [[ $(check "$endpoint$path") == "$expected" ]]; then return; fi
        sleep 1
    done
    echo "Gateway $path did not return $expected" >&2
    return 1
}
await_status /health/live 200
test "$(check -X POST "$endpoint/mcp")" = 401
cid=$("${compose[@]}" ps -q sqlobserver-mcp-gateway)
test "$(docker inspect -f '{{range $n, $v := .NetworkSettings.Networks}}{{$n}}{{end}}' "$cid")" = "${project}_app"
test "$(docker inspect -f '{{.Config.User}}' "$cid")" = 1654
# The bootstrap certificate has no revocation information.
await_status /health/ready 503
echo 'Gateway denied anonymous MCP and rejected upstream TLS without revocation information.'

openssl req -new -key "$secrets/server.key" -out "$work/server.csr" -subj /CN=sqlobserver-server
openssl x509 -req -in "$work/server.csr" -CA "$secrets/ca.crt" -CAkey "$secrets/ca.key" -CAcreateserial \
    -days 1 -out "$work/server.crt" -extfile <(printf '%s\n' \
    'subjectAltName=DNS:sqlobserver-server,DNS:localhost' 'extendedKeyUsage=serverAuth' \
    'crlDistributionPoints=URI:http://certificate-status:9080/list.crl') 2>/dev/null
install -m 0440 "$work/server.crt" "$secrets/server.crt"
"${compose[@]}" up --wait --no-build --no-deps --force-recreate -d sqlobserver-server
await_status /health/ready 200
echo 'Gateway validated the private issuer, hostname and certificate revocation list, then reached Server readiness over HTTPS.'
