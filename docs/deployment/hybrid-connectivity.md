# Connect the gateway to SqlObserver.Server

For every topology, configure one administrator-owned HTTPS URL ending in `/mcp` and ensure the gateway trusts its issuing CA and validates its DNS name. Keep PostgreSQL and SQL Server firewalls closed to the gateway and connectivity agent. The gateway performs the Entra token exchange before forwarding over this path. An upstream connectivity outage leaves the collector and the server's other functions independent. [Azure deployment and identity configuration](azure-mcp.md)

| Topology | Routing and name resolution | Allowed connections |
| --- | --- | --- |
| A. On-premises with VPN or ExpressRoute | Use a VNet-integrated ACA environment. Advertise the server subnet in both directions. Link/forward the private server DNS zone. | Gateway subnet to the single server TLS port, e.g. TCP 8443. Return traffic uses the private route. |
| B. Outbound-only on premises | Run the connector below and point the gateway's private upstream DNS name at the jump host's private NIC address. | On-premises connector opens outbound SSH to a restricted Azure Linux jump host and local TLS to SqlObserver.Server. ACA connects to the jump host's private forwarded port. |
| C. Both services in Azure | Use peered/connected VNets or an internal Container Apps service, with private DNS for the server name and certificate. | Permit the gateway subnet/application path to the server's HTTPS ingress. The server and collector alone receive their own repository grants. |
| D. Explicit public HTTPS | Set the upstream URL to a publicly trusted server TLS ingress. Reserve predictable gateway egress, e.g. a NAT gateway on a supported VNet-integrated environment. | Allow that egress address at the server firewall/ingress and apply API rate limits. Permit intended clients at the gateway ingress. Budget NAT and public endpoints explicitly. |

## Outbound-only connector

This implementation uses an authenticated, pinned OpenSSH reverse TCP forward. The connection carries TLS bytes, including streaming HTTP, without terminating client-to-server TLS on the jump host. It works independently of App Service Hybrid Connections and Azure Relay. Choose this mode where outbound SSH to an explicitly approved destination is allowed. An organization requiring an HTTP proxy or Azure Relay service tag must qualify a corresponding transport separately. The template provisions the gateway VNet; supply and operate the jump host and its network policy separately.

1. Prepare a hardened Linux jump host with OpenSSH, a stable private IPv4 address reachable from the gateway, and an SSH endpoint reachable **outbound** from the on-premises network. A controlled public endpoint on the Azure side is possible. Deny every other source to the SSH port in the NSG and host firewall. A client restricted to port 443 can use an SSH listener on a dedicated address/443 when the network owner permits SSH there. This is an SSH connection, so an outbound HTTPS-only inspecting proxy cannot carry it.
2. Give the connector its own SSH account and Ed25519 client key. Disable password and interactive access for this account. Keep the private key on the on-premises host. Obtain the server's **public SSH host key** fingerprint out of band from the jump host administrator, verify it, and create a `known_hosts` entry using the exact SSH connection hostname and port. For a non-default port use `[hostname]:port ssh-ed25519 PUBLICKEY`. An unauthenticated network key scan alone is insufficient.
3. Use a narrow server policy. The following example uses the jump host private address `10.72.4.10` and a private unprivileged port `8443`. Substitute your real binding on both ends. Use a dedicated host or SSH listener if site-wide settings would conflict. Add the following at the end of `sshd_config`, validate with `sshd -t` and verify the effective settings with `sshd -T -C user=sqlobserver_tunnel,host=jump.example,addr=CLIENT_IP`. Reload using the jump host's usual administrative channel.

```
Match User sqlobserver_tunnel
    AuthenticationMethods publickey
    PubkeyAuthentication yes
    PasswordAuthentication no
    KbdInteractiveAuthentication no
    AllowTcpForwarding remote
    AllowStreamLocalForwarding no
    GatewayPorts clientspecified
    PermitListen 10.72.4.10:8443
    PermitTunnel no
    PermitTTY no
    AllowAgentForwarding no
    X11Forwarding no
    MaxSessions 0
```

Install a restricted authorized key for that account. Replace the placeholders with the connector's actual approved egress CIDR and public key.

```
from="ON_PREMISES_EGRESS_CIDR",restrict,port-forwarding,permitlisten="10.72.4.10:8443" ssh-ed25519 CLIENT_PUBLIC_KEY
```

4. Permit the ACA subnet to the jump host's **private** address on TCP 8443. Deny all other sources to the forwarded port, including public and peered sources unless separately authorized. Azure maps a VM's public IP to its private NIC, so a private bind alone cannot provide this boundary. Do not add a public load balancer rule or a broad inbound NSG rule for 8443. The accessible SSH port and forwarded port require separate rules. Keep the host patched, rotate host and client keys, and record approval for each connector. Anyone controlling the connector process can choose where its SSH key forwards data. Restrict its network egress to the approved Server and jump host, isolate its Docker socket and prevent untrusted changes to its deployment configuration.
5. Set up a private DNS record such as `observer-tunnel.internal.example` pointing to that private NIC. The **SqlObserver.Server** TLS certificate must contain that DNS SAN, and its issuer must be trusted by the gateway. Use `https://observer-tunnel.internal.example:8443/mcp` as the gateway upstream URL. The connector itself dials the fixed service name and port specified below. Requests cannot supply a destination. No SSH credentials, target credentials or repository endpoints belong in the gateway.
6. Start the connector with the production Compose overlay. Give the container UID 1654 read access to both secret files, restrict other access, and store them outside source control and the build context. The connector reads the SSH identity directly from the mounted secret during startup. Restart it after rotating the key or host pin. Ensure the dedicated container network allows outbound SSH. The optional override connects only the server and connector to this additional network.

```sh
export TUNNEL_SSH_HOST='jump.example'
export TUNNEL_SSH_USER='sqlobserver_tunnel'
export TUNNEL_SSH_PORT=22
export TUNNEL_PRIVATE_IP='10.72.4.10'
export TUNNEL_PRIVATE_PORT=8443
export TUNNEL_SSH_KEY_FILE='/secure/sqlobserver/tunnel_key'
export TUNNEL_HOSTS_FILE='/secure/sqlobserver/known_hosts'
export TUNNEL_UPSTREAM_HOST='sqlobserver-server'
export TUNNEL_UPSTREAM_PORT=8443
docker compose --env-file ./deploy/docker/secrets/compose.env -f docker-compose.production.yml \
  -f deploy/docker/connectivity.compose.yml --profile tunnel up -d --build
```

The image contains a static Go binary built with the digest-pinned Go SDK and checksum-verified Go SSH library. It requires no package manager, shell or SSH client executable. A build behind a TLS-inspecting proxy can pass a combined public CA PEM bundle with `docker build --secret id=build-ca,src=/path/to/build-ca-bundle.pem -f src/SqlObserver.Connectivity/Dockerfile -t sqlobserver/connectivity:release .`. The module download step mounts that bundle transiently. Supply the resulting image in your deployment or configure the corresponding Compose build secret.

The connector has no published Docker ports. It accepts forwarded channels from its authenticated SSH connection and opens a TCP stream to the configured local server for each one. It permits at most `TUNNEL_MAX_CONNECTIONS` (default 16, range 1–256) active local connections to the one server. `TUNNEL_CONNECT_TIMEOUT_SECONDS` bounds connection setup (default 10, range 1–60). `TUNNEL_CONNECTION_LIFETIME_SECONDS` bounds each forwarded stream (default 300, range 10–3600). Keep that value above the gateway's request deadline. The process uses SSH keepalives and reconnects with jittered exponential backoff up to 60 seconds. The gateway can open new requests after reconnection. Interrupted requests are not replayed. A single forward owns each remote binding. Multiple connectors require distinct remote bindings and a separately validated failover mechanism.

The container's health check reports whether SSH authenticated, the remote port bind succeeded and the session is alive. Test TLS and server readiness separately through the gateway. Inspect `docker compose ... logs sqlobserver-connectivity` for `forward_ready`, `ssh_reconnecting` and `connection_limit`. For an offline forward, verify the pinned key and permissions, both egress allowlists, the private bind address, remote PermitListen policy, and whether another session owns that port. For a healthy forward with failing upstream readiness, check private DNS, the server TLS certificate names/chain, on-premises server port, service startup and database readiness.

The local Linux integration test builds the connector with the Go version in its go.mod and starts an ephemeral OpenSSH server, a TLS upstream and the actual connector. It accepts CONNECTOR_BINARY to exercise an existing build. The fixture needs Python, procps, OpenSSL, OpenSSH server and ssh-keygen. It checks a synthetic MCP-shaped HTTPS exchange and streamed response, client TLS validation, host-key mismatch, disallowed forward binding, connection bounds, reconnection and graceful termination.

```sh
python3 tests/connectivity/test_tunnel.py
```

A site acceptance test additionally needs its actual firewall and DNS policy, ACA environment, Entra tokens and registered server. With on-premises ingress blocked, perform MCP initialization, discovery and an authorized read, then interrupt outbound SSH and repeat after recovery. Verify a denied target and inspect audit correlation. Confirm from a disallowed source that the private forwarded port cannot be reached.
