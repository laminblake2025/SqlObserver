# Entra authentication on SqlObserver.Server

The default provider is Windows Negotiate. Existing Windows service accounts, SID bindings and local STDIO bridge clients continue to use that mode. The alternative provider is single-tenant Microsoft Entra ID in Azure public cloud. Use an external HTTPS name registered in DNS. The browser and gateway must trust the certificate chain. If a reverse proxy fronts the server, configure validated HTTPS to Kestrel, preserve the public Host for interactive redirects, and restrict permitted hosts. Configure Kestrel TLS directly for an on-premises installation.

## Register applications

An application owner or authorized directory administrator performs the following setup. Tenant consent and application-role assignment may require a tenant administrator. Azure resource RBAC alone does not grant these directory permissions.

1. Create a **SqlObserver web** single-tenant confidential application. Add the exact HTTPS web redirect URI ending in `/signin-oidc`. Configure only the authorization-code flow. Issue a short-lived client secret through your secret manager. Optionally assign a web app role or request group object IDs in ID tokens for dashboard RBAC.
2. Create a separate **SqlObserver API** resource registration. In the manifest set `api.requestedAccessTokenVersion` to `2`. Expose delegated scopes `Api.Access` for authorized native API clients and `Mcp.Read` for the gateway. Define application roles `Api.Access` for unattended API clients and `Mcp.Forward` for the gateway managed identity. Enable the optional `idtyp` claim on access tokens. Assign/consent only the individual permissions that each client uses. Group-based API/OBO bindings require group object IDs in **access** tokens. Object IDs of service principals come from Enterprise Applications in this tenant.
3. Create a distinct **MCP gateway** confidential API registration with v2 access tokens. Expose `Mcp.Invoke` as a delegated scope and an application role, and enable the optional `idtyp` access-token claim. Assign these to approved MCP clients. For delegated OBO, grant the gateway delegated `Mcp.Read` on SqlObserver API with administrator consent and configure its managed identity federated credential. Grant `Mcp.Forward` on SqlObserver API to the managed identity only for app-only forwarding. The gateway identity does not need SqlObserver administrative roles, SQL logins or repository credentials.
4. Configure at least one bounded application binding for each authorized reader, operator or administrator. A forwarded unattended application needs a separate explicit enrollment even if it can already use another API. Use target IDs from the destination repository. Review the security implications of `AllTargets: true` before using it.

## Server configuration

The following is an `appsettings.Production.json` fragment. Replace every placeholder. Each registration identifier is a GUID. `Audience` is the **server API application's client ID**, which Entra emits as the v2 token's `aud`. The optional gateway settings may all be omitted for installations without remote MCP. A delegated-only gateway needs only `GatewayClientId`.

```json
{
  "SqlObserver": {
    "Authentication": { "Provider": "Entra" },
    "Entra": {
      "TenantId": "<directory-tenant-guid>",
      "ClientId": "<web-application-client-guid>",
      "ClientSecretFile": "/run/secrets/entra-web-client-secret",
      "Audience": "<server-api-application-client-guid>",
      "GatewayClientId": "<gateway-application-client-guid>",
      "GatewayIdentityClientId": "<gateway-managed-identity-client-guid>",
      "GatewayIdentityObjectId": "<gateway-managed-identity-principal-guid>",
      "Bindings": [
        { "GroupId": "<group-object-guid>", "Roles": ["Viewer"], "TargetIds": ["<target-guid>"] },
        { "AppRole": "SqlObserver.Operator", "Roles": ["Operator"], "TargetIds": ["<target-guid>"] },
        { "ForwardedApplicationObjectId": "<approved-caller-service-principal-guid>", "Roles": ["Viewer"], "TargetIds": ["<target-guid>"] }
      ],
      "DisabledObjectIds": []
    },
    "DataProtection": {
      "KeyRingDirectory": "/var/lib/sqlobserver/keys",
      "CertificateFile": "/run/secrets/data_protection.crt",
      "PrivateKeyFile": "/run/secrets/data_protection.key"
    }
  }
}
```

Exactly one selector is allowed on each binding. `ObjectId` selects a user/service principal in a directly validated token. `ForwardedApplicationObjectId` applies only after the gateway managed identity proves its tenant, client ID, object ID and forwarding role. `AppRole` selects a role value in the validated web/API token. Give roles with the same name equivalent meaning across web and API registrations. Do not map general transport permissions such as `Api.Access` or `Mcp.Read` to administrative application grants. Omitted groups in an overage token grant no group access. For those users, prefer narrowly assigned app roles or object bindings.

The double-underscore .NET environment spelling mirrors the JSON path, e.g. `SqlObserver__Authentication__Provider` and `SqlObserver__Entra__TenantId`. Prefer a mounted file for `ClientSecretFile`; alternatively supply `SqlObserver__Entra__ClientSecret` through the platform secret provider. Do not configure both. Restrict the source, directory, and mounts to the server account. Restart replicas after configuration changes; perform rolling replacement within the credential overlap period. Place revoked object IDs in `DisabledObjectIds` to deny application grants independently of an issued token's remaining lifetime. The existing alert responder roster's `Sid` is the stable `actorSid` recorded by SqlObserver for that tenant user. Disabled Entra object IDs also suppress these responders from assignment. In a suspected compromise also revoke grants at the provider, remove the affected binding and investigate audit records.

## TLS, keys and recovery

Load certificates from PEM or Kestrel configuration according to the deployment. Allow outbound HTTPS (443) from the web host to tenant OIDC discovery, JWKS and token endpoints at `login.microsoftonline.com`, and from browsers to their tenant sign-in services. Server-to-gateway MCP traffic uses the gateway's configured network topology. There is no need for PostgreSQL to accept connections from the gateway.

If configuring `SqlObserver:DataProtection`, supply all three paths. The certificate and corresponding RSA private key protect the persistent ASP.NET Core key ring. A private persistent filesystem is required for the ring, with write permission restricted to the server. Share the ring and wrapping certificate among load-balanced web replicas. Keep the wrapping key in a separate encrypted backup or secret manager. Ring recovery preserves authenticated tickets and protected cursors. Restoring the database alone cannot recover protected application keys.

To rotate the wrapping certificate, distribute the old certificate and private key in `SqlObserver:DataProtection:PreviousCertificates:0:{CertificateFile,PrivateKeyFile}` to every replica and set the new active paths. New ring keys are wrapped by the new certificate. Retain previous wrapping keys for any protected data, past backups or unexpired tickets that still depend on them. In mixed replicas, make the new wrapping key available for decryption on all replicas before making it active. Remove old keys only after testing restoration and expiry. Keep Windows DPAPI backups and platform credential recovery procedures separately.

## Verify and roll back

At the browser, open the dashboard over HTTPS, complete tenant sign-in, and verify that a target inside the user's scope loads and an outside target is denied. A browser session expires with its ID token and requires a new sign-in. For service requests use a tenant-issued **server API** access token and send it in the HTTPS Authorization header. App-only API clients require `idtyp=app` and `Api.Access`. MCP clients instead request the gateway audience. Use a client that supports the deployment's authentication flow. Test audience, tenant, expired-token, missing-role and cross-target denial before enabling external ingress. Never include token values in log-based acceptance evidence.

To roll back the identity configuration on a Windows domain deployment, restore its previous `SqlObserver:Authentication:Provider=Windows`, site TLS configuration and SID bindings, restart, and verify access with a domain principal. Entra identities and Windows SIDs generate separate audit actors. Switching providers does not transfer application permissions. On Linux, qualify Kerberos and the AD group claim mapping for your environment before choosing Negotiate.

The offline HTTP contract suite uses a local signing key and simulated metadata/identity provider. Live tenant consent, interactive Conditional Access, managed-identity token acquisition, OBO and production directory group claims require the actual tenant.

Before the first remote invocation, a global SecurityAdministrator must enable remote MCP access on the Servers page. The repository admission setting starts disabled. [Gateway admission and diagnostics](gateway-diagnostics.md)
