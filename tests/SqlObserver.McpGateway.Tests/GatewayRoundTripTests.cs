using System.Collections.Concurrent;
using System.Diagnostics;
using SqlObserver.Observability;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Azure.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using SqlObserver.Application.Ports;
using SqlObserver.Application.Services;
using SqlObserver.Domain.Auditing;
using SqlObserver.Mcp;
using SqlObserver.Server;

namespace SqlObserver.McpGateway.Tests;

public sealed class GatewayRoundTripTests
{
    [Fact]
    public async Task OfficialClientDiscoversAndReadsThroughIndependentTokenBoundaries()
    {
        var spans = new ConcurrentDictionary<(string Source, string Correlation), TaskCompletionSource<Activity>>();
        TaskCompletionSource<Activity> Span(string source, string correlation) =>
            spans.GetOrAdd((source, correlation), static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        using var traces = new ActivityListener
        {
            ShouldListenTo = source => source.Name is ObservabilityContract.GatewayServiceName or "SqlObserver.Mcp",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.GetTagItem("sqlobserver.correlation.id") is string correlation)
                    Span(a.Source.Name, correlation).TrySetResult(a);
            }
        };
        ActivitySource.AddActivityListener(traces);
        using RSA rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-only" };
        Guid tenant = Guid.NewGuid(), gatewayId = Guid.NewGuid(), managedClient = Guid.NewGuid(), managedObject = Guid.NewGuid();
        Guid serverId = Guid.NewGuid(), caller = Guid.NewGuid(), clientApp = Guid.NewGuid();
        string issuer = $"https://login.microsoftonline.com/{tenant}/v2.0";
        var metadata = new OpenIdConnectConfiguration { Issuer = issuer };
        metadata.SigningKeys.Add(key);
        void Authority(IServiceCollection services) =>
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
        string Token(Guid audience, Guid oid, Guid azp, string role, Guid tid, DateTime? expiration = null)
        {
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Audience = audience.ToString(), Issuer = issuer, IssuedAt = DateTime.UtcNow.AddHours(-2),
                NotBefore = DateTime.UtcNow.AddHours(-2), Expires = expiration ?? DateTime.UtcNow.AddMinutes(10),
                Claims = new Dictionary<string, object> { ["tid"] = tid.ToString(), ["oid"] = oid.ToString(), ["azp"] = azp.ToString(),
                    ["ver"] = "2.0", ["idtyp"] = "app", ["roles"] = new[] { role } },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
            });
        }

        var upstream = WebApplication.CreateBuilder();
        upstream.WebHost.UseTestServer();
        var audit = new MemoryAudit();
        upstream.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SqlObserver:Entra:TenantId"] = tenant.ToString(), ["SqlObserver:Entra:ClientId"] = Guid.NewGuid().ToString(),
            ["SqlObserver:Entra:Audience"] = serverId.ToString(), ["SqlObserver:Entra:ClientSecret"] = "test-only",
            ["SqlObserver:Entra:GatewayClientId"] = gatewayId.ToString(), ["SqlObserver:Entra:GatewayIdentityClientId"] = managedClient.ToString(),
            ["SqlObserver:Entra:GatewayIdentityObjectId"] = managedObject.ToString(),
            ["SqlObserver:Entra:Bindings:0:ForwardedApplicationObjectId"] = caller.ToString(),
            ["SqlObserver:Entra:Bindings:0:Roles:0"] = "Viewer", ["SqlObserver:Entra:Bindings:0:TargetIds:0"] = Guid.NewGuid().ToString()
        });
        upstream.Services.AddSqlObserverEntra(upstream.Configuration);
        Authority(upstream.Services);
        upstream.Services.AddAuthorization();
        upstream.Services.AddSingleton(sp => sp.GetRequiredService<EntraAccess>().Resolver);
        upstream.Services.AddSingleton<IHealthProjectionQueryService>(new HealthProjectionQueryService(new GuardedRepository()));
        upstream.Services.AddSqlObserverMcp();
        upstream.Services.AddSingleton(new McpCursorSigner(RandomNumberGenerator.GetBytes(32)));
        upstream.Services.AddSingleton<IMcpInvocationAuditPort>(audit);
        await using WebApplication server = upstream.Build();
        server.UseAuthentication();
        server.UseMiddleware<McpHttpAuditBoundaryMiddleware>();
        server.UseAuthorization();
        server.MapSqlObserverMcp().RequireAuthorization();
        await server.StartAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gateway:TenantId"] = tenant.ToString(), ["Gateway:ClientId"] = gatewayId.ToString(),
            ["Gateway:ManagedIdentityClientId"] = managedClient.ToString(), ["Gateway:UpstreamUrl"] = "https://observer.test/mcp",
            ["Gateway:UpstreamScope"] = $"api://{serverId}/Mcp.Read"
        });
        using HttpClient upstreamHttp = server.GetTestClient();
        string managedToken = Token(serverId, managedObject, managedClient, "Mcp.Forward", tenant);
        var exported = new ConcurrentBag<string>();
        await using var gateway = GatewayHost.Build(builder, services =>
        {
            Authority(services);
            services.AddOpenTelemetry().WithMetrics(m => m.AddReader(
                new PeriodicExportingMetricReader(new MetricCapture(exported), 60_000)));
            services.AddSingleton(upstreamHttp);
            services.AddSingleton<TokenCredential>(new ManagedToken($"api://{serverId}/.default", managedToken));
        });
        await gateway.StartAsync();
        using HttpClient http = gateway.GetTestClient();
        http.BaseAddress = new Uri("https://gateway.test");
        var endpoint = new Uri(http.BaseAddress, "/mcp");
        const string ping = """{"jsonrpc":"2.0","method":"ping","id":1}""";
        async Task<HttpStatusCode> Send(string? token, string body, string? path = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path is null ? endpoint : new Uri(path))
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("X-SqlObserver-Caller-ObjectId", caller.ToString());
            using var response = await http.SendAsync(request);
            return response.StatusCode;
        }
        string allowed = Token(gatewayId, caller, clientApp, "Mcp.Invoke", tenant);
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(null, ping));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(managedToken, ping));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Token(gatewayId, caller, clientApp, "Mcp.Invoke", tenant, DateTime.UtcNow.AddHours(-1)), ping));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Token(gatewayId, caller, clientApp, "Mcp.Invoke", Guid.NewGuid()), ping));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(Token(gatewayId, caller, clientApp, "Api.Access", tenant), ping));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(allowed, ping, "http://gateway.test/mcp/"));
        // Caller headers are discarded. The enrolled application's grant cannot be borrowed.
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(Token(gatewayId, Guid.NewGuid(), clientApp, "Mcp.Invoke", tenant), ping));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(allowed, """{"jsonrpc":"2.0","method":"tools/call","params":{"name":"unregistered_tool"},"id":1}"""));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Send(allowed, new string(' ', 65_537)));
        const string legacyHandshake = """{"jsonrpc":"2.0","method":"initialize","id":9,"params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";
        Assert.Equal(HttpStatusCode.OK, await Send(allowed, legacyHandshake));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", allowed);
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint, TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false, MaxReconnectionAttempts = 0
        }, http, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport);
        Assert.Equal(McpCatalog.ServerVersion, client.ServerInfo.Version);
        var tools = await client.ListToolsAsync();
        Assert.Equal(McpCatalog.Definitions.Select(t => t.Name).Order(), tools.Select(t => t.Name).Order());
        var result = await client.CallToolAsync(new CallToolRequestParams { Name = "list_metric_catalog" });
        Assert.NotEqual(true, result.IsError);
        Assert.NotNull(result.StructuredContent);
        var record = Assert.Single(audit.Records);
        Assert.Equal(McpInvocationOutcome.Succeeded, record.Outcome);
        Assert.NotEqual(Guid.Empty, record.CorrelationId.Value);
        Guid otherTarget = Guid.NewGuid();
        string body = System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 4, method = "tools/call",
            @params = new { name = "get_instance_health", arguments = new { instanceId = otherTarget } }
        });
        using var deniedRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        deniedRequest.Headers.Add("Mcp-Protocol-Version", McpCatalog.DownlevelProtocolVersion);
        using var deniedResponse = await http.SendAsync(deniedRequest);
        Assert.Equal(HttpStatusCode.OK, deniedResponse.StatusCode);
        Assert.Contains("forbidden", await deniedResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        McpInvocationAuditRecord denied = audit.Records.Last();
        Assert.Equal(McpInvocationOutcome.Denied, denied.Outcome);
        Assert.Equal(otherTarget, denied.TargetId!.Value);
        Assert.Equal(denied.CorrelationId.Value.ToString("D"), Assert.Single(deniedResponse.Headers.GetValues("X-Correlation-ID")));
        foreach (McpInvocationAuditRecord invocation in audit.Records)
        {
            string correlation = invocation.CorrelationId.Value.ToString("D");
            await Span(ObservabilityContract.GatewayServiceName, correlation).Task.WaitAsync(TimeSpan.FromSeconds(2));
            Activity serverSpan = await Span("SqlObserver.Mcp", correlation).Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(invocation.Outcome.ToString(), serverSpan.GetTagItem("sqlobserver.mcp.outcome"));
        }
        Assert.True(gateway.Services.GetRequiredService<MeterProvider>().ForceFlush(5000));
        Assert.Contains("sqlobserver.gateway.requests", exported);
        Assert.Contains("sqlobserver.gateway.authentication.failures", exported);
        Assert.Contains("sqlobserver.gateway.upstream.duration", exported);
        Assert.Contains("sqlobserver.gateway.duration", exported);
    }

    private sealed class MetricCapture(ConcurrentBag<string> exported) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch) exported.Add(metric.Name);
            return ExportResult.Success;
        }
    }

    private sealed class GuardedRepository : IHealthProjectionRepositoryPort
    {
        public ValueTask<InstanceHealthProjection?> GetInstanceHealthAsync(GetInstanceHealthRepositoryRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A target outside the caller's grant reached the repository.");
        public ValueTask<DatabaseHealthPage?> ListDatabaseHealthAsync(ListDatabaseHealthRepositoryRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected repository operation.");
        public ValueTask<DatabaseFileHealthPage?> ListDatabaseFileHealthAsync(ListDatabaseFileHealthRepositoryRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected repository operation.");
    }

    private sealed class ManagedToken(string scope, string token) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Assert.Equal(scope, Assert.Single(requestContext.Scopes));
            return new AccessToken(token, DateTimeOffset.UtcNow.AddMinutes(10));
        }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class MemoryAudit : IMcpInvocationAuditPort
    {
        internal ConcurrentQueue<McpInvocationAuditRecord> Records { get; } = new();
        public ValueTask<McpInvocationAuditReceipt> AppendAsync(AppendMcpInvocationAuditRequest request, CancellationToken cancellationToken)
        {
            Records.Enqueue(request.Record);
            return ValueTask.FromResult(new McpInvocationAuditReceipt(request.Record.InvocationId, DateTimeOffset.UnixEpoch));
        }
    }
}
