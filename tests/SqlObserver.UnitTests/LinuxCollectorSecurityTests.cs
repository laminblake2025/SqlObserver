using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using SqlObserver.Domain.SensitiveData;
using SqlObserver.Domain.Targets;
using SqlObserver.Infrastructure.SqlServer;
using SqlObserver.Infrastructure.Windows;

namespace SqlObserver.UnitTests;

public sealed class LinuxCollectorSecurityTests
{
    [Fact]
    public async Task MountedKeysSurviveProcessRecreationAndAuthenticateTarget()
    {
        if (!OperatingSystem.IsLinux()) return;
        string directory = Directory.CreateTempSubdirectory().FullName;
        string file = Path.Combine(directory, "key");
        try
        {
            await File.WriteAllBytesAsync(file, RandomNumberGenerator.GetBytes(32));
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
            Guid target = Guid.NewGuid();
            ProtectedSensitivePayload ciphertext;
            using (var writer = new QuerySensitiveContentProtector(null, file))
                ciphertext = (await writer.ProtectAsync(target, SensitivePayloadKind.QueryText, "sample"u8.ToArray(), default))!;
            using var reader = new QuerySensitiveContentProtector(null, file);
            Assert.Equal("sample"u8.ToArray(), await reader.UnprotectAsync(target, ciphertext, default));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => reader.UnprotectAsync(Guid.NewGuid(), ciphertext, default).AsTask());

            using var liveWriter = new LiveActivityProtector(null, file);
            using var liveReader = new LiveActivityProtector(null, file);
            Assert.Equal("sample"u8.ToArray(), liveReader.Unprotect(target, liveWriter.Protect(target, "sample"u8)));

            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.OtherRead);
            Assert.Throws<InvalidOperationException>(() => new QuerySensitiveContentProtector(null, file));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void SqlLoginUsesOnlyRestrictedMountedSecretForItsTarget()
    {
        if (!OperatingSystem.IsLinux()) return;
        string directory = Directory.CreateTempSubdirectory().FullName;
        Guid id = Guid.NewGuid();
        var binding = new SqlServerAuthenticationProfile(id, "db.example.net", 1433, SqlServerAuthenticationMode.SqlPassword, "reader");
        string file = Path.Combine(directory, id.ToString("D") + ".password");
        try
        {
            File.WriteAllText(file, "unit-test-fixture");
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
            SqlCredential login = SqlServerIntegratedConnectionFactory.ReadSqlLogin(binding, directory);
            Assert.Equal("reader", login.UserId);
            Assert.True(login.Password.IsReadOnly());
            Assert.Equal(17, login.Password.Length);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.OtherRead);
            Assert.Throws<InvalidOperationException>(() =>
            {
                if (OperatingSystem.IsLinux())
                    SqlServerIntegratedConnectionFactory.ReadSqlLogin(binding, directory);
            });
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(SqlServerAuthenticationMode.EntraManagedIdentity, SqlAuthenticationMethod.ActiveDirectoryManagedIdentity)]
    [InlineData(SqlServerAuthenticationMode.EntraWorkloadIdentity, SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity)]
    public void AzureSqlUsesSelectedProviderAndRejectsCredentialRedirection(SqlServerAuthenticationMode mode, SqlAuthenticationMethod method)
    {
        const string host = "db.database.windows.net";
        Guid target = Guid.NewGuid();
        var binding = new SqlServerAuthenticationProfile(target, host, 1433, mode, Guid.NewGuid().ToString("D"));
        var policies = new SqlServerCertificateTrustOverrides([], [binding]);
        static SqlServerConnectionPolicy Policy(string name) => new(new SqlServerEndpoint(new SqlServerHostName(name), tcpPort: 1433),
            new SqlServerConnectTimeout(TimeSpan.FromSeconds(5)));
        using var connection = SqlServerIntegratedConnectionFactory.CreateConnection(policies.Apply(target, Policy(host)));
        var options = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Equal(method, options.Authentication);
        Assert.NotNull(SqlAuthenticationProvider.GetProvider(method));
        Assert.False(options.IntegratedSecurity);
        Assert.False(options.TrustServerCertificate);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, options.Encrypt);
        Assert.Throws<InvalidOperationException>(() => SqlServerIntegratedConnectionFactory.CreateConnection(policies.Apply(target, Policy("other.database.windows.net"))));
        Assert.Throws<ArgumentException>(() => new SqlServerCertificateTrustOverrides([new SqlServerCertificateTrustOverride(target, host, 1433)], [binding]));
        Assert.Null(policies.Apply(Guid.NewGuid(), Policy(host)).Profile);
    }
}
