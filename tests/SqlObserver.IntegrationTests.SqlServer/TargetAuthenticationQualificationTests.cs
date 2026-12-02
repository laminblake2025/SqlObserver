using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlObserver.Domain.Targets;
using SqlObserver.Infrastructure.SqlServer;

namespace SqlObserver.IntegrationTests.SqlServer;

public sealed class TargetAuthenticationQualificationTests
{
    [Fact]
    [Trait("Category", "RequiresTargetAuthenticationQualification")]
    public async Task ProductConnectionAuthenticatesWithExpectedIdentitySchemeAndValidatedTls()
    {
        const string variable = "SQLOBSERVER_TARGET_QUALIFICATION_FILE";
        string? path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"Set {variable} to the target profile before running target authentication qualification.");
        }
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        var configuration = document.RootElement;
        Guid target = configuration.GetProperty("TargetId").GetGuid();
        string host = configuration.GetProperty("Host").GetString()!;
        int port = configuration.GetProperty("TcpPort").GetInt32();
        var mode = Enum.Parse<SqlServerAuthenticationMode>(configuration.GetProperty("Mode").GetString()!);
        var policy = new SqlServerConnectionPolicy(new SqlServerEndpoint(new SqlServerHostName(host), tcpPort: port),
            new SqlServerConnectTimeout(TimeSpan.FromSeconds(10)));
        if (mode != SqlServerAuthenticationMode.WindowsIntegrated)
        {
            string? user = configuration.TryGetProperty("UserId", out var value) ? value.GetString() : null;
            var profile = new SqlServerAuthenticationProfile(target, host, port, mode, user);
            policy = new SqlServerCertificateTrustOverrides([], [profile]).Apply(target, policy);
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection = await new SqlServerIntegratedConnectionFactory().OpenConnectionAsync(policy, deadline.Token);
        await using var command = new SqlCommand("""
            SELECT CONVERT(nvarchar(40),CONNECTIONPROPERTY('auth_scheme')),
                   IS_SRVROLEMEMBER('sysadmin')
            """, connection) { CommandTimeout = 3 };
        await using var reader = await command.ExecuteReaderAsync(deadline.Token);
        Assert.True(await reader.ReadAsync(deadline.Token));
        Assert.Equal(mode switch
        {
            SqlServerAuthenticationMode.WindowsIntegrated => "KERBEROS",
            SqlServerAuthenticationMode.SqlPassword => "SQL",
            _ => "FEDAUTH",
        }, reader.GetString(0));
        Assert.Equal(0, reader.GetInt32(1));
        Assert.False(await reader.ReadAsync(deadline.Token));
        await reader.DisposeAsync();
        if (policy.Profile is not null)
        {
            using var protector = new SqlObserver.Infrastructure.Windows.LiveActivityProtector(null);
            var sampler = new SqlServerLiveActivityCollector(protector);
            var result = await sampler.CollectAsync(new(target, 1, policy), deadline.Token);
            Assert.InRange(result.Rows.Count, 0, 512);
            Assert.Empty(result.Payloads);
        }
    }
}
