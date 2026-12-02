# Build and deploy the Photon runtime profile

This optional Linux/amd64 profile builds SqlObserver.Server, SqlObserver.Collector, the SQL migration job and the MCP gateway on Broadcom's Bitnami ASP.NET Core 10 Photon image. Select it explicitly when this vendor and its update policy meet your deployment requirements. The ordinary Dockerfiles default to Microsoft Container Registry images. [Default Docker deployment](docker.md)

**Release status on December 2, 2026.** The four qualified image IDs passed the Compose smoke test. Upstream glibc and zstd advisories keep their release gate closed. [Photon security evidence](container-acceptance.md#photon-scan-receipts)

Broadcom publishes a limited free channel under `latest`, describes it as intended for development, and offers production version-track support through Bitnami Secure Images. This profile pins the reviewed public digest for ASP.NET Core 10.0.15. Before adopting it, establish how your organization will obtain and qualify subsequent .NET 10 patches throughout the deployment's lifetime. No commercial entitlement or support agreement is included. [Broadcom's catalog policy](https://github.com/bitnami/containers/issues/83267)

## Build

Run from the repository root with Docker Buildx and a Linux/amd64 builder. The commands were verified with Buildx 0.31 and Compose 2.40. They use Bake target contexts and the Compose `!reset` tag. The builder needs access to Docker Hub and its layer CDN, Ubuntu's package archives, Debian's security package archive, Microsoft's SDK downloads, NuGet and the npm registry.

```sh
docker buildx bake -f deploy/docker/photon-bake.hcl --load \
  --metadata-file /tmp/sqlobserver-photon-build.json
```

The result contains `sqlobserver/server:photon`, `sqlobserver/collector:photon`, `sqlobserver/migrate:photon` and `sqlobserver/mcp-gateway:photon`. Build an individual target by appending `server`, `collector`, `migrate` or `mcp-gateway`. On a storage-constrained VFS builder, run the four targets sequentially to limit simultaneous copies of the SDK filesystem. Bake supplies the verified SDK and Photon runtime as named build inputs to the same Dockerfiles used by the Microsoft profile. The SDK recipe checks the exact `global.json` version and the SHA-512 of Microsoft's official archive. Each application restores its locked dependencies and publishes from source. The server also compiles the pinned frontend. Build intermediates and package caches stay in the builder. [Bake targets](../../deploy/docker/photon-bake.hcl) · [SDK recipe](../../deploy/docker/sdk.Dockerfile)

For an approved TLS-inspecting build network, supply the trust bundle as a transient build secret. The `--allow` option grants Bake read access to that specific file when it is outside the build context.

```sh
export SQLOBSERVER_BUILD_CA=/absolute/path/to/public-ca-bundle.pem
docker buildx bake --allow="fs.read=$SQLOBSERVER_BUILD_CA" \
  -f deploy/docker/photon-bake.hcl --load --metadata-file /tmp/sqlobserver-photon-build.json
```

Each final image runs the service as the locked, non-login `app` account with UID and primary GID 1654. Its application directory is root-owned and mode 0755. The recipe removes the vendor launcher’s low-port capability so the executable runs with the Compose capability restrictions. It extracts the IANA timezone database and license from Debian Bookworm's security update to tzdata, pinned by package version and SHA-256. The pinned hash was verified against the package index authenticated by the Debian security archive key. Maintenance windows depend on named zones and their daylight-saving transitions. The package version, PURL, archive URL and SHA-256 appear in `/usr/share/doc/sqlobserver-tzdata/bom.cdx.json` next to its copyright notice. Retain this supplemental data-package SBOM with the full image SBOM and scan results. [Runtime recipe](../../deploy/docker/photon-runtime.Dockerfile)

## Run with Compose

Prepare secrets, trusted certificates and the Entra configuration as in the Docker deployment guide. Use the extra Compose file last. It selects the four local Photon image tags, removes the ordinary Compose build definitions and disables registry pulls for those four services. PostgreSQL and the optional SSH connector retain their own image selection. The following starts the server, collector and database.

```sh
docker compose --env-file deploy/docker/secrets/compose.env \
  -f docker-compose.production.yml -f deploy/docker/gateway.compose.yml \
  -f deploy/docker/photon.compose.yml up -d --no-build --wait
```

To start the development gateway too, prepare its configuration, identity and TLS files and add `--profile gateway` before `up`. Linux integrated SQL authentication still requires a qualified Kerberos configuration for the target environment. [Gateway configuration](mcp-gateway.md) · [Collector identities](collector-identity.md)

For Azure Container Apps, publish only the built gateway to an approved registry during the authorized release process. Record its returned registry manifest digest and pass that digest as `imageDigest` to the Azure template. Local Docker config IDs and registry manifest digests serve different purposes. [Azure deployment](azure-mcp.md)

## Qualify the selected images

From the repository root, run the same acceptance entry point used by CI. It requires Docker, Buildx, Compose, Python 3, jq, OpenSSL and curl on the builder, access to the pinned scanner image and its advisory database, and space for one Docker image archive at a time. If the build network requires a custom public CA bundle, set `SQLOBSERVER_BUILD_CA` before running it.

```sh
bash tests/container/photon.sh artifacts/photon-qualification
```

The evidence directory records the image config IDs used for the disposable deployment, Compose smoke results, full-image SBOMs and vulnerability reports, Debian timezone package reports and the scanner database timestamp. Require the gate to pass on the actual release images before publication. Tenant authentication, Kerberos, monitored SQL Server targets and private networking still require the intended deployment environment.

The Photon release check also evaluates upstream advisories using Photon's own RPM inventory. It records a separate `*-upstream-publication.json` for each image and returns a failure when a publication hold applies. For the native database comparison, prefetch the locked Microsoft ASP.NET base image or make it accessible to Docker. The verifier uses its RPM client on a read-only copy of the Photon database. The image's runtime remains Photon. [Publication decisions and renewal](container-pipeline.md)

## Upgrade and recover

Record the source revision, the selected profile’s upstream image digests, local config IDs from Bake metadata, the output release manifest digests, the scanner database date, SBOMs and results. Retain the previous release’s images before replacing the local `:photon` tags. Update the pinned runtime and timezone source in the recipe only after reviewing their provenance and compatibility. Check the SDK archive against Microsoft's release metadata when updating `global.json`.

Build, run the release gates and back up the repository and encryption keys before an upgrade. Run Compose with the same override and verified new images. Follow the schema compatibility check when reverting a release. Load and retag the previous verified set, restore a matching database backup and keys if the new schema is incompatible, then recreate and probe the services. For a gateway-only revision on ACA, use a revision traffic rollback. [Backup and recovery](backup-and-recovery.md) · [Container pipeline](container-pipeline.md)
