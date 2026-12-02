#!/usr/bin/env bash
# Generate the files for a new installation. Existing credentials must be restored for an upgrade.
set -euo pipefail
umask 077
: "${SQLOBSERVER_TENANT_ID:?Set the Entra tenant GUID}" "${SQLOBSERVER_WEB_CLIENT_ID:?Set the interactive client GUID}" "${SQLOBSERVER_API_AUDIENCE:?Set the API registration GUID}"
: "${SQLOBSERVER_CLIENT_SECRET_FILE:?Set a path to the interactive client secret}"
default_gid=$(id -g)
if [[ $default_gid == 0 ]]; then default_gid=1654; fi
secrets_gid=${SQLOBSERVER_SECRETS_GID-$default_gid}
if ! [[ $secrets_gid =~ ^[1-9][0-9]{0,9}$ ]] || (( 10#$secrets_gid >= 4294967295 )); then
    echo "SQLOBSERVER_SECRETS_GID must be a nonzero Linux group ID in decimal." >&2
    exit 2
fi
if [[ $EUID != 0 && " $(id -G) " != *" $secrets_gid "* ]]; then
    echo "The provisioning account must belong to the selected secret-reader group." >&2
    exit 2
fi
destination=${1:-deploy/docker/secrets}
mkdir -p "$(dirname "$destination")"
mkdir -m 700 "$destination"
chgrp -- "$secrets_gid" "$destination"
chmod 2700 "$destination"
if [[ $(stat -c '%g:%a' -- "$destination") != "$secrets_gid:2700" ]]; then
    echo "The secret directory must support Linux group inheritance and owner-only access." >&2
    exit 2
fi
cd "$destination"
domain=${SQLOBSERVER_DNS_NAME:-localhost}
[[ $domain =~ ^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$ ]] || { echo "Invalid DNS name" >&2; exit 2; }
openssl req -x509 -newkey rsa:3072 -nodes -keyout ca.key -out ca.crt -days 3650 -subj '/CN=SqlObserver local deployment CA' -addext 'basicConstraints=critical,CA:TRUE,pathlen:0' -addext 'keyUsage=critical,keyCertSign,cRLSign' 2>/dev/null
for service in postgres server; do
    names=DNS:postgres
    if [[ $service == server ]]; then names="DNS:localhost,DNS:sqlobserver-server,DNS:$domain,IP:127.0.0.1"; fi
    openssl req -new -newkey rsa:3072 -nodes -keyout "$service.key" -out "$service.csr" -subj "/CN=$service" 2>/dev/null
    openssl x509 -req -in "$service.csr" -CA ca.crt -CAkey ca.key -CAcreateserial -out "$service.crt" \
        -days 365 -sha256 -extfile <(printf 'basicConstraints=CA:FALSE\nkeyUsage=digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\nsubjectAltName=%s\n' "$names") 2>/dev/null
    rm "$service.csr"
done
openssl req -x509 -newkey rsa:3072 -nodes -keyout data_protection.key -out data_protection.crt -days 1825 -subj '/CN=SqlObserver key ring encryption' 2>/dev/null
openssl rand -out live_activity_key 32
openssl rand -out query_content_key 32
python3 - <<'PY'
import base64, hashlib, hmac, json, os, pathlib, secrets, uuid

root = pathlib.Path.cwd()
def write(name, content):
    (root / name).write_text(content, encoding="utf-8")
def b64(value):
    return base64.b64encode(value).decode("ascii")
def verifier(password):
    salt = secrets.token_bytes(16)
    salted = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 4096)
    client = hmac.digest(salted, b"Client Key", "sha256")
    return f"SCRAM-SHA-256$4096:{b64(salt)}${b64(hashlib.sha256(client).digest())}:{b64(hmac.digest(salted, b'Server Key', 'sha256'))}"
def connection(user, password):
    return f"Host=postgres;Database=sqlobserver;Username={user};Password={password};SSL Mode=VerifyFull;Root Certificate=/run/secrets/ca.crt;Timeout=10"
owner = secrets.token_hex(32)
write("postgres_password", owner)
write("migrator_connection", connection("postgres", owner))
secret_file = pathlib.Path(os.environ["SQLOBSERVER_CLIENT_SECRET_FILE"])
if not secret_file.is_absolute():
    raise SystemExit("SQLOBSERVER_CLIENT_SECRET_FILE must be absolute")
if not secret_file.read_text().strip():
    raise SystemExit("Client secret is empty")
write("client_secret", secret_file.read_text().strip())
fingerprint = b64(secrets.token_bytes(32))
roles = []
for service in ["server", "collector"]:
    group = f"sqlobserver_{service}"
    user = f"{group}_login"
    password = secrets.token_hex(32)
    roles.extend([
        f"CREATE ROLE {group} NOLOGIN NOINHERIT;",
        f"CREATE ROLE {user} LOGIN INHERIT PASSWORD '{verifier(password)}';",
        f"GRANT {group} TO {user};"
    ])
    options = {
        "IdentityFingerprintKey": fingerprint,
        "LiveActivity": {"MountedKeyPath": "/run/secrets/live_activity_key"},
        "QueryContent": {"MountedKeyPath": "/run/secrets/query_content_key"}
    }
    if service == "server":
        options["Authentication"] = {"Provider": "Entra"}
        options["Entra"] = {key: str(uuid.UUID(os.environ[var])) for key,var in
            [("TenantId","SQLOBSERVER_TENANT_ID"), ("ClientId","SQLOBSERVER_WEB_CLIENT_ID"), ("Audience","SQLOBSERVER_API_AUDIENCE")]}
        options["Entra"].update(ClientSecretFile="/run/secrets/client_secret", Bindings=[])
        options["Api"] = {"CursorSigningKey": b64(secrets.token_bytes(32))}
        options["DataProtection"] = {"KeyRingDirectory": "/var/lib/sqlobserver/keys",
            "CertificateFile": "/run/secrets/data_protection.crt", "PrivateKeyFile": "/run/secrets/data_protection.key"}
    write(f"{service}.json", json.dumps({"ConnectionStrings":{"SqlObserverRepository":connection(user,password)},
        "SqlObserver":options}, indent=2))
write("init_logins.sql", "\n".join(roles)+"\n")
# Compose cannot chown ordinary bind-mounted file secrets. Grant the container
# process the directory's inherited group, while only the owner may enter it.
if any(c in str(root) for c in "\n\r'"):
    raise SystemExit("Unsupported secret directory path")
write("compose.env", f"SQLOBSERVER_SECRETS_DIR='{root}'\nSQLOBSERVER_SECRETS_GID={root.stat().st_gid}\n")
PY
chmod 0440 *.crt server.key postgres.key data_protection.key *_key *.json init_logins.sql postgres_password migrator_connection client_secret
echo "Generated new installation files. Configure RBAC in server.json and keep ca.key offline."
