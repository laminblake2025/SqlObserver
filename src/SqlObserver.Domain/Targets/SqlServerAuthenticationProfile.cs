namespace SqlObserver.Domain.Targets;

/// <summary>Operator configuration that pins an alternate target identity to one GUID, DNS name and port.</summary>
public sealed class SqlServerAuthenticationProfile
{
    public const string ConfigurationSection = "SqlObserver:SqlServerAuthenticationProfiles";

    public SqlServerAuthenticationProfile(Guid targetId, string host, int tcpPort, SqlServerAuthenticationMode mode, string? userId = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(targetId, Guid.Empty);
        _ = new SqlServerEndpoint(new SqlServerHostName(host), tcpPort: tcpPort);
        if (mode is not (SqlServerAuthenticationMode.SqlPassword or SqlServerAuthenticationMode.EntraManagedIdentity
            or SqlServerAuthenticationMode.EntraWorkloadIdentity))
            throw new ArgumentException("Invalid target authentication mode.", nameof(mode));
        if (mode == SqlServerAuthenticationMode.SqlPassword)
        {
            if (string.IsNullOrWhiteSpace(userId) || userId.Length > 128 || userId.Any(char.IsControl))
                throw new ArgumentException("SQL login name is invalid.", nameof(userId));
        }
        else
        {
            if (!host.EndsWith(".database.windows.net", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Entra SQL targets require an Azure SQL public-cloud DNS name.", nameof(host));
            if (userId is not null && (!Guid.TryParseExact(userId, "D", out Guid id) || id == Guid.Empty))
                throw new ArgumentException("Azure identity client ID is invalid.", nameof(userId));
        }
        TargetId = targetId;
        Host = host;
        TcpPort = tcpPort;
        Mode = mode;
        UserId = userId;
    }

    public Guid TargetId { get; }
    public string Host { get; }
    public int TcpPort { get; }
    public SqlServerAuthenticationMode Mode { get; }
    public string? UserId { get; }

    public void ValidateConnection(SqlServerConnectionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.TrustServerCertificate || policy.Endpoint.TcpPort != TcpPort ||
            !string.Equals(policy.Endpoint.HostName.Value, Host, StringComparison.OrdinalIgnoreCase) ||
            (policy.CertificateHostName is { } certificate && !string.Equals(certificate.Value, Host, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Target does not match its credential binding and TLS policy.");
    }
}
