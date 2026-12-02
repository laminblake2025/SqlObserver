using SqlObserver.Domain.Targets;

namespace SqlObserver.Domain.Capabilities;

/// <summary>Version 5 discovery authorizes only the separately leased live-activity sampler.</summary>
public static class BoundLoginDiscovery
{
    public const int Version = 5;
    public const string Capability = "activity.live.bound-login";

    public static (CapabilityDiscoveryOutcome Outcome, CapabilityDiscoveryReason Reason) Classify(
        SqlServerAuthenticationMode mode, SqlServerIdentity identity, SqlServerAuthenticationScheme scheme,
        bool transportEncrypted, bool isSysAdmin, bool granted)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (isSysAdmin) return (CapabilityDiscoveryOutcome.SecurityPolicyRejected, CapabilityDiscoveryReason.ExcessivePrivilege);
        bool matches = mode switch
        {
            SqlServerAuthenticationMode.SqlPassword => scheme == SqlServerAuthenticationScheme.SqlAuthentication,
            SqlServerAuthenticationMode.EntraManagedIdentity or SqlServerAuthenticationMode.EntraWorkloadIdentity =>
                scheme == SqlServerAuthenticationScheme.Federated,
            _ => false,
        };
        if (!matches) return (CapabilityDiscoveryOutcome.SecurityPolicyRejected, CapabilityDiscoveryReason.AuthenticationSchemeMismatch);
        if (!transportEncrypted) return (CapabilityDiscoveryOutcome.SecurityPolicyRejected, CapabilityDiscoveryReason.TransportNotEncrypted);
        if (!SqlServerVersionSupport.IsSupportedMajor(identity.Version.Major))
            return (CapabilityDiscoveryOutcome.Unsupported, CapabilityDiscoveryReason.UnsupportedVersion);
        if (identity.Platform != SqlServerPlatform.Windows)
            return (CapabilityDiscoveryOutcome.Unsupported, CapabilityDiscoveryReason.UnsupportedPlatform);
        if (identity.EngineEdition is not (SqlServerEngineEdition.Standard or SqlServerEngineEdition.Enterprise or
            SqlServerEngineEdition.Express or SqlServerEngineEdition.AzureSqlManagedInstance))
            return (CapabilityDiscoveryOutcome.Unsupported, CapabilityDiscoveryReason.UnsupportedEdition);
        return granted ? (CapabilityDiscoveryOutcome.Supported, CapabilityDiscoveryReason.Verified)
            : (CapabilityDiscoveryOutcome.Degraded, CapabilityDiscoveryReason.RequiredPermissionMissing);
    }

    public static string Permission(int major) => SqlServerVersionSupport.UsesViewServerState(major)
        ? "server.view-state" : "server.view-performance-state";
}
