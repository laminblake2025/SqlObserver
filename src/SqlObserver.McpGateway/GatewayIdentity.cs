using System.Net.Http.Headers;
using System.Security.Claims;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace SqlObserver.McpGateway;

internal static class GatewayIdentity
{
    internal static void Configure(JwtBearerOptions bearer, GatewayOptions gateway)
    {
        bearer.Authority = gateway.Authority;
        bearer.MapInboundClaims = false;
        bearer.BackchannelTimeout = TimeSpan.FromSeconds(5);
        bearer.RequireHttpsMetadata = true;
        bearer.IncludeErrorDetails = false;
        bearer.SaveToken = true;
        bearer.TokenValidationParameters = new()
        {
            ValidateAudience = true, ValidAudience = gateway.ClientId.ToString("D"), IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateIssuer = true, ValidIssuer = gateway.Authority,
            ValidateLifetime = true, RequireExpirationTime = true, RequireSignedTokens = true,
            ValidateIssuerSigningKey = true, ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromMinutes(1)
        };
        if (gateway.PublicEndpoint is { } endpoint)
        {
            string metadata = new Uri(endpoint, "/.well-known/oauth-protected-resource" + gateway.Path).AbsoluteUri;
            bearer.Challenge = $"Bearer resource_metadata=\"{metadata}\"";
        }
    }

    internal static bool Authorized(ClaimsPrincipal user, GatewayOptions options)
    {
        if (user.Identity?.IsAuthenticated != true ||
            user.FindFirstValue("ver") != "2.0" ||
            !Guid.TryParse(user.FindFirstValue("tid"), out Guid tenant) || tenant != options.TenantId ||
            !Guid.TryParse(user.FindFirstValue("oid"), out Guid oid) || oid == Guid.Empty ||
            !Guid.TryParse(user.FindFirstValue("azp"), out Guid client) || client == Guid.Empty)
            return false;

        string? scopes = user.FindFirstValue("scp");
        if (user.HasClaim("idtyp", "app"))
            return scopes is null && user.HasClaim("roles", "Mcp.Invoke");

        return scopes?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("Mcp.Invoke", StringComparer.Ordinal) == true;
    }
}

internal interface IUpstreamIdentity
{
    Task AuthorizeAsync(HttpContext context, HttpRequestMessage request, CancellationToken cancellationToken);
}

internal sealed class UpstreamIdentity(GatewayOptions options, TokenCredential managedIdentity, OnBehalfOfCredentialOptions delegatedOptions) : IUpstreamIdentity
{
    private static readonly TokenRequestContext AssertionScope = new(["api://AzureADTokenExchange/.default"]);

    public async Task AuthorizeAsync(HttpContext context, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        AccessToken token;
        if (context.User.HasClaim("idtyp", "app"))
        {
            token = await managedIdentity.GetTokenAsync(new TokenRequestContext([options.ServiceScope]), cancellationToken).ConfigureAwait(false);
            // Only the gateway creates this header. The server authenticates this MI and
            // maps the caller's object ID to its own explicit forwarded-app binding.
            request.Headers.Add("X-SqlObserver-Caller-ObjectId", Guid.Parse(context.User.FindFirstValue("oid")!).ToString("D"));
        }
        else
        {
            string assertion = await context.GetTokenAsync(JwtBearerDefaults.AuthenticationScheme, "access_token").ConfigureAwait(false)
                ?? throw new AuthenticationFailedException("Delegated assertion unavailable.");
            var delegated = new OnBehalfOfCredential(options.TenantId.ToString("D"), options.ClientId.ToString("D"),
                GetClientAssertionAsync, assertion, delegatedOptions);
            token = await delegated.GetTokenAsync(new TokenRequestContext([options.UpstreamScope]), cancellationToken).ConfigureAwait(false);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
    }

    private async Task<string> GetClientAssertionAsync(CancellationToken cancellationToken) =>
        (await managedIdentity.GetTokenAsync(AssertionScope, cancellationToken).ConfigureAwait(false)).Token;
}
