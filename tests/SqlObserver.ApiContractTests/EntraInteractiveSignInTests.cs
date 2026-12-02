using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SqlObserver.Server;

namespace SqlObserver.ApiContractTests;

public sealed class EntraInteractiveSignInTests
{
    [Fact]
    public async Task CodeChallengeValidatesNonceAndProducesScopedSecureSession()
    {
        using RSA rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "oidc-contract-key" };
        Guid tenant = Guid.NewGuid(), ui = Guid.NewGuid(), actor = Guid.NewGuid();
        string issuer = $"https://login.microsoftonline.com/{tenant:D}/v2.0";
        var metadata = new OpenIdConnectConfiguration
        {
            Issuer = issuer, AuthorizationEndpoint = "https://issuer.example/authorize",
            TokenEndpoint = "https://issuer.example/token",
        };
        metadata.SigningKeys.Add(key);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SqlObserver:Entra:TenantId"] = tenant.ToString(),
            ["SqlObserver:Entra:ClientId"] = ui.ToString(),
            ["SqlObserver:Entra:ClientSecret"] = "synthetic-oidc-secret",
            ["SqlObserver:Entra:Audience"] = Guid.NewGuid().ToString(),
        });
        builder.Services.AddSqlObserverEntra(builder.Configuration);
        using var tokenEndpoint = new TokenEndpoint(key, tenant, ui, actor, issuer);
        using var backchannel = new HttpClient(tokenEndpoint);
        builder.Services.Configure<OpenIdConnectOptions>("SqlObserver.Entra.Oidc", options =>
        {
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
            options.Backchannel = backchannel;
        });
        builder.Services.AddAuthorization();
        await using WebApplication host = builder.Build();
        host.UseAuthentication();
        host.UseAuthorization();
        host.MapGet("/", (ClaimsPrincipal user) => Results.Text(user.FindFirstValue(ClaimTypes.PrimarySid)))
            .RequireAuthorization();
        host.MapGet("/mcp", () => Results.Ok()).RequireAuthorization();
        await host.StartAsync();
        using HttpClient client = host.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");

        using var navigation = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        navigation.Headers.Accept.ParseAdd("text/html");
        using HttpResponseMessage challenge = await client.SendAsync(navigation);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        Uri location = Assert.IsType<Uri>(challenge.Headers.Location);
        Assert.Equal(metadata.AuthorizationEndpoint, location.GetLeftPart(UriPartial.Path));
        var authorization = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("code", authorization["response_type"]);
        Assert.Equal("S256", authorization["code_challenge_method"]);
        tokenEndpoint.Nonce = authorization["nonce"].ToString();
        tokenEndpoint.Challenge = authorization["code_challenge"].ToString();
        using var callback = new HttpRequestMessage(HttpMethod.Post, new Uri("/signin-oidc", UriKind.Relative));
        callback.Headers.Add("Cookie", string.Join("; ", challenge.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));
        callback.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = "synthetic-once", ["state"] = authorization["state"].ToString()
        });
        using HttpResponseMessage signedIn = await client.SendAsync(callback);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        string cookie = Assert.Single(signedIn.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-SqlObserver=", StringComparison.Ordinal));
        Assert.Contains("; secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("; httponly", cookie, StringComparison.OrdinalIgnoreCase);
        using var dashboard = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        dashboard.Headers.Add("Cookie", cookie.Split(';')[0]);
        using HttpResponseMessage ready = await client.SendAsync(dashboard);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.StartsWith("S-1-12-2-", await ready.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var cookieOnlyMcp = new HttpRequestMessage(HttpMethod.Get, new Uri("/MCP/", UriKind.Relative));
        cookieOnlyMcp.Headers.Add("Cookie", cookie.Split(';')[0]);
        cookieOnlyMcp.Headers.Accept.ParseAdd("text/html");
        using HttpResponseMessage deniedMcp = await client.SendAsync(cookieOnlyMcp);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedMcp.StatusCode);
        Assert.Equal("Bearer", Assert.Single(deniedMcp.Headers.WwwAuthenticate).Scheme);
    }

    private sealed class TokenEndpoint(SecurityKey key, Guid tenant, Guid client, Guid actor, string issuer) : HttpMessageHandler
    {
        public string Nonce { get; set; } = "";
        public string Challenge { get; set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://issuer.example/token", request.RequestUri?.AbsoluteUri);
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("synthetic-once", form["code"]);
            Assert.Equal("synthetic-oidc-secret", form["client_secret"]);
            Assert.Equal(Challenge, Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))));
            string idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Claims = new Dictionary<string, object>
                {
                    ["ver"] = "2.0", ["tid"] = tenant.ToString(), ["oid"] = actor.ToString(),
                    ["sub"] = "pairwise-subject", ["nonce"] = Nonce,
                },
                Audience = client.ToString(), Issuer = issuer, Expires = DateTime.UtcNow.AddMinutes(10),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new Dictionary<string, string>
                {
                    ["id_token"] = idToken, ["access_token"] = "synthetic-access-token", ["token_type"] = "Bearer",
                }),
            };
        }
    }
}
