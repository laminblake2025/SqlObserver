# Linux Docker deployment

**Release status on December 2, 2026.** Upstream glibc findings keep the four default images on hold for production publication. The optional Photon images also have an open zstd finding. The Compose commands below can be used for local qualification. [Per-image acceptance record](container-acceptance.md#azure-linux-runtime-remediation)

Use Docker Engine with Compose v2.24.4+ on Linux. The production definition has Server, Collector, a one-shot migration job, and PostgreSQL 18.4. The existing development definition and Windows installer still have their own deployment instructions. See [development](../development.md) and [the acceptance record](container-acceptance.md).

The default Linux images use Microsoft’s digest-pinned .NET SDK and ASP.NET Core 10 runtime on Azure Linux 3.0. The build installs pinned, signed OpenSSL and GPGME RPM updates from the Azure Linux official base repository. After the signed update, the build removes GnuPG, zstd and the dependent package-management and curl tools. It copies the resulting installed filesystem into an empty image stage, preserving the vendor RPM database and runtime settings. BuildKit records the pinned Microsoft source as a provenance material. Apply later security updates by rebuilding and scanning the images. Builders that cannot reach the MCR layer CDN can import the same vendor content from a connected machine. An opt-in Linux/amd64 profile uses Broadcom's Bitnami Photon ASP.NET Core runtime and Microsoft's checksum-pinned SDK distribution. Review the publisher's patch and support terms before selecting that profile. [Prefetched Microsoft images](prefetched-vendor-images.md) · [Photon build and deployment](photon-runtime.md)

## Create a new deployment

The host needs Bash, OpenSSL, and Python 3 for one-time provisioning. Run these commands from the repository root with a private working directory. Supply your registered Entra tenant ID, web client ID, API audience GUID, and an absolute path to the web app secret. Register the HTTPS redirect URI for the dashboard hostname before signing in. See [Entra authentication](entra-authentication.md).

```bash
export SQLOBSERVER_TENANT_ID='<tenant-guid>'
export SQLOBSERVER_WEB_CLIENT_ID='<web-client-guid>'
export SQLOBSERVER_API_AUDIENCE='<api-client-guid>'
export SQLOBSERVER_CLIENT_SECRET_FILE='/secure/path/web-secret'
export SQLOBSERVER_DNS_NAME='observer.example.org'
deploy/docker/configure.sh
```

The command creates an owner-only directory at `deploy/docker/secrets` and refuses to reuse an existing directory. Mode `02700` makes new files inherit the secret-reader group. By default this is the provisioning account's primary GID, or 1654 when the primary GID is 0. To select a dedicated group, export its nonzero numeric `SQLOBSERVER_SECRETS_GID` before provisioning. A non-root operator must belong to that group. The generated `compose.env` records the selected GID.

The helper generates separate PostgreSQL credentials, a local CA, PostgreSQL and HTTPS certificates, fingerprint and encryption keys, and a separate certificate for encrypting the persistent ASP.NET key ring. Move the CA signing key to offline storage. Replace the generated certificates with your approved issuer's certificates where required. Keep the database DNS name in the PostgreSQL certificate SAN. Establish trust in the dashboard's issuing CA on clients. Keep the current content keys and the key-ring wrapping certificate when recreating containers.

Edit the private `server.json` before starting. Configure Entra group, actor, or application-role bindings as described in the identity guide. An empty binding set grants no SqlObserver role. Before the first sign-in, enroll the approved onboarding operator by object ID or security-group ID. For an operator permitted to onboard targets across this deployment, grant `SecurityAdministrator` and `TargetAdministrator` with `"AllTargets": true`. Scope ordinary users to explicit target IDs. Preserve mode 0440 and the secret group after editing. Set the host bind address in `compose.env` to an approved private interface if remote clients need access. It defaults to loopback. Leave the public PostgreSQL port closed.

```bash
export COMPOSE_FILE=docker-compose.production.yml
export COMPOSE_ENV_FILES=deploy/docker/secrets/compose.env
docker compose up -d --build --wait
docker compose ps -a
curl --cacert deploy/docker/secrets/ca.crt https://localhost:8443/health/ready
```

Compose runs `dotnet SqlObserver.Server.dll --healthcheck` inside the Server image. This command requests `http://127.0.0.1:9000/health/ready`, bypasses HTTP proxies, rejects redirects, and returns a failure after four seconds without a response. The readiness listener binds only to container loopback. External probes use the verified HTTPS endpoint shown above. Deploy previous Server image versions with their matching release’s Compose file when rolling back. The Photon overlay retains its curl probe for existing Photon images.

`COMPOSE_ENV_FILES` is the environment-file equivalent of `--env-file deploy/docker/secrets/compose.env`. The Server image enables the two opaque probes with `SqlObserver__EnableContainerProbes=true`. Other installations, including Windows, must explicitly enable this setting to use gateway readiness or orchestrator probes. Both public health endpoints return empty success responses. Readiness uses the bounded repository probe. `/ready` and the application API require authentication. The dashboard's hashed build is served from `/app/dashboard`. Map `SQLOBSERVER_PORT` for a different host port. Configure a Kestrel endpoint through standard `Kestrel__Endpoints__...` keys. The sample exposes only TLS externally and uses a loopback HTTP socket for the container check.

The separate Collector uses the existing database leases and fences for replicated workers. It emits health through a timestamp in its private tmpfs. Turn up or down the instance count with `docker compose up -d --scale sqlobserver-collector=2`. Set memory and CPU through the variables in [.env.example](../../.env.example). Supply target credentials to the Collector using the Linux credential provider. Keep OS-specific targets within the qualified matrix in [the support matrix](../architecture/support-matrix.md).

## Credentials and storage

Docker Compose file secrets on a single Docker host are read-only bind mounts. Protect the host filesystem and backups with encryption and access controls. The two generated private JSON files contain different PostgreSQL login credentials. Each runtime process belongs only to its own database role. The migration job alone reads the owner connection. The Postgres container reads SCRAM verifiers for its initial runtime login creation. To rotate these credentials, update the database login with a DBA-controlled password rotation and atomically replace the corresponding mounted configuration before recreating the affected containers. Changing the bootstrap password file alone does not change an initialized database password.

A fresh named volume is mounted at `/var/lib/postgresql`, the parent of the PostgreSQL 18 versioned data directory. A second named volume holds the encrypted ASP.NET key ring. Bind-mounted secrets are 0440 and each relevant non-root service joins the secret files' group. The example targets Linux group semantics. On a user-namespace-remapped Docker host, arrange mapped GIDs or use orchestrator secrets with an explicit runtime owner. Never make the key files world-readable. Preserve the separate Server and Collector mount lists.

For an existing deployment whose `compose.env` specifies GID 0, back up the secrets and change their group during a maintenance window. Assign a dedicated nonzero GID to the secret directory, set its mode to `02700`, and set that GID on the individual bind-mounted credential, configuration and certificate files. Keep those files at `0440` and the CA signing key at `0600` or in offline storage. Set the same GID in `compose.env` and recreate the affected services with their current image digests. This preserves the existing key bytes, credentials and database. Check file ownership after restoring backups or moving replacement files into the directory because a rename preserves the source file's group.

## External PostgreSQL

Use an existing dedicated PostgreSQL 18 database, with its previous backups, roles, and credentials. Stop the previous instance and rehearse the upgrade against a restored copy. Provision a migration identity authorized to apply the existing catalog, including its restricted NOLOGIN object-owner roles. Use separate runtime logins inheriting `sqlobserver_server` and `sqlobserver_collector`. Edit the three connection strings in `migrator_connection`, `server.json`, and `collector.json`, set `SSL Mode=VerifyFull`, and mount the repository issuer as `ca.crt`. Fresh external databases need a DBA to provision the runtime logins and grant group membership. The bundled init script operates only on a fresh managed volume.

```bash
docker compose --env-file deploy/docker/secrets/compose.env \
  -f docker-compose.production.yml -f deploy/docker/external-postgres.compose.yml up -d --build --wait
```

The override removes the bundled database dependency and permits egress from the migration job. Restrict TCP 5432 to the approved private database endpoint. Only the Collector needs routes to monitored SQL Server TCP ports. The Server needs HTTPS access to the tenant's identity provider. Kerberos also needs the site's DNS, KDC and time synchronization. Restrict egress per workload in the deployment network.

## Local gateway profile

Configure the gateway registration under `SqlObserver.Entra` in the private server JSON. The deployment fence `SqlObserver.AzureMcp.AllowGateway` defaults to true for a configured Entra gateway. Set it to false to block remote requests across restarts. When the deployment permits access, sign in as a global SecurityAdministrator and select **Enable remote MCP access** on **Servers → Azure MCP integration**. The database setting starts disabled and survives container recreation. [Gateway admission and diagnostics](gateway-diagnostics.md)

The optional `deploy/docker/gateway.compose.yml` attaches only to the Server application network. Supply its own `gateway.json` with the `Gateway` settings from [Azure MCP deployment](azure-mcp.md), distinct gateway certificate/key files, and a `ca-bundle.crt` containing public issuer roots plus the SqlObserver issuer. The gateway resolves `https://sqlobserver-server:8443/mcp` through Compose DNS. Replace the setup helper's Server certificate with a certificate from your production issuer before connecting a gateway. Its SAN must match the upstream hostname. The gateway checks revocation online. Supply reachable revocation information for each issuing CA, allow the certificate's distribution-point traffic, and ensure internal responder DNS names bypass any unsuitable egress proxy. A trusted issuer with missing revocation information can yield gateway readiness 503 while local Server readiness returns 204. Use `--profile gateway -f docker-compose.production.yml -f deploy/docker/gateway.compose.yml`. Full gateway authentication needs an accessible managed identity endpoint and correctly federated Entra registrations. On an ordinary developer laptop only fail-closed startup, health and rejection paths are applicable. See [hybrid connectivity](hybrid-connectivity.md) for outbound-only deployment.

## Upgrade and rollback

1. Record the deployed Git revision, image digests, and active Compose files. Back up and rehearse restoration of the database and key material. Stop the old Server and Collector before running migrations.
2. Build the new images and run `docker compose run --rm migrate`. The migration port enforces PostgreSQL major version, verified immutable SQL bytes, exact ledger prefix and an advisory lock. A lock conflict, drift, or incompatible version fails deployment. The CLI prints a safe migration number when available.
3. Start the new services with `docker compose up -d --wait`. Every container startup verifies the complete ledger read-only using its runtime login. Verify HTTPS readiness, sign-in, target scoping, and a successful collector cycle.
4. If runtime rollback requires an earlier ledger, restore the pre-upgrade backup into a separate repository and pair it with the corresponding release and key material. Switching an older binary to a newer ledger is rejected. Record the recovery point and any telemetry collected after it. [Backup and recovery](backup-and-recovery.md)

## Builders with a private certificate authority

When an approved TLS inspection proxy signs package registry traffic, provide a PEM bundle containing the trusted public and private roots as a BuildKit secret. The frontend and .NET restore stages read it during package installation. For example, to verify the dashboard stage in isolation, run the following from the checkout.

```sh
docker build -f src/SqlObserver.Server/Dockerfile --target frontend \
  --secret id=build-ca,src="$TRUSTED_CA_BUNDLE" -t sqlobserver/dashboard-build:local .
docker run --rm --network none sqlobserver/dashboard-build:local pnpm run assets:verify
```

For Compose, declare a top-level `secrets.build-ca.file` pointing to the same bundle in your environment override and include `build.secrets: [build-ca]` on each service built behind the proxy. The Docker daemon also needs host-level trust and network access for the base image registries and their blob download hosts. BuildKit mounts disappear at the end of the instruction. Configure runtime TLS roots separately for the database, monitored targets and gateway.

## Prefetching the original vendor images

A connected host can export the pinned Linux/amd64 vendor bases for import on a restricted builder. The builder verifies their config IDs and filesystem layers and uses the production Dockerfiles. Package repositories and PostgreSQL have separate connectivity requirements. [Vendor image transfer](prefetched-vendor-images.md)
