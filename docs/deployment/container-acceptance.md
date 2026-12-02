# Docker and Azure MCP acceptance record

**Publication is blocked for both Linux/amd64 runtime profiles.** The default build uses Microsoft’s Azure Linux 3 ASP.NET Core runtime. Independent review found affected glibc code that the distribution scan omitted. See the [advisory dispositions](#azure-linux-runtime-remediation) before selecting an image. The Windows regression run and live tenant and SQL qualification remain open. All local results use a working tree based on `6f4b296054a6e9f578641cf261bff5c46faa8448`.

## Assessment

The checkout had no AGENTS.md. The baseline contained 27 ADRs, a Windows installer and service hosts, an authenticated Server MCP endpoint using the official SDK, a local STDIO bridge, React, an existing development-only database Compose file, and 380 checksum-pinned SQL-first migrations. Reviewed the solution, central build/package and SDK settings, architecture overview, release/support matrix, authorization and audit boundaries, Windows and database adapters, README, backlog and deployment/qualification mechanisms.

| Existing assumption | Container implementation and qualification |
| --- | --- |
| Windows services, service identities and Event Log | Platform-aware hosting and logging preserve the Windows path. Test installation, startup and service ACLs on Windows. |
| Machine-bound DPAPI and Windows filesystem ACLs | Mounted application keys on Linux and a persistent, certificate-wrapped ASP.NET Data Protection ring. Original key material is required to read previously protected data. |
| Windows integrated authentication | Windows remains available. Separate Entra interactive and bearer handlers use explicit, target-scoped bindings. Linux Kerberos requires DNS, time, SPNs, KDC routing and appropriate credentials. |
| Windows host evidence | CIM/WMI, PDH and native Windows process/TCP observation remain Windows capabilities. Place collectors according to required evidence. |
| PowerShell installer and release certification | Existing Windows tooling remains in the Windows CI lane. Linux image construction and runtime initialization use Linux entry points. |
| SQL credentials and repository access | The collector owns monitored SQL connections. The API reads PostgreSQL using separate runtime privileges. The migration job owns schema changes. Gateway and tunnel receive no SQL credentials. |
| MCP protocol | Server retains the fixed tool catalog, application services, scoped RBAC and terminal invocation audit. Gateway uses a bounded stateless HTTPS proxy with separately authenticated upstream identity. |

## Verification by milestone

| Milestone | Local evidence | Remaining qualification |
| --- | --- | --- |
| M1 baseline | Exact SDK 10.0.203 locked restore; original unit suite 2,573 passed. Unfiltered Linux MCP suite 439 passed and 10 failed. Node suite with dependencies installed had 156 passing files and one Windows release-tooling failure. | The unfiltered solution includes real SQL Server, Windows-only and signed release certification fixtures. The initial run was not a clean cross-platform baseline. |
| M2 Linux hosts | Linux Server and Collector started using the production configuration against TLS PostgreSQL. Both stopped on SIGTERM. Anonymous API/dashboard access returned 401. Disabling the repository login changed readiness to 503 and restoring it returned 204. Dashboard compiled and passed asset integrity and bundle-size checks. | Windows service lifecycle, gMSA, SSPI and native host evidence. |
| M3 orchestration and persistence | Production, external-database and optional gateway Compose definitions parsed. Pinned PostgreSQL 18.4 ran non-root. Tested simultaneous migration, repeat apply, checksum refusal, upgrade from 380, pg_dump/restore and volume recreation. The migration suite passed 15/15 and a PostgreSQL operational-health end-to-end test passed. A final four-service smoke run applied all 383 migrations, replayed zero, restored all 383, and retained the ledger across recreation. The Server and Collector ran as UID 1654 and PostgreSQL as UID 999. | Rehearse upgrade, protected data recovery and rollback on a copy of the operator's own deployment. |
| M4 application and target identity | Offline signed-token rejection and scope tests, OIDC authorization-code/PKCE exchange, caller identity mapping, certificate rollover and Data Protection restart tests. The combined identity/diagnostics/legacy configuration filter passed 54/54. Subsequent admission tests passed for HTTP administration, database privileges, audit rollback and stale writes. The new target-profile suite passed 59 unit cases and three PostgreSQL cases. | Live tenant consent, Conditional Access, Windows sign-in, monitored SQL/Kerberos/managed identity and workload identity. |
| M5 remote MCP | Official MCP client initialized and negotiated with gateway and Server, listed the catalog, invoked tools, and received a target-scoped audited denial. All 16 Release gateway tests passed. Linux published gateway denied anonymous POST, emitted a correlation ID and exited normally on SIGTERM. No DB adapters in published dependency manifest. Full MCP suite at this point was 440/450 with the same ten failures as baseline. | Live Foundry client, real Entra OBO and managed identity issuance. |
| M6 hybrid | Five connector integration tests passed. The production scratch image forwarded verified HTTPS and an SSE response from a separate fixture and shut down cleanly. The real SSH and TLS fixture exercised restricted remote listening, host pinning, request/response streaming, connection limit, TLS hostname failure, reconnection and shutdown. | Operator's SSH forwarding host, VPN/ExpressRoute, private DNS and NSG/firewall enforcement. |
| M7 Azure | Bicep CLI 0.49.2 compiled main template and example parameter file. Configuration uses a digest, isolated gateway identity and managed ACR pulls. | ARM what-if/deployment, registry and vault RBAC, replica startup, exported telemetry and revision traffic rollback in a tenant. |
| M8 CI | Workflow lint, repository shape validation, locked dependency restore, NuGet and production pnpm audits. Image publishing is gated on scans. Windows workflow retained. | Run PR and tag workflows with connected Windows runners and approved registry access. |
| M9 regression | Server management browser regression passed 13/13 on Linux Chromium, including four viewport sizes, admission changes, conflict recovery and a connection test. Making anonymous probes opt-in outside the Server image resolved the route authorization regression. All 1,016 API contract tests in the Linux run passed, zero skipped (PostgreSQL and external M12 release categories excluded). | Complete the environment-specific gates before promoting this deployment. |

## Image and release gates

* **Microsoft registry access restored.** The managed builder now reaches `centralus.data.mcr.microsoft.com` over HTTPS. Docker pulled the pinned Linux/amd64 bases and matched their config IDs to the vendor lock used for each run. The pull logs and identities are in `artifacts/container-acceptance/microsoft/`. For restricted builders, the transfer tool verifies the original config IDs and ordered layer hashes before import. [Verified transfer procedure](prefetched-vendor-images.md)
* **Initial Ubuntu qualification.** A local comparison used Ubuntu 24.04 bases assembled with SHA-512-verified Microsoft SDK 10.0.203 and runtime 10.0.15 distributions. The gateway returned 401 for anonymous MCP, 503 when certificate revocation could not be checked and 200 readiness after a certificate with a reachable signed CRL was installed.
* **Earlier scan failures.** The Ubuntu comparison images had 42 Server findings and 40 each for Collector and gateway. The first OS-based tunnel image also failed. Its replacement is a static Go connector in a scratch runtime. Trivy detected its Go binary, standard library and SSH module and reported zero findings for image `sha256:425453d47662801ecd639429b7691b9cc33917894813f8d439066ffc9818f63d`.
* **Photon runtime and identity.** The four images use Bitnami ASP.NET Core 10.0.15 and the repository's normal application publish stages. The SDK build verified Microsoft's SHA-512 for 10.0.203. Each final process ran as UID and primary GID 1654. Verification caught and fixed the vendor base's missing user entry, which had given the non-root UID primary group 0. Root and non-root bootstrap tests confirmed that new mounted secrets use a nonzero reader group, preserve file permissions and survive certificate replacement. The signed-in tenant, monitored engine and target network still require their own qualification. Broadcom describes its free image channel as development-oriented. Production adoption requires an appropriate vendor patch and support arrangement. [Publisher's terms and deployment guide](photon-runtime.md)
* **SQL monitoring scope.** Migration 0382 and the versioned live activity contract support operator-enrolled SQL password, Entra workload identity and managed identity on eligible targets. Permission, authentication-scheme, version, endpoint and non-sysadmin evidence still gate sampling. Historical collectors with Windows-integrated manifests continue to require that identity. Azure SQL Database major 12 is outside the live sampler contract. Live target authentication and monitored-engine coverage were not certified here.
* **Cloud and Windows.** The Bicep binaries and tests ran locally. No live Azure resources, tenant consent, Foundry connection, cloud rollback or new Windows installation were exercised. Validate these with tenant-owned test principals and disjoint target scopes before production use.

## Test evidence

The working directory `artifacts/container-acceptance/` holds the build and audit logs, test receipts, Trivy reports and the connector SBOM. CI regenerates release evidence from a checked-out revision. Some earlier runs used intermediate source and different test filters, so individual counts overlap.

| Reproduction or evidence | Result |
| --- | --- |
| Locked solution restore and Release build | 29 projects, zero warnings or errors. Dependency audits passed. |
| Historical Photon Compose smoke and Trivy scans | Verified build config IDs against the containers and scan archives. Server and Collector became healthy, the database applied 383 migrations, a repeat applied zero, backup/restore reproduced the ledger and the data survived PostgreSQL container recreation. Anonymous MCP returned 401. Upstream readiness moved from 503 to 200 with a verifiable certificate revocation list. Seasonal named-zone checks passed. All 16 gateway contract tests also passed in a separate Release run. |
| `tests/container/smoke.sh --gateway` | Passed on the alternate .NET bases. Verified migration, HTTPS, denial, non-root UIDs, gateway network isolation, CRL readiness, backup, restore and volume recreation. |
| Linux unit and security suites | 2,583 unit and 161 security tests passed at the pre-admission checkpoint; subsequent new functionality has focused suites. |
| PostgreSQL application behavior | Five tests passed for alert firing, analytics rollup/replay, lease takeover, report creation and MCP audit on the database network. A broad earlier run timed out during fixture migration. Giving initial fixture seeding its own deadline left behavioral assertions and operation deadlines intact. All 19 previously failing cases passed on rerun. Across the complete alerting, audit and reporting suites 111/114 passed in a standalone runner; the remaining three HTTP cases passed with the ASP.NET project content root mounted. |
| MCP contract and gateway | 437 portable MCP contract cases and 16 gateway tests passed in Release. Gateway tests use a test token endpoint for OBO and validate the audit identity across real HTTP handlers. |
| UI | 156 portable frontend test files passed. The Windows license-evidence generator requires its Windows runner. Thirteen server management browser tests passed. Frozen frontend container stage built with Node 22.22.0 and pnpm 11.19.0 and verified offline. |
| Infrastructure and pipeline | Bicep template and parameter compilation, workflow lint, migration checksums and repository shape passed. GitHub-hosted publication/deployment jobs were not triggered. |

### Azure Linux runtime remediation

The four .NET workloads share a runtime assembled from Microsoft's pinned ASP.NET Core 10.0.15 Azure Linux 3 image. The build checks the signed OpenSSL update, removes build-time tools and their dependent packages with the native package manager, and copies the resulting filesystem into the final image. This retains the RPM database while excluding the removed tools from the published layers. The Server checks its loopback readiness endpoint directly, so its health check no longer requires curl. The .NET SDK and locked application dependencies continue to come from their existing build stages. [Runtime update recipe](../../deploy/docker/update-azurelinux.sh) · [Microsoft base lock](../../deploy/docker/vendor-images.lock.json)

| Linux/amd64 workload | Image config SHA-256 | Native RPM inventory entries | Published NuGet packages | CycloneDX components | Trivy matches | Supplemental hold |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| Server | `8613bdd66da356d8c85a5ccdcc6e86b8ab93ab095fec91d2fdcc8075b161a5d3` | 65 | 25 | 97 | 0 | 3 glibc CVEs |
| Collector | `35a1892be2e23b4b8e721d98ccf8d04eae46e29d26b14d216a8f3179b8a9a971` | 65 | 62 | 199 | 0 | 3 glibc CVEs |
| Migration job | `6e715b9b47867eb982fc1b70970f0acb9cc35e5be51c521fe5473ab6cc6da061` | 65 | 1 | 73 | 0 | 3 glibc CVEs |
| MCP gateway | `e37a106253653c80db4831abdc8548c1a545890dc91fb042efe385bb38e6a639` | 65 | 26 | 98 | 0 | 3 glibc CVEs |

Each native inventory includes 64 software RPMs and the RPM signing-key entry. An external RPM reader checked the installed package database. The coverage check matched the published applications’ dependencies and the native inventory to each image’s scanner report and CycloneDX SBOM. Trivy 0.69.3 used its December 2, 2026 advisory database. BuildKit source provenance and the final layer inventories were checked for all four config IDs.

| Original Ubuntu finding | CVEs | Result in the four Azure Linux images |
| --- | --- | --- |
| glibc regex, wide scanf and glob | CVE-2026-100290, CVE-2026-115819, CVE-2026-126765 | **Open.** Microsoft’s `glibc-2.38-21.azl3` ships the affected code. The reviewed supplier patches contain no corresponding fixes. |
| OpenSSL | CVE-2026-107493 | **Patched.** Signed `openssl` and `openssl-libs` release `3.3.7-9.azl3` includes the vendor backport. |
| glibc character-set converters | CVE-2026-121757, CVE-2026-121758, CVE-2026-124024 | The affected gconv modules are absent from the shipping filesystem. |
| GnuPG and Zstandard | CVE-2026-105712, CVE-2026-124851 | The runtime omits the affected `gpgtar` executable and `libzstd` library after native package removal. |
| shadow, dash, librtmp | CVE-2024-56433, CVE-2026-102473, CVE-2026-102474, CVE-2026-112060, CVE-2026-112061 | The affected packages and components are absent. |
| systemd, GNU tar, util-linux | CVE-2026-121876, CVE-2026-40228, CVE-2026-18477, CVE-2026-18508, CVE-2026-76642 | The affected packages and components are absent. |
| GnuTLS | CVE-2026-127039, CVE-2026-127040, CVE-2026-67693, CVE-2026-88647, CVE-2026-88648, CVE-2026-95184, CVE-2026-95210 | The affected library is absent. |

The source and package checks classify each finding by the code shipped in the image. The original Noble reports contain 130 package/advisory rows across the four images and 26 distinct CVEs. The replacement runtime removes the affected components for 22, includes a supplier patch for one and retains three. The supplemental CI gate blocks these reviewed vulnerable package builds, including when Trivy reports zero. A new package version requires evidence that its supplier fixed the affected code before promotion. [Release policy inputs](../../deploy/docker/upstream-advisories.json) · [CI qualification](container-pipeline.md) · [Microsoft glibc recipe](https://github.com/microsoft/azurelinux/blob/d8a2284b8716e63f3604b8be2d460da8d1369504/SPECS/glibc/glibc.spec) · [OpenSSL backport](https://github.com/microsoft/azurelinux/commit/71423e54dc3ddb8b1c58c5195d6299efcd83d667)

The signed package indexes for the 14 Azure Linux 3 x86_64 production and preview channels checked on December 2 showed `2.38-21.azl3` as the highest available glibc release. The three holds therefore require a verified supplier fix or a separately qualified runtime. Debian 13's reviewed glibc sources retained the affected code. The Microsoft Alpine base comparison returned 27 advisory/package rows with published fixes. The managed builder could not access the Alpine package distribution host to install and qualify the signed fixes and Kerberos libraries.

The final Compose run used the four exact config IDs above. It verified dashboard assets and Server and Collector readiness, applied all 383 migrations, reapplied zero, and retained all ledger entries after database restore and container recreation. The migration job ran without a GSSAPI loader warning. The test restored the Server key ring to a fresh volume and verified its contents, numeric ownership, modes and Server readiness. Anonymous MCP returned 401. Gateway readiness returned 503 without usable certificate revocation information and recovered to 200 with a valid signed CRL. The 16 gateway contract tests and seven publication policy tests passed. An earlier smoke attempt stopped when the test script changed during execution. The final run used a byte-identical, frozen copy.

The local `artifacts/container-acceptance/remediation/` directory contains the machine-readable 26-CVE crosswalk, the signed repository evidence, per-image filesystem checks and the Photon comparison. Its `microsoft/` subdirectory contains full config IDs, build receipts, layer checks, SBOMs, native inventory proofs, scan decisions and the Compose log. The CI workflow regenerates its own evidence for each candidate. The SHA-256 of the successful Compose log is `1f8d0ec3cbc8e1cc93d19ada7e11d6007b83d68ecf30d542f1c408b4e9d9399a`.

### Earlier Microsoft Ubuntu scan receipts

The Compose test ran the four Noble image IDs shown below. It verified all 383 migrations, a repeat with zero changes, backup and restore, data persistence after recreation, and non-root application processes. Anonymous MCP returned 401. The gateway rejected upstream TLS without usable revocation information, then recovered when it could validate the certificate and signed CRL. The final migration rerun completed without a native library warning. To repeat with the locally built images, run `bash tests/container/smoke.sh --gateway --image-ids artifacts/container-acceptance/microsoft/smoke-inputs.json`.

Docker built the four earlier Linux/amd64 targets from the pinned Noble images with SDK 10.0.203. Each final image reported ASP.NET Core 10.0.15. The Trivy 0.69.3 database updated on December 2, 2026 returned the following Ubuntu package findings. The 26 distinct advisory IDs recur across shared packages. All four images failed the zero-finding publication gate. The database listed no fixed Ubuntu package version, no critical or high findings, and no findings in the scanned application or .NET runtime dependencies.

| Workload | Local config ID prefix | Medium | Low |
| --- | --- | ---: | ---: |
| Server | `8d6f48fc4b1a` | 37 | 5 |
| Collector | `5b16a8f8bfc0` | 35 | 5 |
| Migration job | `82662039b34e` | 35 | 5 |
| MCP gateway | `d447de158d62` | 8 | 0 |

BuildKit, Docker and Trivy reported matching config IDs. For the chiseled gateway a supplemental check covered `tzdata-legacy` from its native Chisel manifest and returned zero findings. The first migration image applied the ledger but emitted a loader warning for `libgssapi_krb5.so.2`. The final migration image includes Ubuntu’s `libgssapi-krb5-2` runtime dependency. The local `artifacts/container-acceptance/microsoft/` directory contains build receipts, full package-level JSON reports, CycloneDX SBOMs and `scan-summary.log`.

### Photon scan receipts

Cross-checking the image inventories against upstream advisories found the same three glibc issues as Azure Linux, plus CVE-2026-124851 in zstd. Each of the four Photon images includes `glibc 2.43-7.ph5` and `zstd-libs 1.5.5-4.ph5`. The Photon glibc backport is in release `2.43-8.ph5`. The four findings keep Photon qualification on hold. The table below records the results returned by Trivy before this cross-check.

Trivy 0.69.3 used its December 2, 2026 advisory database. Each image scan identified 87 Photon packages and the .NET payload. Each supplemental scan independently identified the Debian timezone package. That check found three advisories on the first timezone package. The final images use `tzdata 2026f-0+deb12u1`, verified against Debian's signed Bookworm security index. The table uses local Docker config ID prefixes. The full IDs, reports, CycloneDX files, identity checks and smoke log are in `artifacts/container-acceptance/photon/`. The corresponding CI artifact is `photon-image-qualification`.

| Workload | Config ID prefix | Image SBOM components | Trivy feed matches |
| --- | --- | ---: | ---: |
| Server | `eb0203585100` | 124 | 0 |
| Collector | `e6704f7cd718` | 226 | 0 |
| Migration job | `586af81370a9` | 100 | 0 |
| MCP Gateway | `257d368127cc` | 125 | 0 |

## Operator index

* [Docker configuration, environment variables and commands](docker.md)
* [Photon build, deployment and vendor support](photon-runtime.md)
* [Import verified Microsoft image archives](prefetched-vendor-images.md)
* [Upgrade, rollback, backup and recovery](backup-and-recovery.md)
* [Entra applications, grants, server settings and keys](entra-authentication.md)
* [SQL target login configuration and capability restrictions](collector-identity.md)
* [Gateway configuration and protocol bounds](mcp-gateway.md)
* [ACA permissions, two-stage deployment and revision rollback](azure-mcp.md)
* [Network and firewall rules by topology](hybrid-connectivity.md)
* [Management diagnostics and connection test](gateway-diagnostics.md)
* [Troubleshooting](troubleshooting.md)
* [CI gates, image naming, scanning and publication](container-pipeline.md)
* [Deployment architecture decision](../adr/ADR-0028-linux-containers-and-azure-mcp.md)
* [Caller identity decision](../adr/ADR-0029-entra-boundary.md)

## File inventory

### Added

* `.dockerignore`
* `.env.example`
* `.github/workflows/containers.yml`
* `.github/workflows/deploy-mcp.yml`
* `collectors/manifests/activity.live.bound-login.v1.json`
* `collectors/sql/activity.live.bound-login.v1.sql`
* `database/migrations/0381_container_startup_schema_check.sql`
* `database/migrations/0382_bound_login_discovery.sql`
* `database/migrations/0383_gateway_admission.sql`
* `deploy/docker/configure.sh`
* `deploy/docker/photon-bake.hcl`
* `deploy/docker/photon-runtime.Dockerfile`
* `deploy/docker/photon.compose.yml`
* `deploy/docker/prefetched.compose.yml`
* `deploy/docker/update-azurelinux.sh`
* `deploy/docker/upstream-advisories.json`
* `deploy/docker/sdk.Dockerfile`
* `deploy/docker/vendor-images.lock.json`
* `deploy/docker/vendor-images.py`
* `deploy/docker/connectivity.compose.yml`
* `deploy/docker/external-postgres.compose.yml`
* `deploy/docker/gateway.compose.yml`
* `deploy/docker/init-postgres.sh`
* `deploy/docker/start-postgres.sh`
* `docker-compose.production.yml`
* `docs/adr/ADR-0028-linux-containers-and-azure-mcp.md`
* `docs/adr/ADR-0029-entra-boundary.md`
* `docs/deployment/azure-mcp.md`
* `docs/deployment/backup-and-recovery.md`
* `docs/deployment/collector-identity.md`
* `docs/deployment/container-acceptance.md`
* `docs/deployment/container-pipeline.md`
* `docs/deployment/docker.md`
* `docs/deployment/entra-authentication.md`
* `docs/deployment/gateway-diagnostics.md`
* `docs/deployment/hybrid-connectivity.md`
* `docs/deployment/mcp-gateway.md`
* `docs/deployment/photon-runtime.md`
* `docs/deployment/prefetched-vendor-images.md`
* `docs/deployment/troubleshooting.md`
* `infra/azure/main.bicep`
* `infra/azure/main.example.bicepparam`
* `infra/azure/modules/access.bicep`
* `infra/azure/modules/environment.bicep`
* `infra/azure/modules/gateway.bicep`
* `infra/azure/modules/identity.bicep`
* `infra/azure/modules/monitoring.bicep`
* `infra/azure/modules/network.bicep`
* `infra/azure/modules/registry.bicep`
* `infra/azure/modules/vault.bicep`
* `src/SqlObserver.Application/Ports/GatewayAdmission.cs`
* `src/SqlObserver.Application/Services/GatewayAdmissionService.cs`
* `src/SqlObserver.Cli/ContainerMigrationHost.cs`
* `src/SqlObserver.Collector/CollectorHealthWorker.cs`
* `src/SqlObserver.Collector/Dockerfile`
* `src/SqlObserver.Connectivity/Dockerfile`
* `src/SqlObserver.Connectivity/go.mod`
* `src/SqlObserver.Connectivity/go.sum`
* `src/SqlObserver.Connectivity/main.go`
* `src/SqlObserver.Domain/Capabilities/BoundLoginDiscovery.cs`
* `src/SqlObserver.Domain/Targets/SqlServerAuthenticationProfile.cs`
* `src/SqlObserver.Infrastructure.PostgreSql/PostgreSqlGatewayAdmissionPort.cs`
* `src/SqlObserver.Infrastructure.PostgreSql/PostgreSqlStartupSchema.cs`
* `src/SqlObserver.Infrastructure.SqlServer/BoundLoginProbe.cs`
* `src/SqlObserver.Infrastructure.Windows/MountedProtectionKey.cs`
* `src/SqlObserver.McpGateway/Dockerfile`
* `src/SqlObserver.McpGateway/GatewayHost.cs`
* `src/SqlObserver.McpGateway/GatewayIdentity.cs`
* `src/SqlObserver.McpGateway/GatewayOptions.cs`
* `src/SqlObserver.McpGateway/GatewayProtocol.cs`
* `src/SqlObserver.McpGateway/GatewayProxy.cs`
* `src/SqlObserver.McpGateway/Program.cs`
* `src/SqlObserver.McpGateway/SqlObserver.McpGateway.csproj`
* `src/SqlObserver.McpGateway/UpstreamCircuit.cs`
* `src/SqlObserver.McpGateway/packages.lock.json`
* `src/SqlObserver.Server/AzureMcpIntegration.cs`
* `src/SqlObserver.Server/ContainerReadinessProbe.cs`
* `src/SqlObserver.Server/Dockerfile`
* `src/SqlObserver.Server/EntraAccess.cs`
* `src/SqlObserver.Server/EntraAuthentication.cs`
* `src/SqlObserver.Server/PersistentDataProtection.cs`
* `tests/SqlObserver.ApiContractTests/AzureMcpIntegrationTests.cs`
* `tests/SqlObserver.ApiContractTests/EntraAuthenticationHttpTests.cs`
* `tests/SqlObserver.ApiContractTests/EntraInteractiveSignInTests.cs`
* `tests/SqlObserver.ApiContractTests/PersistentDataProtectionTests.cs`
* `tests/SqlObserver.IntegrationTests.PostgreSql/GatewayAdmissionMigrationTests.cs`
* `tests/SqlObserver.IntegrationTests.SqlServer/TargetAuthenticationQualificationTests.cs`
* `tests/SqlObserver.McpGateway.Tests/DelegationTests.cs`
* `tests/SqlObserver.McpGateway.Tests/GatewayLimitsTests.cs`
* `tests/SqlObserver.McpGateway.Tests/GatewayRoundTripTests.cs`
* `tests/SqlObserver.McpGateway.Tests/SqlObserver.McpGateway.Tests.csproj`
* `tests/SqlObserver.McpGateway.Tests/packages.lock.json`
* `tests/SqlObserver.UnitTests/BoundLoginDiscoveryTests.cs`
* `tests/SqlObserver.UnitTests/ContainerRepositoryTransportTests.cs`
* `tests/SqlObserver.UnitTests/LinuxCollectorSecurityTests.cs`
* `tests/connectivity/test_tunnel.py`
* `tests/container/gateway-smoke.sh`
* `tests/container/server-readiness-probe.py`
* `tests/container/test-upstream-publication.py`
* `tests/container/upstream_publication.py`
* `tests/container/verify-dotnet-scan.py`
* `tests/container/configure-secrets-test.sh`
* `tests/container/photon.sh`
* `tests/container/vendor-images-test.py`
* `tests/container/smoke.sh`
* `web/src/features/integrations/AzureMcpPanel.tsx`

### Modified

* `.github/workflows/validate.yml`
* `BACKLOG.md`
* `Directory.Packages.props`
* `README.md`
* `SqlObserver.slnx`
* `database/migrations/checksums.sha256`
* `docs/architecture/overview.md`
* `docs/architecture/support-matrix.md`
* `release/certification/m12-license-contract.v1.assets.sha256`
* `release/certification/m12-observability-contract.v1.json`
* `release/certification/m12-observability-contract.v1.sha256`
* `release/certification/m12-reports-contract.v1.json`
* `release/certification/m12-reports-contract.v1.sha256`
* `release/certification/m12-sbom-inputs.v1.json`
* `release/certification/m12-supply-chain-contract.v1.assets.sha256`
* `release/certification/m12-vulnerability-scan-contract.v1.assets.sha256`
* `src/SqlObserver.Application/Services/CapabilityDiscoveryService.cs`
* `src/SqlObserver.Cli/Program.cs`
* `src/SqlObserver.Collector/CapabilityDiscoveryWorker.cs`
* `src/SqlObserver.Collector/CollectionWorker.cs`
* `src/SqlObserver.Collector/CollectorServiceRegistration.cs`
* `src/SqlObserver.Collector/Program.cs`
* `src/SqlObserver.Collector/packages.lock.json`
* `src/SqlObserver.Collectors/CollectorEligibilityEvaluator.cs`
* `src/SqlObserver.Domain/Capabilities/CapabilityProfile.cs`
* `src/SqlObserver.Domain/Targets/ObservationTarget.cs`
* `src/SqlObserver.Domain/Targets/SqlServerCertificateTrustOverrides.cs`
* `src/SqlObserver.Infrastructure.PostgreSql/PostgreSqlCapabilityProfilePort.cs`
* `src/SqlObserver.Infrastructure.PostgreSql/PostgreSqlTargetControlPlane.cs`
* `src/SqlObserver.Infrastructure.SqlServer/SqlObserver.Infrastructure.SqlServer.csproj`
* `src/SqlObserver.Infrastructure.SqlServer/SqlServerCapabilityDiscoveryPort.cs`
* `src/SqlObserver.Infrastructure.SqlServer/SqlServerIntegratedConnectionFactory.cs`
* `src/SqlObserver.Infrastructure.SqlServer/SqlServerLiveActivityCollector.cs`
* `src/SqlObserver.Infrastructure.SqlServer/packages.lock.json`
* `src/SqlObserver.Infrastructure.Windows/AlertDestinations.cs`
* `src/SqlObserver.Infrastructure.Windows/LiveActivityProtector.cs`
* `src/SqlObserver.Infrastructure.Windows/QuerySensitiveContentProtector.cs`
* `src/SqlObserver.Mcp/McpHttpAuditBoundary.cs`
* `src/SqlObserver.Mcp/McpRuntime.cs`
* `src/SqlObserver.Observability/ObservabilityContracts.cs`
* `src/SqlObserver.Server/AlertAssignmentConfiguration.cs`
* `src/SqlObserver.Server/AssemblyInfo.cs`
* `src/SqlObserver.Server/ObservationTargetEndpoints.cs`
* `src/SqlObserver.Server/Program.cs`
* `src/SqlObserver.Server/ServiceStatusEndpoints.cs`
* `src/SqlObserver.Server/SqlObserver.Server.csproj`
* `src/SqlObserver.Server/WindowsAuthorizationConfiguration.cs`
* `src/SqlObserver.Server/packages.lock.json`
* `tests/SqlObserver.ApiContractTests/packages.lock.json`
* `tests/SqlObserver.EndToEndTests/packages.lock.json`
* `tests/SqlObserver.IntegrationTests.PostgreSql/LabBootstrapReaderProvisioningTests.cs`
* `tests/SqlObserver.IntegrationTests.PostgreSql/M11McpAuditPostgreSqlIntegrationTests.cs`
* `tests/SqlObserver.IntegrationTests.PostgreSql/M12ReportsPostgreSqlIntegrationTests.cs`
* `tests/SqlObserver.IntegrationTests.PostgreSql/M3RepositoryIntegrationTests.cs`
* `tests/SqlObserver.IntegrationTests.PostgreSql/M8AlertingPostgreSqlIntegrationTests.cs`
* `tests/SqlObserver.IntegrationTests.PostgreSql/PostgreSql18Fixture.cs`
* `tests/SqlObserver.IntegrationTests.PostgreSql/packages.lock.json`
* `tests/SqlObserver.IntegrationTests.SqlServer/packages.lock.json`
* `tests/SqlObserver.McpContractTests/McpProtocolHttpContractTests.cs`
* `tests/SqlObserver.PerformanceTests/packages.lock.json`
* `tests/SqlObserver.ReleaseTests/M12ReportsCertificationProducerTests.cs`
* `tests/SqlObserver.ReleaseTests/M12SbomCertificationTests.cs`
* `tests/SqlObserver.SecurityTests/packages.lock.json`
* `tests/SqlObserver.UnitTests/CapabilityDiscoveryServiceValidationTests.cs`
* `tests/SqlObserver.UnitTests/packages.lock.json`
* `tools/generate-m12-license-evidence.mjs`
* `tools/generate-m12-sbom.mjs`
* `tools/generate-m12-vulnerability-scan-evidence.mjs`
* `tools/run-m12-observability-certification.ps1`
* `tools/run-m12-reports-certification.ps1`
* `tools/run-m12-supply-chain-certification.ps1`
* `tools/validate.ps1`
* `web/browser-tests/dashboard-server-management.spec.mjs`
* `web/src/App.tsx`
* `web/src/features/targets/TargetManagementPanel.tsx`
* `web/src/features/targets/targetResponseParser.ts`
* `web/src/features/targets/targetTypes.ts`
* `web/tests/m12-sbom-generator-contract.test.mjs`
* `web/tests/target-certificate-trust.test.mjs`
