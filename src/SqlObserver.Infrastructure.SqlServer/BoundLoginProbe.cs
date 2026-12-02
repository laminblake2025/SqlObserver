using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlObserver.Application.Ports;
using SqlObserver.Domain.Capabilities;
using SqlObserver.Domain.Targets;

namespace SqlObserver.Infrastructure.SqlServer;

/// <summary>The same fixed probe admits an enrolled target and rechecks its physical capture session.</summary>
internal sealed record BoundLoginProbe(SqlServerIdentity Identity, SqlServerAuthenticationScheme Scheme,
    bool Encrypted, bool IsSysAdmin, bool Granted, int EvidenceBytes)
{
    private static readonly string Query = LoadQuery();

    internal static string LoadQuery()
    {
        const string digest = "3c5f26be0163809c629878038f5d18188e2053110027d8ce89914a63ce72c73d";
        string manifest = ReadResource("SqlObserver.BoundLoginManifest.json");
        Verify(manifest, digest);
        using var json = JsonDocument.Parse(manifest);
        var assets = json.RootElement.GetProperty("queries");
        string query = ReadResource("SqlObserver.BoundLogin.sql");
        Verify(query, assets.GetProperty("activity.live.bound-login.v1.sql").GetString()!);
        Verify(ReadResource("SqlObserver.LiveActivity.sql"), assets.GetProperty("activity.live.v1.sql").GetString()!);
        return query;
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(BoundLoginProbe).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("Missing bound-login contract asset.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static void Verify(string text, string expected)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))) != expected)
            throw new InvalidDataException("Invalid bound-login contract asset.");
    }

    internal static async Task<BoundLoginProbe> ReadAsync(SqlConnection connection, CancellationToken token)
    {
        await using var command = new SqlCommand(Query, connection) { CommandTimeout = 5 };
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
            throw new InvalidDataException("Missing target login evidence.");
        string version = reader.GetString(0);
        string edition = reader.GetString(1);
        int engineEdition = reader.GetInt32(2);
        string separator = reader.GetString(3);
        string scheme = reader.GetString(4);
        string transport = reader.GetString(5);
        bool sysAdmin = reader.GetBoolean(6), granted = reader.GetBoolean(7);
        if (!System.Version.TryParse(version, out var parsed) || parsed.Build < 0 ||
            await reader.ReadAsync(token).ConfigureAwait(false))
            throw new InvalidDataException("Invalid target login evidence.");
        var identity = new SqlServerIdentity(new SqlServerVersion(parsed.Major, parsed.Minor, parsed.Build, Math.Max(0, parsed.Revision)),
            new SqlServerEditionName(edition), SqlServerCapabilityDiscoveryPort.ParseEngineEdition(engineEdition),
            separator switch
            {
                "\\" => SqlServerPlatform.Windows,
                "/" => SqlServerPlatform.Linux,
                // SQL Server 2016 predates PathSeparator and ships on Windows only.
                "?" when parsed.Major == 13 && engineEdition is 2 or 3 or 4 => SqlServerPlatform.Windows,
                _ => SqlServerPlatform.Other,
            });
        // The product's factory accepts only verified TLS, checks the bound DNS name and forces TCP.
        var authentication = string.Equals(scheme, "FEDAUTH", StringComparison.OrdinalIgnoreCase)
            ? SqlServerAuthenticationScheme.Federated : SqlServerCapabilityDiscoveryPort.ParseAuthenticationScheme(scheme);
        return new(identity, authentication,
            string.Equals(transport, "TCP", StringComparison.OrdinalIgnoreCase), sysAdmin, granted,
            6 + Encoding.Unicode.GetByteCount(version + edition + separator + scheme + transport));
    }

    internal (CapabilityDiscoveryOutcome Outcome, CapabilityDiscoveryReason Reason) Classify(SqlServerAuthenticationMode mode) =>
        BoundLoginDiscovery.Classify(mode, Identity, Scheme, Encrypted, IsSysAdmin, Granted);

    internal CapabilityProfile CreateProfile(CapabilityDiscoveryRequest request, DateTimeOffset now, TimeSpan duration)
    {
        var (outcome, reason) = Classify(request.ConnectionPolicy.AuthenticationMode);
        bool available = outcome == CapabilityDiscoveryOutcome.Supported;
        return new CapabilityProfile(request.TargetId, request.TargetRevision, new CollectorId("capability.connection"),
            BoundLoginDiscovery.Version, BoundLoginDiscovery.Version, Identity, outcome, reason, Scheme, Encrypted, IsSysAdmin,
            [new CapabilityEvidence(new CapabilityId(BoundLoginDiscovery.Capability),
                available ? CapabilityAvailability.Available : CapabilityAvailability.Unavailable,
                available ? CapabilityEvidenceReason.Verified : CapabilityEvidenceReason.ProbeUnavailable)],
            [new PermissionEvidence(new SqlServerPermissionId(BoundLoginDiscovery.Permission(Identity.Version.Major)), PermissionEvidenceScope.Server,
                Granted ? PermissionEvidenceOutcome.Granted : PermissionEvidenceOutcome.Denied)],
            duration, EvidenceBytes, now, now.AddTicks(request.RefreshInterval.Value.Ticks / 10 * 10));
    }
}
