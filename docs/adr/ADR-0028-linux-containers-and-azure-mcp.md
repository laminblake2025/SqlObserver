# ADR-0028. Linux hosts and remote MCP identity

- Status: Proposed

## Context

An Azure MCP client needs to reach the same read-only tools as a local client. On-premises repository and monitored-target credentials belong inside the SqlObserver deployment. The existing Server owns a stateless Streamable HTTP endpoint, tool definitions, authorization, response bounds and terminal invocation audit.

## Decisions

* Package Server and Collector as separate Linux processes. Keep Windows service registration, the Windows installer and the local STDIO bridge available. Preserve PostgreSQL worker leases and existing migration checksums. Operating a Linux collector does not grant Windows host-observation capability.
* Deploy a separate HTTPS gateway with a single configured upstream. DNS, verified TLS and process identity apply across direct and tunnel routes. Gateway health and execution are independent of the collection schedule.
* Use distinct single-tenant Entra resource applications for the gateway and upstream API. For delegated clients, exchange the gateway token on behalf of the caller. For application callers, accept the original tenant-local object ID at Server only when a validated, specifically bound gateway managed identity authenticates the request. Map that object ID to its own explicit grants. The gateway identity itself receives transport permission.
* Keep tool execution in Server. It binds its authorization context and invokes the existing application services. The collector owns monitored-engine connections. Give the gateway image and revision no repository configuration, database identity, SQL permissions or SQL egress.
* Keep audit evidence close to each decision. The gateway records transport outcomes, including edge denials. Server retains its existing durable, fail-closed invocation audit. Treat runtime counters as diagnostics, with process/revision lifetime.
* For sites with outbound-only access, use a constrained reverse TCP forwarding account. Preserve the original Server HTTPS name and certificate through the tunnel. This requires a separately operated forwarding host with a private listener and verified SSH host key.
* Configure gateway endpoints through version-controlled deployment settings. A global SecurityAdministrator may inspect diagnostics and run a bounded connection test. The request body cannot supply an outbound destination.

## Qualification

The default container build pins Microsoft's .NET 10 SDK and Azure Linux 3 ASP.NET Core runtime indexes. Apply signed runtime updates during the image build. Verify the final native package database and the published .NET dependencies against the scan and SBOM. Known upstream findings keep promotion blocked even if the vendor feed has no entry. Review each replacement package against the supplier’s fixes before updating its release decision. A restricted builder can verify a transferred Linux/amd64 image against the locked config and ordered layer digests. Operators may also select the Bitnami Photon ASP.NET Core runtime. Both paths reuse the same locked application builds and entrypoints. Record the publisher, image identity, OS package inventory and vulnerability scan for the deployed variant. [Microsoft image transfer](../deployment/prefetched-vendor-images.md) · [Photon profile and publisher support](../deployment/photon-runtime.md)

Apply the existing milestone and release gates to Windows deployments. Assess each Linux target capability independently. Local transport and signed-token tests do not establish a particular tenant's federation, DNS, firewall, role assignments or certificate lifecycle. See the [acceptance report](../deployment/container-acceptance.md).
