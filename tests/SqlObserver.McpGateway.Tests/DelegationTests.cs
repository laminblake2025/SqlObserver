using System.Net;
using System.Security.Claims;
using System.Text;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace SqlObserver.McpGateway.Tests;

public sealed class DelegationTests
{
    [Fact]
    public async Task DelegatedFlowExchangesUserAssertionAndManagedIdentityProofForServerAudience()
    {
        var options = new GatewayOptions(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            new Uri("https://observer.test/mcp"), $"api://{Guid.NewGuid()}/Mcp.Read", "/mcp", false, null, 2, 1, 10);
        var actor = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("tid", options.TenantId.ToString()), new Claim("ver", "2.0"), new Claim("azp", Guid.NewGuid().ToString()),
            new Claim("oid", Guid.NewGuid().ToString()), new Claim("scp", "Mcp.Invoke")
        ], "test"));
        Assert.True(GatewayIdentity.Authorized(actor, options));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddScheme<AuthenticationSchemeOptions, UserAssertion>(JwtBearerDefaults.AuthenticationScheme, _ => { });
        using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider, User = actor };
        var authority = new Authority(options);
        using var http = new HttpClient(authority);
        using var transport = new Azure.Core.Pipeline.HttpClientTransport(http);
        var sdkOptions = new OnBehalfOfCredentialOptions { Transport = transport };
        var identity = new UpstreamIdentity(options, new AssertionCredential(), sdkOptions);
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, options.Upstream);
        await identity.AuthorizeAsync(context, outgoing, CancellationToken.None);
        Assert.Equal(1, authority.Exchanges);
        Assert.Equal("server-audience-proof", outgoing.Headers.Authorization!.Parameter);
        Assert.False(outgoing.Headers.Contains("X-SqlObserver-Caller-ObjectId"));
    }

    private sealed class UserAssertion(Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var properties = new AuthenticationProperties();
            properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = "incoming-user-assertion" }]);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(Context.User, properties, Scheme.Name)));
        }
    }

    private sealed class AssertionCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Assert.Equal("api://AzureADTokenExchange/.default", Assert.Single(requestContext.Scopes));
            return new AccessToken("managed-identity-assertion", DateTimeOffset.UtcNow.AddMinutes(10));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class Authority(GatewayOptions options) : HttpMessageHandler
    {
        internal int Exchanges { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"https://login.microsoftonline.com/{options.TenantId}/oauth2/v2.0/token", request.RequestUri!.AbsoluteUri);
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("incoming-user-assertion", form["assertion"].ToString());
            Assert.Equal("managed-identity-assertion", form["client_assertion"].ToString());
            Assert.Equal(options.ClientId.ToString(), form["client_id"].ToString());
            Assert.Equal("on_behalf_of", form["requested_token_use"].ToString());
            Assert.Contains(options.UpstreamScope, form["scope"].ToString().Split(' '));
            Exchanges++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"token_type":"Bearer","expires_in":3600,"access_token":"server-audience-proof"}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
