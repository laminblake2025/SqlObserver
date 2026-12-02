using SqlObserver.Domain.Capabilities;
using SqlObserver.Domain.Targets;
using SqlObserver.Infrastructure.SqlServer;

namespace SqlObserver.UnitTests;

public sealed class BoundLoginDiscoveryTests
{
    [Fact]
    public void AlternateContractVerifiesBothEmbeddedSqlAssets() =>
        Assert.Contains("IS_SRVROLEMEMBER", BoundLoginProbe.LoadQuery(), StringComparison.Ordinal);

    [Theory]
    [InlineData(SqlServerAuthenticationMode.SqlPassword, SqlServerAuthenticationScheme.SqlAuthentication, true, false, true, CapabilityDiscoveryReason.Verified)]
    [InlineData(SqlServerAuthenticationMode.EntraManagedIdentity, SqlServerAuthenticationScheme.Federated, true, false, true, CapabilityDiscoveryReason.Verified)]
    [InlineData(SqlServerAuthenticationMode.EntraWorkloadIdentity, SqlServerAuthenticationScheme.Federated, true, false, true, CapabilityDiscoveryReason.Verified)]
    [InlineData(SqlServerAuthenticationMode.SqlPassword, SqlServerAuthenticationScheme.Kerberos, true, false, true, CapabilityDiscoveryReason.AuthenticationSchemeMismatch)]
    [InlineData(SqlServerAuthenticationMode.EntraManagedIdentity, SqlServerAuthenticationScheme.SqlAuthentication, true, false, true, CapabilityDiscoveryReason.AuthenticationSchemeMismatch)]
    [InlineData(SqlServerAuthenticationMode.SqlPassword, SqlServerAuthenticationScheme.SqlAuthentication, false, false, true, CapabilityDiscoveryReason.TransportNotEncrypted)]
    [InlineData(SqlServerAuthenticationMode.SqlPassword, SqlServerAuthenticationScheme.SqlAuthentication, true, true, true, CapabilityDiscoveryReason.ExcessivePrivilege)]
    [InlineData(SqlServerAuthenticationMode.SqlPassword, SqlServerAuthenticationScheme.SqlAuthentication, true, false, false, CapabilityDiscoveryReason.RequiredPermissionMissing)]
    public void BoundContractRequiresObservedSchemeTlsGrantAndNonSysadmin(SqlServerAuthenticationMode mode,
        SqlServerAuthenticationScheme scheme, bool encrypted, bool sysadmin, bool granted, CapabilityDiscoveryReason reason)
    {
        var identity = new SqlServerIdentity(new SqlServerVersion(16, 0, 1000, 1), new SqlServerEditionName("Enterprise"),
            SqlServerEngineEdition.Enterprise, SqlServerPlatform.Windows);
        var actual = BoundLoginDiscovery.Classify(mode, identity, scheme, encrypted, sysadmin, granted);
        Assert.Equal(reason, actual.Reason);
        Assert.Equal(reason == CapabilityDiscoveryReason.Verified, actual.Outcome == CapabilityDiscoveryOutcome.Supported);
    }
}
