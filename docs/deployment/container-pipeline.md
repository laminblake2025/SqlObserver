# Container CI and delivery

Pull requests and changes to main build the Linux solution and five linux/amd64 release images, compile the Bicep template, exercise the tunnel and start the disposable Compose smoke test. The migration image comes from the Server Dockerfile's `migrate` target. It has its own scan, SBOM and versioned artifact because it runs with the schema owner's privileges. The Windows validation workflow continues to run the installer, release contracts and Windows-only process tests. Existing sharded Chromium jobs cover the dashboard. The M12 certification matrix still governs release qualification.

NuGet restore uses the lock files, audits transitive packages at low severity and treats warnings as errors. pnpm audits production dependencies. The image scanner reads a Docker archive mounted read-only, exports a CycloneDX SBOM and rejects every reported OS or library vulnerability. Inspect the per-image scan artifacts for findings. Remediate or rebuild the affected dependency or base image and rerun the checks.

To repeat the Compose smoke test on four already-built images, run `tests/container/smoke.sh --gateway --image-ids images.json`. Supply a JSON object with the keys `server`, `collector`, `migrate` and `mcp-gateway`. Each value is a locally loaded image’s full `sha256:` config ID from its build receipt. The test runs the exact images in a disposable project, verifies the deployed IDs, and checks the running service credentials even for the shell-less gateway.

The .NET image jobs match the scan and SBOM to the built image ID, require an inventory for the installed OS and verify every NuGet package in the published application dependency manifest against both reports.

The independently selected Photon profile has its own four-image qualification run. Each image uses its own OS and application inventory. Its evidence identifies the exact artifacts exercised by the Compose test. Tagged publication uses the default vendor profile. [Photon build, validation and update policy](photon-runtime.md)

The supplemental upstream check also runs on pull requests, main and release tags. For a supported RPM-based profile, CI reads the installed package database from a stopped image. A digest-pinned RPM reader runs offline as UID 65534 with the database mounted read-only. The coverage receipt binds the native inventory, Trivy report and CycloneDX SBOM to the built image. The `upstream-publication.json` artifact records the exact matched builds, advisory IDs and publication decision. A hold fails the image job and prevents tagged publication. The scanner report and SBOM remain available as workflow artifacts. [Upstream package review rules](../../deploy/docker/upstream-advisories.json)

When a vendor publishes a correction, verify the source RPM, vendor backport or fixed upstream version and installed files. Rebuild and verify the candidate image. For an exact confirmed fix, add a review that identifies the binary package name, epoch, version, release and architecture, its source EVR, the complete reviewed CVE list in `fixedAdvisories`, the `verified-fixed` disposition and links to the vendor evidence. New builds, OS profiles and changed CVE lists require fresh evaluation. A package removed from a reviewed profile clears its rule after native inventory verification. The command below reproduces the supplemental check with the workflow artifacts and writes its decision to standard output.

```sh
python3 tests/container/upstream_publication.py evidence/vulnerabilities.json evidence/coverage.json
```

For an approved version, protect the GitHub `container-publication` environment and the `v*` tag namespace. A `vMAJOR.MINOR.PATCH` tag (optionally with a prerelease suffix) runs the release gates and uploads the scanned images to GitHub Container Registry using the job token. Configure Packages write access for that repository. Names follow `ghcr.io/<lowercase-owner>/sqlobserver/{server,collector,migrate,mcp-gateway,connectivity}`. Both the full source SHA and version tag identify the uploaded images. Record and deploy the manifest digest printed in the publish job summary. Retain the previous deployment's digest and database/key backups when upgrading.

## Optional GitHub deployment

1. Follow the Azure infrastructure guide to provision the target resource group, registry, managed identity, Entra registrations and private routing. Copy the reviewed gateway image into the registry under the configured repository name and obtain its ACR manifest digest. Grant the deployment principal the scoped resource and role-assignment permissions required by that template.
2. Create an Entra workload identity federation credential for the GitHub environment subject `repo:OWNER/REPO:environment:azure-mcp-production`, issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange`. Configure required reviewers and a main-branch deployment rule on that GitHub environment.
3. Configure environment variables `AZURE_CLIENT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_TENANT_ID`, `AZURE_RESOURCE_GROUP` and `MCP_BICEP_PARAMETERS_JSON`. The last variable is a full ARM deployment parameters JSON document with a `parameters` object containing the nonsecret parameter values for the installed environment. Supply tenant, registrations, upstream endpoint and resource names from that deployment. Store secret material in Key Vault. The workflow overrides the app enable flag and digest.
4. For private ingress, set repository variable `MCP_DEPLOY_RUNNER` to a trusted Linux runner label with Azure CLI, DNS and HTTPS access to the gateway's internal FQDN. The default is `ubuntu-24.04`.
5. From main, dispatch the workflow with the reviewed digest.

```sh
gh workflow run deploy-mcp.yml --ref main -f digest="$GATEWAY_DIGEST"
```

The job logs in with federated credentials, submits the resource-group deployment and checks the configured image digest and readiness endpoint. An internal ingress also requires the runner to be in the appropriate Container Apps network path. Run a delegated MCP initialization and read-only tool call from an authorized client to verify application-level RBAC. Use the prior digest to redeploy a known revision, or follow the Azure guide to switch revision traffic.
