# Deploy the MCP gateway to Azure Container Apps

The gateway runs independently of collection and has a single HTTPS destination, SqlObserver.Server's MCP endpoint. The database and monitored SQL networks can deny all traffic from the gateway subnet. End users or their agents authenticate to the gateway's Entra resource application. The server authenticates each forwarded request and enforces its existing target grants. [Gateway transport, identity and limits](mcp-gateway.md)

## Prepare the environment

Choose the subscription, resource group, region, nonoverlapping VNet ranges, upstream DNS name, gateway name, caller network and tenant before deploying. The template creates billable resources. The commands below target an operator-authorized subscription. Use Azure CLI with Bicep and the Container Apps extension, register Microsoft.App, Microsoft.Network, Microsoft.KeyVault, Microsoft.ContainerRegistry, Microsoft.OperationalInsights, Microsoft.ManagedIdentity and Microsoft.Insights, and select an Azure region that supports the workload profile.

The deploying principal needs resource creation/update and deployment permissions in the resource group plus role assignment write permission at the ACR and optional Key Vault secret. Contributor plus narrowly scoped Role Based Access Control Administrator is one arrangement. Joining an external subnet requires subnet join permission. Importing or publishing images needs separate registry data-plane permissions. The runtime identity receives AcrPull on one registry, and optionally Key Vault Secrets User on the named CA bundle secret. A tenant application administrator or application owner with appropriate consent/role assignment authority manages the directory configuration separately.

The resource-group-scoped template can reuse same-group resources by setting `createRegistry`, `createEnvironment`, `createVault`, `createWorkspace` or `createIdentity` to false and specifying the corresponding name. A new environment uses an existing delegated `infrastructureSubnetId` when supplied. Otherwise it gets a dedicated VNet and delegated subnet. An existing environment retains its own network, logging and ingress boundary. Verify these explicitly. An existing registry must use the RBAC registry permissions mode, accept ARM audience tokens for managed-identity pulls, and have the administrator account disabled. For registries already using repository ABAC, adapt the registry role assignment to Container Registry Repository Reader with an appropriate repository condition before deployment. Provide private endpoint DNS and routes if reusing private registry or vault endpoints.

## Deploy in two stages

Build and scan the gateway container from the repository root, or use the versioned gateway image from CI. Record the manifest digest and release source. For initial provisioning, the parameter file requires an approved image digest even when gateway deployment is deferred. Pass the final ACR manifest digest when activating the app.

```sh
export AZURE_SUBSCRIPTION_ID='your-subscription-id'
export AZURE_RESOURCE_GROUP='your-existing-resource-group'
export AZURE_LOCATION='your-region'
export GATEWAY_CLIENT_ID='gateway-application-client-id'
export SQLOBSERVER_MCP_URL='https://observer.internal.example:8443/mcp'
export SQLOBSERVER_MCP_SCOPE='api://<server-api-client-guid>/Mcp.Read'
export MCP_IMAGE_DIGEST='sha256:<64-hex-manifest-digest>'
az account set --subscription "$AZURE_SUBSCRIPTION_ID"
az bicep build --file infra/azure/main.bicep --outfile /tmp/sqlobserver.template.json
az bicep build-params --file infra/azure/main.example.bicepparam --outfile /tmp/sqlobserver.params.json
az deployment group what-if -g "$AZURE_RESOURCE_GROUP" --template-file /tmp/sqlobserver.template.json \
  --parameters @/tmp/sqlobserver.params.json provisionGateway=false
az deployment group create -g "$AZURE_RESOURCE_GROUP" -n sqlobserver-foundation \
  --template-file /tmp/sqlobserver.template.json --parameters @/tmp/sqlobserver.params.json provisionGateway=false
az deployment group show -g "$AZURE_RESOURCE_GROUP" -n sqlobserver-foundation --query properties.outputs
```

1. Copy the example Bicep parameter file to customize `name`, resource names, subnet and sizing, or supply overrides when compiling/deploying. Use the same parameters in each stage. The example uses an **internal environment** and allows gateway ingress from its private load balancer. Link the environment's default domain to your private DNS. For an internal environment, create a private zone named for `properties.defaultDomain` from `az containerapp env show`, add a wildcard A record to `properties.staticIp`, link the consumer VNet, and configure DNS forwarding as required. To reach that internal endpoint from Azure AI Foundry, provision supported private network routing and DNS from the specific agent host.
2. Copy the image into the registry named by the foundation output. For example, use `az acr import -n "$ACR" --source "$SOURCE_REGISTRY/$SOURCE_REPOSITORY@$MCP_IMAGE_DIGEST" --image "sqlobserver/mcp-gateway:$RELEASE"` with an authorized source and destination. Obtain the final digest with `az acr repository show -n "$ACR" --image "sqlobserver/mcp-gateway:$RELEASE" --query digest -o tsv`. Check it against the reviewed release manifest. The gateway deployment uses the manifest digest. Allow time for AcrPull to propagate.
3. Complete the Entra setup below, configure target grants and prepare the upstream path. For a private issuing CA place the reviewed PEM trust bundle in the gateway vault as a string secret, then set `caBundleSecretName` and `caBundleSecretVersion`. Include the private CA certificates needed by the upstream and any private OTLP endpoint. Keep the PEM text within Key Vault's 25 KB secret limit. The app projects the bundle as a trust file and retains the image's public CA directory for Entra and public services. Rotating a version requires a gateway update and verification. The gateway also checks certificate revocation. Permit DNS and egress from the Container Apps subnet to the certificate issuer's published revocation endpoints (often HTTP port 80 for signed CRLs). The upstream SAN must match `Gateway:UpstreamUrl`. The local setup-only Server certificate has no revocation distribution point; use a site-issued Server certificate with reachable revocation information.
4. Rebuild the parameter file with the final digest or pass the override. The following command provisions the first revision.

```sh
az deployment group create -g "$AZURE_RESOURCE_GROUP" -n sqlobserver-gateway \
  --template-file /tmp/sqlobserver.template.json \
  --parameters @/tmp/sqlobserver.params.json imageDigest="$MCP_IMAGE_DIGEST" provisionGateway=true
FQDN=$(az deployment group show -g "$AZURE_RESOURCE_GROUP" -n sqlobserver-gateway \
  --query properties.outputs.gatewayFqdn.value -o tsv)
curl --fail --max-time 10 "https://$FQDN/health/live"
curl --fail --max-time 15 "https://$FQDN/health/ready"
```

Run the probes from the intended caller network. The gateway advertises its canonical ACA HTTPS URL to OAuth discovery clients. Set `publicEndpoint` to a custom HTTPS gateway URL including `/mcp` when using a custom domain. The infrastructure sets `Gateway__TlsTerminatedAtIngress=true` only for the ACA container behind its HTTPS-only ingress. Restrict ingress to expected networks. Public ingress requires an external environment plus explicit `externalIngress=true`. Supply `allowedIngressCidrs` for permitted client IPv4 ranges.

## Configure identities

Use single-tenant v2 access tokens and separate web, server API and gateway app registrations. Consent the gateway delegated `Mcp.Read` scope on the server app for user calls. Client applications request `Mcp.Invoke` on the gateway. Bind users or groups to the required target IDs on the server. For unattended clients, enable the `idtyp` optional access-token claim, grant the client the gateway `Mcp.Invoke` application role, grant **only the gateway UAMI** the server `Mcp.Forward` application role, and enroll each calling service principal under `ForwardedApplicationObjectId`. The caller identity remains distinct from the gateway service identity. [Server registration and binding reference](entra-authentication.md)

Configure a federated identity credential on the **gateway application registration** to trust its user-assigned managed identity. Use the tenant's exact v2 issuer, the UAMI **principal ID** as subject, and `api://AzureADTokenExchange` as audience. Record both principal and client IDs from the foundation deployment. The server needs the gateway application ID, UAMI client ID and UAMI principal ID. The following example assumes Azure public cloud and a UAMI in the same tenant. Only create the credential if an equivalent credential does not already exist.

```sh
TENANT=$(az account show --query tenantId -o tsv)
MI_PRINCIPAL=$(az deployment group show -g "$AZURE_RESOURCE_GROUP" -n sqlobserver-foundation \
  --query properties.outputs.identityPrincipalId.value -o tsv)
jq -n --arg issuer "https://login.microsoftonline.com/$TENANT/v2.0" --arg subject "$MI_PRINCIPAL" \
  '{name:"sqlobserver-gateway-mi",issuer:$issuer,subject:$subject,audiences:["api://AzureADTokenExchange"]}' \
  > /tmp/sqlobserver-federation.json
az ad app federated-credential create --id "$GATEWAY_CLIENT_ID" --parameters @/tmp/sqlobserver-federation.json
```

The managed identity uses this trust to authenticate the confidential gateway during the delegated on-behalf-of exchange. Keep the GitHub deployment federated identity separate from this runtime identity. For GitHub Actions, restrict the deployment identity's federated subject to the protected production environment and use the deployment workflow's documented repository variables. Directory registration, consent and role assignment must be completed in the target tenant for runtime qualification.

After pinning the gateway client ID on SqlObserver.Server, check the server deployment setting `SqlObserver__AzureMcp__AllowGateway`. It defaults to true for a configured Entra gateway; false prevents remote admission on that replica. Keep it consistent across all server replicas. Then sign in as a global SecurityAdministrator, open **Servers → Azure MCP integration**, and select **Enable remote MCP access**. Migration 0383 initializes the repository setting as disabled. [Gateway admission and diagnostics](gateway-diagnostics.md)

## Operations and rollback

Resource CPU and memory must form a valid Consumption pair, e.g. 0.5 vCPU / 1Gi. Keep `maxReplicas >= minReplicas`. One warm replica is the default. The gateway does not require a mounted database, target collections, or repository credentials. Configure outbound TCP 443 and DNS for Entra discovery and token acquisition, registry pulls, the optional vault and private OTLP exporter. Permit only the chosen upstream host/port through the application network. Keep the ingress and upstream certificates current.

A new environment routes console and system logs to Log Analytics through Azure Monitor diagnostics. Monitor revision readiness, CPU, memory, restarts and HTTP failures in Azure Monitor. To export gateway traces and meters, supply `otlpEndpoint` for your trusted collector and configure its Azure Monitor/Application Insights exporter separately. Restrict log access and retention. Application Insights provisioning and dashboard configuration are site-specific.

Use an Entra-capable MCP client to initialize, list tools, read one allowed target, test one denied target and inspect both server and gateway audit records. Also test a token with a different audience, unauthorized app, interrupted upstream, recovery and two callers with disjoint grants. Record revision name, image digest and correlation IDs. Keep tokens out of the evidence. Cloud identity, live Foundry compatibility, NSGs and revision traffic transitions require an authorized Azure environment.

Before updating, record the active revision and release parameters. ACA multiple-revision mode allows a traffic rollback from a reachable operator workstation.

```sh
az containerapp revision list -g "$AZURE_RESOURCE_GROUP" -n "$APP" -o table
az containerapp revision activate -g "$AZURE_RESOURCE_GROUP" -n "$APP" --revision "$LAST_GOOD_REVISION"
az containerapp ingress traffic set -g "$AZURE_RESOURCE_GROUP" -n "$APP" --revision-weight "$LAST_GOOD_REVISION=100"
```

Repeat readiness, identity and target-isolation probes after rollback. Revision traffic switching changes the selected code and revision-scoped config. Restore any shared app configuration, RBAC, DNS, Entra registration, CA/key versions or upstream changes using the matching release evidence. The next template deployment restores its declared latest-revision traffic rule. Coordinate the deployment pipeline before moving traffic. Collection and the Windows STDIO bridge have independent lifecycles.
