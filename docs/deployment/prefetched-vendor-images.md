# Building with prefetched vendor images

Use this path when the build host can run Docker and reach the required package repositories, but cannot retrieve Microsoft Container Registry layers. A connected, trusted host downloads the original published base images. Both hosts need the same reviewed SqlObserver source revision, Python 3.9+, Docker with Linux/amd64 support and API 1.49 or newer (platform-specific image inspection), and Buildx. The importer and build commands operate on the current Docker context. Select a trusted local engine. The build command uses that context's built-in `docker` driver.

The [vendor lock](../../deploy/docker/vendor-images.lock.json) records the upstream multi-platform source digest, Linux/amd64 manifest digest and image config ID. The config commits to each uncompressed filesystem layer, in order. The bundle covers:

| Workload | Prefetched inputs |
| --- | --- |
| Server | Microsoft .NET 10.0.203 Noble SDK, Microsoft ASP.NET 10 Azure Linux 3.0, Node 22.22.0 Bookworm Slim |
| Migrations, Collector, MCP gateway | Same SDK and ASP.NET Azure Linux 3.0 runtime |

## Export on the connected host

```sh
python3 deploy/docker/vendor-images.py export sqlobserver-bases.tar
python3 deploy/docker/vendor-images.py verify sqlobserver-bases.tar
```

Export pulls each exact source digest for Linux/amd64, compares its local config ID, then runs `docker image save` by config ID. Allow HTTPS to the registries and their layer CDNs. MCR redirects content requests to regional hosts such as `centralus.data.mcr.microsoft.com`. Send the resulting uncompressed tar archive over your organization's trusted artifact-transfer channel. Transfer the source revision and its reviewed lock independently from the archive. An operator can select individual locked inputs, for example `--base sdk --base aspnet` for the gateway.

## Verify and import on the builder

```sh
python3 deploy/docker/vendor-images.py verify sqlobserver-bases.tar
python3 deploy/docker/vendor-images.py import sqlobserver-bases.tar
python3 deploy/docker/vendor-images.py build all
```

The importer accepts uncompressed `docker image save` tar archives with raw or gzip layer payloads. Verify reads the Docker archive's untagged `manifest.json` entries. It computes each config ID and hashes the uncompressed layer payloads against the vendor config. Import checks them again and writes a temporary Docker archive containing only the reviewed content and deterministic local image names. It loads the archive and checks the local image IDs and platform again. Insufficient scratch space or a verification error stops import. Reserve space for both the supplied archive and its temporary copy in addition to normal Docker build storage.

Build accepts `server`, `collector`, `migrate`, `mcp-gateway` or `all`. Each invocation verifies the required loaded IDs and the source Dockerfile pins. Buildx binds only those exact pinned `FROM` references to their local, config-ID-checked aliases using named build contexts. This handles Docker stores where `docker load` retains image content but does not restore the registry digest association. The aliases use `localhost:1/sqlobserver-verified/...`. Keep control of the local Docker socket and image store through the build. Outputs are loaded locally as `sqlobserver/<component>:prefetched`.

The build still performs the frozen pnpm install, locked NuGet restore and signed Azure Linux RPM updates. Allow HTTPS to the configured npm and NuGet registries and the Azure Linux official base repository on `packages.microsoft.com`. The [runtime package list](../../deploy/docker/update-azurelinux.sh) pins the tested OpenSSL, openssl-libs and GPGME releases. The build then erases GnuPG, zstd and dependent package-management and curl tools. The final filesystem retains the vendor RPM database for inventory. Preserve the signed update packages and signed repository metadata if you operate a trusted build mirror. For a corporate HTTPS proxy, add `--build-ca /absolute/path/to/approved-ca-bundle.pem` to the build command. The .NET base archive alone cannot perform a fully disconnected build. For a fully disconnected deployment host, build and scan the final images in a connected release pipeline and transfer its verified release artifacts.

## Run locally built images

Create runtime secrets and configure auth as in [Docker deployment](docker.md). Load the separately approved PostgreSQL 18 image, or permit Docker Hub access for its pinned pull before running the stack. The Compose file specifies the exact upstream digest. With a completely disconnected Docker store, verify that this exact digest resolves locally before deployment. A conventional Docker tag alone may not satisfy the digest lookup.

```sh
docker compose --env-file deploy/docker/secrets/compose.env \
  -f docker-compose.production.yml -f deploy/docker/prefetched.compose.yml \
  up --no-build --pull never -d --wait
```

For the local gateway profile, configure its own identity and certificates first, then include `-f deploy/docker/gateway.compose.yml` before the prefetch override and pass `--profile gateway`. The independent gateway output is `sqlobserver/mcp-gateway:prefetched`. Use your normal release review, scanner, registry and deployment controls to promote it. The transfer tool performs no push or cloud deployment. The optional SSH connector has its own pinned Go builder, module downloads and scratch runtime. Its build and the PostgreSQL image have separate dependency paths.

When changing a pin, review the release tag and index from its real vendor registry. Match the Linux/amd64 manifest's `config.digest` to the lock and the source digest to every relevant Dockerfile. Re-export, verify, build, scan the final runtime images, and rerun the Compose integration tests for that version. See the [acceptance record](container-acceptance.md#azure-linux-runtime-remediation) for the results on the pinned Microsoft bases.

## Verify a standard release build’s source images

Retain the metadata from `docker buildx build --metadata-file build.json` in the trusted build job. After building with the checked-in Dockerfile and the original registry sources, verify it for the target, for example:

```sh
python3 deploy/docker/vendor-images.py verify-provenance mcp-gateway build.json
```

The check requires the vendor index digests and Linux/amd64 platform in the recorded BuildKit Docker source materials. The Server, Collector, migration and gateway images copy the post-update Microsoft filesystem into an empty final runtime stage. Its first layer includes the native RPM database. Retain the BuildKit source metadata, final image digest and SBOM with the release. Prefetched builds record the verified loopback aliases and rely on the archive and import checks above.

## Regression check

`python3 tests/container/vendor-images-test.py` checks all three Dockerfile source sets. It exports, verifies and imports the real pinned Node image, rejects archives with a changed config, changed layer or unexpected tag, and runs a network-disabled stage using the imported image. This was exercised on Linux/amd64 with Docker 29.9.2 and Buildx 0.31.0 using the built-in docker driver.

The Azure Linux ASP.NET runtime also passed export, verification, import and local BuildKit source resolution on December 2, 2026. The imported Linux/amd64 image config ID matched the lock. The BuildKit stage retained the vendor image’s ordered filesystem layers and runtime settings. See `artifacts/container-acceptance/remediation/microsoft/vendor-aspnet-transfer.log` for the receipt.
