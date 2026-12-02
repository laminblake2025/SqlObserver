# MCP gateway runtime

`SqlObserver.McpGateway` accepts single-tenant Entra v2 bearer tokens and forwards bounded JSON-RPC requests over authenticated HTTPS to one configured SqlObserver.Server. The server's existing stateless MCP SDK processes both the current discovery protocol and its downlevel initialization protocol. The official SDK's JSON and finite SSE responses carry the original schemas and tool results. A client disconnect cancels the upstream operation. The gateway has no repository provider, target driver, database connection string, or local authorization database.

## Configure the container

Build from the repository root with `docker build -f src/SqlObserver.McpGateway/Dockerfile -t sqlobserver/mcp-gateway:local .`. The image uses port 8080 for a TLS-terminating ingress. For direct HTTPS configure an ASP.NET Core Kestrel HTTPS endpoint and mount its certificate. Configure your orchestrator to use the gateway’s HTTP readiness and liveness endpoints.

| Setting | Value |
| --- | --- |
| `Gateway__TenantId` | Directory tenant GUID shared by both APIs and the managed identity |
| `Gateway__ClientId` | Gateway application registration client ID. The v2 token's audience must equal this GUID |
| `Gateway__ManagedIdentityClientId` | Client ID of the user-assigned managed identity attached to the gateway's Azure compute |
| `Gateway__UpstreamUrl` | Exactly one administrative HTTPS URL ending in `/mcp` with a DNS name and optional port. Redirects, cookies, user information, query parameters and fragments are prohibited |
| `Gateway__UpstreamScope` | `api://<server-api-client-id>/Mcp.Read`. App-only calls use the same resource's `.default` scope |
| `Gateway__Path` | Optional literal route, default `/mcp` |
| `Gateway__TlsTerminatedAtIngress` | Default false. Set true only for a network-isolated HTTP listener behind HTTPS-only ingress |
| `Gateway__PublicEndpoint` | Optional canonical gateway HTTPS URL ending in the configured path. Enables OAuth protected-resource metadata and permits same-origin browser requests |
| `Gateway__RequestsPerMinute` | Per-replica admission limit, default 240, range 1–10,000 |
| `Gateway__ConcurrencyLimit` | Simultaneous forwards per replica, default 16, range 1–128 |
| `Gateway__TimeoutSeconds` | Request deadline including body read, token acquisition, upstream response and return, default 30, range 1–120 |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Optional credential-free HTTPS OTLP collector endpoint, subject to SqlObserver's existing export policy |
| `SSL_CERT_FILE` | Optional path to a mounted reviewed PEM CA bundle for private PKI. Include the required public roots. Keep hostname and chain validation enabled and allow reachability to revocation endpoints required by the issuing CA |

A local image can serve liveness and validate access tokens. Authenticated upstream requests require the configured Azure managed identity endpoint. Run full client smoke tests on Azure compute with the attached UAMI. Configure identity bindings before assigning a client access. [Identity setup](entra-authentication.md) · [Azure deployment](azure-mcp.md) · [Connectivity](hybrid-connectivity.md)

On SqlObserver.Server, configure the Entra gateway registration and check `SqlObserver__AzureMcp__AllowGateway`. A false value blocks gateway requests regardless of the stored admission setting. For a permitted deployment, a global SecurityAdministrator must open **Servers → Azure MCP integration** and select **Enable remote MCP access** before the first invocation. [Gateway admission and diagnostics](gateway-diagnostics.md)

## Authenticated calls

For a user session, the client requests `api://<gateway-app-id>/Mcp.Invoke`. The gateway validates the token, obtains a managed-identity client assertion for `api://AzureADTokenExchange`, and exchanges the incoming user assertion at Entra using the on-behalf-of flow. The resulting access token names the server as audience, the gateway as authorized client and the user as actor. Configure consent in advance. The server independently maps that user's object ID, groups or app roles into its existing RBAC.

For an unattended agent, assign its service principal the gateway's `Mcp.Invoke` application role. Request `api://<gateway-app-id>/.default` and configure the optional `idtyp=app` access-token claim. For each forward the gateway obtains a server-audience managed identity token. It sets `X-SqlObserver-Caller-ObjectId` from the validated caller token and discards incoming identity headers. The server authenticates the forwarding identity, requires its `Mcp.Forward` role, and resolves that original object ID against an explicit `ForwardedApplicationObjectId` binding. Protect this UAMI from assignment to any other workload. A principal permitted to acquire tokens for this UAMI can impersonate enrolled application callers.

Clients can supply their access token in the HTTPS Authorization header. Configure remote MCP/Foundry clients to send OAuth bearer authorization to the gateway URL, with the gateway resource/audience and assigned permission. Never put tokens in endpoint URLs, tool arguments, or client logs. With a canonical URL configured, the 401 challenge advertises `/.well-known/oauth-protected-resource/<configured-path>`. Entra app registrations and client consent are provisioned by an administrator. Direct local Windows clients keep their existing STDIO executable and Negotiate endpoint.

## Health and operational evidence

- `GET /health/live` tests the gateway process. `GET /health/ready` performs an unauthenticated HTTPS request to the fixed upstream's `/health/ready`; the check shares a three-second deadline across a maximum of two attempts and coalesces probes for three seconds. A transient transport error or HTTP 408/502/503/504 permits one retry after 100 ms. A successful response establishes transport and upstream readiness. Verify managed-identity permissions separately with an actual MCP call.
- The gateway enforces 65,536 request bytes, a 32-level JSON depth bound, the catalog tool allowlist, approved discovery version and tool names, and a 1 MiB response ceiling before disclosure. Client-supplied URLs or forwarding headers cannot change the destination. POSTs are issued once. After three upstream transport failures the circuit rejects further operations with 503 for exponentially increasing intervals up to one minute. At the end of each interval, one new caller can test recovery. Concurrent callers receive 503 until that test completes. A healthy response closes the circuit. A caller-specific 4xx response also proves the upstream is reachable. Probes and collection run independently.
- Gateway JSON console event 1301 records correlation ID, actor object ID when authenticated, allowlisted method/tool, transport HTTP status and elapsed milliseconds. Compare the server terminal audit for the application-level outcome, including tool errors inside HTTP 200. Correlate using `X-Correlation-ID`. Preserve gateway console logs in the deployment log store and restrict reader and retention access.
- In the `SqlObserver.McpGateway` meter, `sqlobserver.gateway.requests` counts transport responses by status and `sqlobserver.gateway.duration` records their end-to-end latency in milliseconds. `sqlobserver.gateway.upstream.duration` times individual upstream operations, including bounded response reads for MCP. `sqlobserver.gateway.upstream.failures` records their failure reason. Both use the operation labels `mcp` and `readiness`.
- `sqlobserver.gateway.authentication.failures` distinguishes incoming bearer challenges (`client`), failures to acquire a server credential (`token_exchange`) and rejection by the server (`upstream`). `sqlobserver.gateway.circuit.events` counts `open`, `half_open`, `closed` and `rejected`. `sqlobserver.gateway.upstream.retries` counts additional readiness GET attempts. These metric dimensions contain no caller identifiers.
- Distributed traces use `SqlObserver.McpGateway` and `SqlObserver.Mcp` activities tagged with the correlation ID. The server records `sqlobserver.mcp.outcome` only after the terminal audit append succeeds. Azure Monitor receives console logs and replica/container health from ACA. Export OTLP through a trusted site collector for trace/metric retention.

After deployment use an official SDK client to discover the server, compare tools to the release catalog, invoke an authorized read, then attempt an out-of-scope target as a different caller. Confirm the gateway event and server audit in the chosen logging systems. Repeat after intentionally disconnecting and reconnecting the upstream network, and after restoring the previous revision. Record results in the environment's acceptance report.

## Reproduce the offline gateway checks

```sh
dotnet restore tests/SqlObserver.McpGateway.Tests --locked-mode
dotnet test tests/SqlObserver.McpGateway.Tests -c Release --no-restore
```

The two-host fixture runs the official MCP client, gateway middleware, server Entra bearer handler, stateless SDK endpoint, application RBAC and terminal audit with a local signing key and an in-memory audit port. It exercises both protocol revisions, catalog discovery, an authorized read, caller impersonation rejection and out-of-scope target denial. Additional tests cover the Azure.Identity OBO exchange using an in-process token endpoint, unavailable upstreams, reconnect backoff, deadlines, concurrency, URL validation and byte ceilings. Tenant consent, workload federation, CA trust, image startup and Foundry calls in a deployed environment require separate acceptance evidence.

For a Server installed outside the Server image, enable `SqlObserver__EnableContainerProbes=true` to make the fixed upstream readiness check available. Existing Windows installations default to authenticated service status.
