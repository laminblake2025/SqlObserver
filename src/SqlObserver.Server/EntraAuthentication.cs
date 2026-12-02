using System.Diagnostics.Metrics;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SqlObserver.Observability;

namespace SqlObserver.Server;

internal static class EntraAuthentication
{
    private static readonly Meter Metrics = new(ObservabilityContract.MeterName);
    private static readonly Counter<long> Failures = Metrics.CreateCounter<long>("sqlobserver.server.authentication.failures");

    private const string Oidc = "SqlObserver.Entra.Oidc";
    internal const string CallerHeader = "X-SqlObserver-Caller-ObjectId";

    internal static EntraAccess AddSqlObserverEntra(this IServiceCollection services, IConfiguration configuration)
    {
        IConfigurationSection section = configuration.GetSection("SqlObserver:Entra");
        Guid tenant = ReadId(section, "TenantId");
        Guid audience = ReadId(section, "Audience");
        Guid client = ReadId(section, "ClientId");
        if (client == audience) throw new InvalidOperationException("Use distinct Entra interactive and API registrations.");
        var gateway = new GatewayIdentity(ReadOptionalId(section, "GatewayClientId"),
            ReadOptionalId(section, "GatewayIdentityClientId"), ReadOptionalId(section, "GatewayIdentityObjectId"));
        if ((gateway.ManagedClient is null) != (gateway.ManagedObject is null) ||
            (gateway.ManagedClient is not null && gateway.Client is null))
            throw new InvalidOperationException("Incomplete Entra gateway identity configuration.");
        if (gateway.Client == client || gateway.Client == audience || gateway.ManagedClient == client || gateway.ManagedClient == audience ||
            gateway.ManagedClient == gateway.Client && gateway.Client.HasValue)
            throw new InvalidOperationException("Use a distinct gateway app registration and managed identity.");

        string authority = $"https://login.microsoftonline.com/{tenant:D}/v2.0";
        string? secret = section["ClientSecret"];
        if (section["ClientSecretFile"] is { Length: > 0 } path)
        {
            if (!Path.IsPathFullyQualified(path) || !string.IsNullOrEmpty(secret))
                throw new InvalidOperationException("Supply one Entra web client secret source using an absolute file path.");
            secret = File.ReadAllText(path).TrimEnd('\r', '\n');
        }
        if (string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Entra web client secret is required.");

        // Cookie ticket encryption is purpose-isolated by authentication scheme. A change of
        // tenant or web registration must invalidate tickets even when the key ring is retained.
        string cookieScheme = $"SqlObserver.Entra.Cookie.{tenant:N}.{client:N}";
        var access = new EntraAccess(tenant, section);
        services.AddSingleton(access);
        services.AddAuthentication("SqlObserver.Entra")
            .AddPolicyScheme("SqlObserver.Entra", null, options =>
            {
                // MCP accepts only an access token. A malformed Authorization header never selects cookies.
                options.ForwardDefaultSelector = context => IsMcp(context) || context.Request.Headers.ContainsKey("Authorization")
                    ? JwtBearerDefaults.AuthenticationScheme : cookieScheme;
            })
            .AddCookie(cookieScheme, options =>
            {
                options.Cookie.Name = "__Host-SqlObserver";
                options.Cookie.HttpOnly = true;
                options.Cookie.Path = "/";
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Events.OnValidatePrincipal = context =>
                {
                    if (!context.Request.IsHttps) context.RejectPrincipal();
                    return Task.CompletedTask;
                };
                options.SlidingExpiration = false;
                options.Events.OnRedirectToLogin = async context =>
                {
                    if (context.Request.IsHttps && HttpMethods.IsGet(context.Request.Method)
                        && !context.Request.Path.StartsWithSegments("/api")
                        && context.Request.GetTypedHeaders().Accept?.Any(a => a.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)) == true)
                    {
                        // Return only to a local path. Never carry query-string tokens through the OIDC state.
                        string path = context.Request.PathBase.Add(context.Request.Path).ToUriComponent();
                        if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\')) path = "/";
                        await context.HttpContext.ChallengeAsync(Oidc, new AuthenticationProperties { RedirectUri = path }).ConfigureAwait(false);
                    }
                    else context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(Oidc, options =>
            {
                options.SignInScheme = cookieScheme;
                options.Authority = authority;
                options.ClientId = client.ToString("D");
                options.ClientSecret = secret;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.MapInboundClaims = false;
                options.SaveTokens = false;
                options.UseTokenLifetime = true;
                options.TokenValidationParameters = TokenParameters(authority, client);
                options.Events.OnTokenValidated = context =>
                {
                    if (!context.Request.IsHttps || context.Principal is null || access.Map(context.Principal, cookieScheme) is not { } actor)
                        context.Fail("Invalid interactive identity.");
                    else context.Principal = actor;
                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    Failures.Add(1, new KeyValuePair<string, object?>("scheme", "oidc"));
                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
            })
            .AddJwtBearer(options =>
            {
                options.Authority = authority;
                options.MapInboundClaims = false;
                options.RequireHttpsMetadata = true;
                options.IncludeErrorDetails = false;
                options.SaveToken = false;
                options.TokenValidationParameters = TokenParameters(authority, audience);
                options.Events = new JwtBearerEvents
                {
                    OnAuthenticationFailed = _ =>
                    {
                        Failures.Add(1, new KeyValuePair<string, object?>("scheme", "bearer"));
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = context =>
                    {
                        ClaimsPrincipal? actor = context.Principal is null || !context.Request.IsHttps ? null
                            : ResolveBearer(context.HttpContext, context.Principal, access, gateway);
                        if (actor is null)
                        {
                            Failures.Add(1, new KeyValuePair<string, object?>("scheme", "bearer"));
                            context.Fail("Access token is not authorized for this endpoint.");
                        }
                        else context.Principal = actor;
                        return Task.CompletedTask;
                    }
                };
            });
        return access;
    }

    internal static ClaimsPrincipal? ResolveBearer(HttpContext context, ClaimsPrincipal token, EntraAccess access, GatewayIdentity gateway)
    {
        if (!access.HasTenantAndActor(token, out Guid actor)) return null;
        Guid? authorizedParty = EntraAccess.SingleId(token, "azp");
        if (authorizedParty is null) return null;
        string? scopes = EntraAccess.Single(token, "scp");
        bool app = EntraAccess.Single(token, "idtyp") == "app";
        if (app && token.HasClaim(c => c.Type == "scp")) return null;
        bool hasCaller = context.Request.Headers.TryGetValue(CallerHeader, out var caller);
        bool mcp = IsMcp(context);
        const string scheme = JwtBearerDefaults.AuthenticationScheme;
        if (!mcp)
        {
            if (hasCaller || authorizedParty == gateway.ManagedClient || authorizedParty == gateway.Client) return null;
            bool canUseApi = app ? token.HasClaim("roles", "Api.Access") : HasScope(scopes, "Api.Access");
            return canUseApi ? access.Map(token, scheme) : null;
        }

        ClaimsPrincipal? result = null;
        if (app && gateway.ManagedObject == actor && authorizedParty == gateway.ManagedClient
            && token.HasClaim("roles", "Mcp.Forward") && caller.Count == 1
            && Guid.TryParseExact(caller[0], "D", out Guid original) && original != Guid.Empty)
            result = access.MapForwardedApplication(original, scheme);
        else if (!app && !hasCaller && authorizedParty == gateway.Client && HasScope(scopes, "Mcp.Read"))
            result = access.Map(token, scheme);
        if (result is not null) context.Items["SqlObserver.VerifiedGateway"] = true;
        return result;
    }

    private static bool HasScope(string? scopes, string required) =>
        scopes?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(required, StringComparer.Ordinal) == true;

    private static bool IsMcp(HttpContext context) => context.Request.Path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase);

    private static TokenValidationParameters TokenParameters(string authority, Guid audience) => new()
    {
        RequireSignedTokens = true,
        ValidateIssuerSigningKey = true,
        ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        ValidateIssuer = true,
        ValidIssuer = authority,
        ValidateAudience = true,
        IgnoreTrailingSlashWhenValidatingAudience = false,
        ValidAudience = audience.ToString("D"),
        ValidateLifetime = true,
        RequireExpirationTime = true,
        ClockSkew = TimeSpan.FromMinutes(1)
    };

    private static Guid ReadId(IConfigurationSection section, string key) =>
        Guid.TryParseExact(section[key], "D", out Guid value) && value != Guid.Empty ? value
            : throw new InvalidOperationException($"SqlObserver:Entra:{key} requires a non-empty GUID.");

    private static Guid? ReadOptionalId(IConfigurationSection section, string key) =>
        string.IsNullOrEmpty(section[key]) ? null : ReadId(section, key);

    internal sealed record GatewayIdentity(Guid? Client, Guid? ManagedClient, Guid? ManagedObject);
}
