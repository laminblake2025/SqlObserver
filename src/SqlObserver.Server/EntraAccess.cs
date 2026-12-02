using System.Buffers.Binary;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using SqlObserver.Domain.Auditing;
using SqlObserver.Domain.Authorization;
using SqlObserver.Domain.Telemetry;
using SqlObserver.Security;

namespace SqlObserver.Server;

/// <summary>Converts validated single-tenant identities to the durable actor and scoped grant format.</summary>
internal sealed class EntraAccess
{
    private readonly Guid tenant;
    private readonly IReadOnlyList<Binding> bindings;
    internal WindowsGroupRoleResolver Resolver { get; }
    internal IReadOnlyList<string> DisabledActorSids { get; }

    internal EntraAccess(Guid tenant, IConfigurationSection section)
    {
        this.tenant = tenant;
        var entries = section.GetSection("Bindings").GetChildren().Select(ReadBinding).ToArray();
        bindings = entries;
        var disabled = section.GetSection("DisabledObjectIds").Get<Guid[]>() ?? [];
        if (disabled.Contains(Guid.Empty))
            throw new InvalidOperationException("A disabled Entra object ID must be a non-empty GUID.");
        var identifiers = disabled.Select(id => Identifier("actor", id.ToString("D"))).ToArray();
        Resolver = new WindowsGroupRoleResolver(entries.Select(x => x.Grant).ToArray(), identifiers);
        DisabledActorSids = identifiers.Select(id => id.Value).ToArray();
    }

    internal ClaimsPrincipal? Map(ClaimsPrincipal input, string scheme)
    {
        if (!HasTenantAndActor(input, out Guid actor)) return null;
        var identity = Actor(actor, scheme);
        foreach (Binding binding in bindings)
        {
            bool match = binding.Kind switch
            {
                "object" => Guid.Parse(binding.Value) == actor,
                "group" => input.FindAll("groups").Any(c => Guid.TryParse(c.Value, out Guid group) && group == Guid.Parse(binding.Value)),
                "role" => input.HasClaim("roles", binding.Value),
                _ => false
            };
            if (match) identity.AddClaim(new Claim(ClaimTypes.GroupSid, binding.Grant.GroupSid.Value));
        }
        return new ClaimsPrincipal(identity);
    }

    internal bool HasTenantAndActor(ClaimsPrincipal principal, out Guid actor)
    {
        actor = default;
        return principal.Identity?.IsAuthenticated == true && Single(principal, "ver") == "2.0"
            && SingleId(principal, "tid") == tenant
            && Guid.TryParseExact(Single(principal, "oid"), "D", out actor) && actor != Guid.Empty;
    }

    internal ClaimsPrincipal? MapForwardedApplication(Guid actor, string scheme)
    {
        Binding? binding = bindings.SingleOrDefault(b => b.Kind == "forwarded" && Guid.Parse(b.Value) == actor);
        if (binding is null) return null;
        ClaimsIdentity identity = Actor(actor, scheme);
        identity.AddClaim(new Claim(ClaimTypes.GroupSid, binding.Grant.GroupSid.Value));
        return new ClaimsPrincipal(identity);
    }

    internal static string? Single(ClaimsPrincipal principal, string type)
    {
        var matches = principal.FindAll(type).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Value : null;
    }

    internal static Guid? SingleId(ClaimsPrincipal principal, string type)
        => Guid.TryParseExact(Single(principal, type), "D", out Guid id) && id != Guid.Empty ? id : null;

    private ClaimsIdentity Actor(Guid id, string scheme) =>
        new([new Claim(ClaimTypes.PrimarySid, Identifier("actor", id.ToString("D")).Value)], scheme);

    private Binding ReadBinding(IConfigurationSection section)
    {
        string? role = section["AppRole"];
        string? group = section["GroupId"];
        string? actor = section["ObjectId"];
        string? forwarded = section["ForwardedApplicationObjectId"];
        if (new[] { role, group, actor, forwarded }.Count(s => s is not null) != 1)
            throw new InvalidOperationException("Specify exactly one Entra binding selector.");
        string kind = role is not null ? "role" : group is not null ? "group" : actor is not null ? "object" : "forwarded";
        string value = role ?? group ?? actor ?? forwarded!;
        if (kind != "role")
        {
            if (!Guid.TryParseExact(value, "D", out Guid id) || id == Guid.Empty)
                throw new InvalidOperationException("Entra binding object and group IDs must be non-empty GUIDs.");
            value = id.ToString("D");
        }
        else if (string.IsNullOrWhiteSpace(value) || value.Length > 120)
            throw new InvalidOperationException("Entra app role selector is empty or too long.");

        var roles = (section.GetSection("Roles").Get<string[]>() ?? [])
            .Select(WindowsAuthorizationConfiguration.ParseRole).ToArray();
        var targets = (section.GetSection("TargetIds").Get<Guid[]>() ?? [])
            .Select(id => new MonitoredInstanceId(id)).ToArray();
        return new(kind, value, new WindowsGroupRoleBinding(Identifier(kind, value), roles,
            section.GetValue<bool>("AllTargets"), targets));
    }

    // SID-shaped application identifiers preserve existing audit storage and resolver contracts.
    // Distinct domain/tenant/selector inputs prevent collisions across providers and claim types.
    private ActorSecurityIdentifier Identifier(string kind, string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"SqlObserver.Entra.v1/{tenant:D}/{kind}/{value}"));
        var sid = new StringBuilder("S-1-12-2");
        for (int i = 0; i < 16; i += sizeof(uint))
            sid.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i)).ToString(CultureInfo.InvariantCulture));
        return new ActorSecurityIdentifier(sid.ToString());
    }

    private sealed record Binding(string Kind, string Value, WindowsGroupRoleBinding Grant);
}
