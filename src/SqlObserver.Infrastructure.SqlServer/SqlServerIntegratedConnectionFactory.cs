using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using SqlObserver.Domain.Targets;

namespace SqlObserver.Infrastructure.SqlServer;

internal interface ISqlServerConnectionFactory
{
    ValueTask<SqlConnection> OpenConnectionAsync(
        SqlServerConnectionPolicy policy,
        CancellationToken cancellationToken);
}

/// <summary>Builds the product-owned target connection policy.</summary>
internal sealed class SqlServerIntegratedConnectionFactory : ISqlServerConnectionFactory
{
    internal const string ApplicationName = "SqlObserver.CapabilityDiscovery";
    internal const string CollectionApplicationName = "SqlObserver.CollectionEngine";

    private readonly string _applicationName;

    public SqlServerIntegratedConnectionFactory()
        : this(ApplicationName)
    {
    }

    internal SqlServerIntegratedConnectionFactory(string applicationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        _applicationName = applicationName;
    }

    public async ValueTask<SqlConnection> OpenConnectionAsync(
        SqlServerConnectionPolicy policy,
        CancellationToken cancellationToken)
    {
        SqlConnection connection = CreateConnection(policy, _applicationName);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static SqlConnection CreateConnection(SqlServerConnectionPolicy policy) =>
        CreateConnection(policy, ApplicationName);

    internal static SqlConnection CreateConnection(
        SqlServerConnectionPolicy policy,
        string applicationName)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);

        SqlServerEndpoint endpoint = policy.Endpoint;
        string dataSource = endpoint switch
        {
            { InstanceName: not null, TcpPort: null } =>
                string.Concat(endpoint.HostName.Value, "\\", endpoint.InstanceName.Value),
            { InstanceName: null, TcpPort: not null } => string.Create(
                CultureInfo.InvariantCulture,
                $"tcp:{endpoint.HostName.Value},{endpoint.TcpPort.Value}"),
            _ => throw new InvalidOperationException(
                "A SQL Server endpoint must contain exactly one routing selector."),
        };

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = "master",
            MultiSubnetFailover = endpoint.TcpPort is not null,
            ApplicationIntent = ApplicationIntent.ReadWrite,
            IntegratedSecurity = policy.AuthenticationMode == SqlServerAuthenticationMode.WindowsIntegrated,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = policy.TrustServerCertificate,
            ApplicationName = applicationName,
            ConnectTimeout = Math.Min(
                SqlServerCapabilityAssetCatalog.ConnectTimeoutSeconds,
                checked((int)Math.Floor(policy.ConnectTimeout.Value.TotalSeconds))),
            PersistSecurityInfo = false,
            MultipleActiveResultSets = false,
            Enlist = false,
            Pooling = true,
        };

        if (policy.CertificateHostName is not null)
        {
            builder.HostNameInCertificate = policy.CertificateHostName.Value;
        }

        if (policy.Profile is not { } profile)
            return new SqlConnection(builder.ConnectionString);

        profile.ValidateConnection(policy);
        if (profile.Mode == SqlServerAuthenticationMode.SqlPassword)
        {
            if (!OperatingSystem.IsLinux())
                throw new InvalidOperationException("Mounted SQL credentials require a Linux collector.");
            // SqlClient pools by SqlCredential object identity. Read fresh credentials for rotation
            // and avoid creating an unbounded number of pools.
            builder.Pooling = false;
            string directory = Environment.GetEnvironmentVariable("SQLOBSERVER_TARGET_SECRET_DIRECTORY") ?? "/run/secrets/sqlobserver-targets";
            return new SqlConnection(builder.ConnectionString, ReadSqlLogin(profile, directory));
        }

        builder.Authentication = profile.Mode switch
        {
            SqlServerAuthenticationMode.EntraManagedIdentity => SqlAuthenticationMethod.ActiveDirectoryManagedIdentity,
            SqlServerAuthenticationMode.EntraWorkloadIdentity => SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity,
            _ => throw new InvalidOperationException("Unsupported Azure SQL authentication mode."),
        };
        if (profile.UserId is not null)
            builder.UserID = profile.UserId;
        return new SqlConnection(builder.ConnectionString);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal static SqlCredential ReadSqlLogin(SqlServerAuthenticationProfile profile, string directory)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("SQL credential directory requires an absolute path.");
        string path = Path.Combine(directory, profile.TargetId.ToString("D") + ".password");
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("SQL credential must be a directly mounted file.");
        using var input = File.OpenRead(path);
        UnixFileMode mode = File.GetUnixFileMode(input.SafeFileHandle);
        if (input.Length is <= 0 or > 512 || (mode != UnixFileMode.UserRead && mode != (UnixFileMode.UserRead | UnixFileMode.GroupRead)))
            throw new InvalidOperationException("SQL credential requires a bounded file with mode 0400 or 0440.");
        byte[] bytes = new byte[(int)input.Length];
        Span<char> characters = stackalloc char[512];
        try
        {
            input.ReadExactly(bytes);
            int length = new UTF8Encoding(false, true).GetChars(bytes, characters);
            if (length is < 1 or > 128 || characters[..length].ContainsAny('\0', '\r', '\n'))
                throw new InvalidOperationException("SQL credential has an invalid length or format.");
            var password = new SecureString();
            foreach (char c in characters[..length]) password.AppendChar(c);
            password.MakeReadOnly();
            return new SqlCredential(profile.UserId!, password);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            characters.Clear();
        }
    }
}
