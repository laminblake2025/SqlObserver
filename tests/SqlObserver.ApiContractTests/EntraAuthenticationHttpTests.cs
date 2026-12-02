using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SqlObserver.Domain.Authorization;
using SqlObserver.Domain.Telemetry;
using SqlObserver.Server;

namespace SqlObserver.ApiContractTests;

public sealed class EntraAuthenticationHttpTests
{
    [Fact]
    public void DisabledDirectoryObjectCannotReceiveApplicationGrantsOrAlertAssignments()
    {
        Guid tenant = Guid.NewGuid(), oid = Guid.NewGuid();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SqlObserver:Entra:DisabledObjectIds:0"] = oid.ToString(),
            ["SqlObserver:Entra:Bindings:0:ObjectId"] = oid.ToString(),
            ["SqlObserver:Entra:Bindings:0:Roles:0"] = "Operator",
            ["SqlObserver:Entra:Bindings:0:AllTargets"] = "true",
        }).Build();
        var access = new EntraAccess(tenant, configuration.GetSection("SqlObserver:Entra"));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("ver", "2.0"), new Claim("tid", tenant.ToString()), new Claim("oid", oid.ToString())
        }, "validated"));
        ClaimsPrincipal actor = Assert.IsType<ClaimsPrincipal>(access.Map(principal, "validated"));
        Assert.False(access.Resolver.Resolve(actor).HasRole(ApplicationRole.Operator));
        configuration["AlertAssignment:Assignees:0:Sid"] = actor.FindFirstValue(ClaimTypes.PrimarySid);
        configuration["AlertAssignment:Assignees:0:DisplayName"] = "On call";
        configuration["AlertAssignment:Assignees:0:Enabled"] = "true";
        configuration["AlertAssignment:Assignees:0:AllTargets"] = "true";
        var roster = ConfiguredAlertAssignmentEligibility.Create(configuration, access.DisabledActorSids);
        Assert.Empty(roster.ListEligible(new MonitoredInstanceId(Guid.NewGuid())));
    }

    [Fact]
    public async Task SignedRequestsUseCallerSpecificGrantsAndRejectTokenSubstitution()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "contract-key" };
        Guid tenant = Guid.NewGuid(), api = Guid.NewGuid(), ui = Guid.NewGuid(), gateway = Guid.NewGuid();
        Guid managedClient = Guid.NewGuid(), managedObject = Guid.NewGuid(), caller = Guid.NewGuid(), group = Guid.NewGuid();
        var target = new MonitoredInstanceId(Guid.NewGuid());
        string issuer = $"https://login.microsoftonline.com/{tenant:D}/v2.0";

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SqlObserver:Entra:TenantId"] = tenant.ToString(),
            ["SqlObserver:Entra:ClientId"] = ui.ToString(),
            ["SqlObserver:Entra:ClientSecret"] = "synthetic-contract-secret",
            ["SqlObserver:Entra:Audience"] = api.ToString(),
            ["SqlObserver:Entra:GatewayClientId"] = gateway.ToString(),
            ["SqlObserver:Entra:GatewayIdentityClientId"] = managedClient.ToString(),
            ["SqlObserver:Entra:GatewayIdentityObjectId"] = managedObject.ToString(),
            ["SqlObserver:Entra:Bindings:0:GroupId"] = group.ToString(),
            ["SqlObserver:Entra:Bindings:0:Roles:0"] = "Viewer",
            ["SqlObserver:Entra:Bindings:0:TargetIds:0"] = target.Value.ToString(),
            ["SqlObserver:Entra:Bindings:1:ForwardedApplicationObjectId"] = caller.ToString(),
            ["SqlObserver:Entra:Bindings:1:Roles:0"] = "Viewer",
            ["SqlObserver:Entra:Bindings:1:TargetIds:0"] = target.Value.ToString(),
            ["SqlObserver:Entra:Bindings:2:ObjectId"] = managedObject.ToString(),
            ["SqlObserver:Entra:Bindings:2:Roles:0"] = "SecurityAdministrator",
            ["SqlObserver:Entra:Bindings:2:AllTargets"] = "true",
        });
        builder.Services.AddSqlObserverEntra(builder.Configuration);
        var metadata = new OpenIdConnectConfiguration { Issuer = issuer };
        metadata.SigningKeys.Add(key);
        builder.Services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
            o => o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
        builder.Services.AddAuthorization();
        await using WebApplication host = builder.Build();
        host.UseAuthentication();
        host.UseAuthorization();
        host.MapGet("/mcp", (HttpContext ctx, EntraAccess access) =>
        {
            var authorization = access.Resolver.Resolve(ctx.User);
            return authorization.CanAccess(ApplicationRole.Viewer, target) &&
                !authorization.HasRole(ApplicationRole.SecurityAdministrator) &&
                ctx.Items.ContainsKey("SqlObserver.VerifiedGateway") ? Results.Ok() : Results.Forbid();
        }).RequireAuthorization();
        host.MapGet("/api/test", () => Results.Ok()).RequireAuthorization();
        await host.StartAsync();
        using HttpClient client = host.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        string Token(Guid azp, Guid oid, string? scope = null, string? role = null, Guid? groupId = null,
            Guid? tid = null, Guid? aud = null, DateTime? expiration = null, string? tokenIssuer = null)
        {
            var claims = new Dictionary<string, object>
            {
                ["ver"] = "2.0", ["tid"] = (tid ?? tenant).ToString(), ["oid"] = oid.ToString(), ["azp"] = azp.ToString(),
                // Raw SID claims from the identity provider must never survive normalization.
                [ClaimTypes.GroupSid] = "S-1-5-32-544",
            };
            if (scope is not null) claims["scp"] = scope;
            if (role is not null) { claims["roles"] = new[] { role }; claims["idtyp"] = "app"; }
            if (groupId.HasValue) claims["groups"] = new[] { groupId.Value.ToString() };
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Claims = claims, Audience = (aud ?? api).ToString(), Issuer = tokenIssuer ?? issuer,
                IssuedAt = DateTime.UtcNow.AddHours(-2), NotBefore = DateTime.UtcNow.AddHours(-2),
                Expires = expiration ?? DateTime.UtcNow.AddMinutes(10),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
            });
        }

        async Task<HttpStatusCode> Send(string route, string? token, Guid? original = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(route, UriKind.Relative));
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (original.HasValue) request.Headers.Add(EntraAuthentication.CallerHeader, original.Value.ToString());
            using HttpResponseMessage response = await client.SendAsync(request);
            return response.StatusCode;
        }

        string obo = Token(gateway, caller, "Mcp.Read", groupId: group);
        string forward = Token(managedClient, managedObject, role: "Mcp.Forward", groupId: group);
        Assert.Equal(HttpStatusCode.OK, await Send("/mcp", obo));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("/mcp", Token(gateway, caller, "Mcp.Read")));
        Assert.Equal(HttpStatusCode.OK, await Send("/mcp", forward, caller));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", forward, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", forward, managedObject));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", forward));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", obo, caller));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", Token(managedClient, caller, role: "Mcp.Forward"), caller));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", Token(ui, caller, "Mcp.Read")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", Token(gateway, caller, "Mcp.Read", tid: Guid.NewGuid())));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", Token(gateway, caller, "Mcp.Read", aud: gateway)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", Token(gateway, caller, "Mcp.Read", tokenIssuer: "https://invalid.example/")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/mcp", Token(gateway, caller, "Mcp.Read", expiration: DateTime.UtcNow.AddHours(-1))));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/api/test", obo));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/api/test", null));
        Assert.Equal(HttpStatusCode.OK, await Send("/api/test", Token(ui, caller, role: "Api.Access")));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send("/api/test", Token(ui, caller, role: "Api.Access"), caller));
    }
}
