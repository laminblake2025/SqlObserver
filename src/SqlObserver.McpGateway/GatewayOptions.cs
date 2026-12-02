using SqlObserver.Domain.Deployment;

namespace SqlObserver.McpGateway;

internal sealed record GatewayOptions(Guid TenantId, Guid ClientId, Guid ManagedIdentityClientId, Uri Upstream,
    string UpstreamScope, string Path, bool TlsTerminatedAtIngress, Uri? PublicEndpoint, int TimeoutSeconds,
    int ConcurrencyLimit, int RequestsPerMinute)
{
    internal string Authority => $"https://login.microsoftonline.com/{TenantId:D}/v2.0";
    internal string ServiceScope => UpstreamScope[..UpstreamScope.LastIndexOf('/')] + "/.default";

    internal static GatewayOptions Read(IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection("Gateway");
        Guid Identifier(string key) => Guid.TryParseExact(section[key], "D", out Guid value) && value != Guid.Empty
            ? value : throw new InvalidOperationException($"Gateway:{key} must be a nonempty GUID.");
        int Limit(string key, int fallback, int maximum)
        {
            int value = section.GetValue(key, fallback);
            return value >= 1 && value <= maximum ? value : throw new InvalidOperationException($"Gateway:{key} is out of range.");
        }

        if (!McpEndpointValidator.TryValidate(section["UpstreamUrl"] ?? "", out Uri? upstream) ||
            upstream!.HostNameType != UriHostNameType.Dns || upstream.IsLoopback || upstream.Host.Contains('*'))
            throw new InvalidOperationException("Gateway:UpstreamUrl must be a fixed HTTPS DNS name with path /mcp.");

        string scope = section["UpstreamScope"] ?? "";
        if (!Uri.TryCreate(scope, UriKind.Absolute, out Uri? resource) || resource.Scheme != "api" ||
            !Guid.TryParseExact(resource.Host, "D", out Guid serverId) || serverId == Guid.Empty ||
            scope != $"api://{serverId:D}/Mcp.Read" || serverId == Identifier("ClientId"))
            throw new InvalidOperationException("Gateway:UpstreamScope must identify a distinct API using api://<server-client-id>/Mcp.Read.");

        string path = section["Path"] ?? "/mcp";
        if (path.Length is < 2 or > 100 || path[0] != '/' || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal) ||
            path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
            path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '/' or '_')))
            throw new InvalidOperationException("Gateway:Path must be a literal absolute endpoint path.");

        Uri? external = null;
        if (section["PublicEndpoint"] is { Length: > 0 } url &&
            (!Uri.TryCreate(url, UriKind.Absolute, out external) || external.Scheme != "https" ||
             external.AbsolutePath != path || external.Query.Length != 0 || external.Fragment.Length != 0 || external.UserInfo.Length != 0))
            throw new InvalidOperationException("Gateway:PublicEndpoint must be the canonical HTTPS URL for Gateway:Path.");

        return new(Identifier("TenantId"), Identifier("ClientId"), Identifier("ManagedIdentityClientId"), upstream,
            scope, path, section.GetValue("TlsTerminatedAtIngress", false), external,
            Limit("TimeoutSeconds", 30, 120), Limit("ConcurrencyLimit", 16, 128), Limit("RequestsPerMinute", 240, 10000));
    }
}
