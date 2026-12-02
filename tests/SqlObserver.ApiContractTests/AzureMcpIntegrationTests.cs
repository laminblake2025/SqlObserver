using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SqlObserver.Application.Ports;
using SqlObserver.Domain.Auditing;
using SqlObserver.Domain.Authorization;
using SqlObserver.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SqlObserver.Server;
using Xunit;

namespace SqlObserver.ApiContractTests;

public sealed class AzureMcpIntegrationTests
{
    [Theory]
    [InlineData("http://gateway.example/mcp")]
    [InlineData("https://admin@gateway.example/mcp")]
    [InlineData("https://gateway.example/mcp?access_token=private")]
    [InlineData("https://gateway.example/mcp#fragment")]
    public void RejectsUnsafeConfiguredEndpoints(string address) =>
        Assert.Throws<InvalidOperationException>(() => FromAddress(address));

    [Fact]
    public void OnlyVerifiedRequestsContributeDiagnostics()
    {
        var integration = FromAddress("https://gateway.example/mcp");
        var context = new DefaultHttpContext();
        context.Request.Headers["X-SqlObserver-Gateway-Version"] = "1.2.3";
        integration.RecordRequest(context, true);
        Assert.Equal(0, integration.Snapshot().VerifiedRequests);
        context.Items["SqlObserver.VerifiedGateway"] = true;
        integration.RecordRequest(context, true);
        context.Response.StatusCode = 503;
        integration.RecordRequest(context, true);
        context.Response.StatusCode = 200;
        context.Items[SqlObserver.Mcp.McpHttpAuditBoundaryMiddleware.OutcomeItemKey] = SqlObserver.Domain.Auditing.McpInvocationOutcome.Denied;
        integration.RecordRequest(context, true);
        var status = integration.Snapshot();
        Assert.Equal(3, status.VerifiedRequests);
        Assert.Equal(2, status.FailedRequests);
        Assert.NotNull(status.LastSuccessfulRequest);
        Assert.Equal("1.2.3", status.GatewayVersion);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("viewer", HttpStatusCode.Forbidden)]
    [InlineData("admin", HttpStatusCode.Forbidden)]
    public async Task RequiresGlobalSecurityAdministrator(string? identity, HttpStatusCode expected)
    {
        await using var factory = new ObservationTargetApiFactory();
        using var client = factory.CreateClient();
        if (identity is not null) client.DefaultRequestHeaders.Add(TestAuthenticationHandler.IdentityHeader, identity);
        using var status = await client.GetAsync(new Uri("/api/v1/integrations/azure-mcp", UriKind.Relative));
        Assert.Equal(expected, status.StatusCode);
        using var probe = await client.PostAsync(new Uri("/api/v1/integrations/azure-mcp/test", UriKind.Relative), null);
        Assert.Equal(expected, probe.StatusCode);
    }

    [Fact]
    public async Task GlobalSecurityAdministratorCanChangeAdmissionAndDeniedCommandsReachAuditBoundary()
    {
        var repository = new AdmissionRepository();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SqlObserver:Entra:GatewayClientId"] = Guid.NewGuid().ToString(),
            ["SqlObserver:Authentication:Provider"] = "Entra"
        }).Build();
        var integration = new AzureMcpIntegration(settings);
        using var original = new ObservationTargetApiFactory();
        using var app = original.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
        {
            services.RemoveAll<WindowsGroupRoleResolver>();
            services.AddSingleton(new WindowsGroupRoleResolver([new WindowsGroupRoleBinding(
                new ActorSecurityIdentifier(TestAuthenticationHandler.AdminGroupSid), [ApplicationRole.SecurityAdministrator], true)]));
            services.AddSingleton(integration);
            services.AddSingleton<IGatewayAdmissionPort>(repository);
        }));
        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Add(TestAuthenticationHandler.IdentityHeader, "admin");
        var route = new Uri("/api/v1/integrations/azure-mcp", UriKind.Relative);
        var write = new Uri("/api/v1/integrations/azure-mcp/admission", UriKind.Relative);
        var before = await admin.GetFromJsonAsync<AzureMcpIntegration.Status>(route);
        Assert.True(before?.DeploymentAllows);
        Assert.False(before?.Admission?.Enabled);
        using var applied = await admin.PutAsJsonAsync(write, new { enabled = true, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.NoContent, applied.StatusCode);
        Assert.Equal(new GatewayAdmission(true, 1), (await admin.GetFromJsonAsync<AzureMcpIntegration.Status>(route))?.Admission);
        using var probe = await admin.PostAsync(new Uri("/api/v1/integrations/azure-mcp/test", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        using var viewer = app.CreateClient();
        viewer.DefaultRequestHeaders.Add(TestAuthenticationHandler.IdentityHeader, "viewer");
        using var denied = await viewer.PutAsJsonAsync(write, new { enabled = false, expectedRevision = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal([true, false], repository.Decisions);
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Items["SqlObserver.VerifiedGateway"] = true;
        Task Next(HttpContext current) { current.Response.StatusCode = 204; return Task.CompletedTask; }
        await AzureMcpIntegration.EnforceAdmissionAsync(context, Next);
        Assert.Equal(204, context.Response.StatusCode);
        using var disabled = await admin.PutAsJsonAsync(write, new { enabled = false, expectedRevision = 1 });
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        await AzureMcpIntegration.EnforceAdmissionAsync(context, Next);
        Assert.Equal(403, context.Response.StatusCode);
        context.Items.Remove("SqlObserver.VerifiedGateway");
        await AzureMcpIntegration.EnforceAdmissionAsync(context, Next);
        Assert.Equal(204, context.Response.StatusCode);
    }

    private sealed class AdmissionRepository : IGatewayAdmissionPort
    {
        private GatewayAdmission state = new(false, 0);
        public List<bool> Decisions { get; } = [];
        public Task<GatewayAdmission> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(state);
        public Task<GatewayAdmissionResult> SetAsync(bool enabled, long expectedRevision, bool allowed,
            ActorSecurityIdentifier actor, AuditCorrelationId correlation, CancellationToken cancellationToken)
        {
            Decisions.Add(allowed);
            if (!allowed) return Task.FromResult(GatewayAdmissionResult.Denied);
            state = new(enabled, state.Revision + 1);
            return Task.FromResult(GatewayAdmissionResult.Applied);
        }
    }

    private static AzureMcpIntegration FromAddress(string address) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["SqlObserver:AzureMcp:GatewayEndpoint"] = address }).Build());
}
