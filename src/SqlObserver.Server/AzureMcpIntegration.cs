using System.Data.Common;
using SqlObserver.Application.Ports;
using SqlObserver.Application.Services;
using SqlObserver.Domain.Auditing;
using SqlObserver.Domain.Authorization;
using SqlObserver.Mcp;
using SqlObserver.Security;

namespace SqlObserver.Server;

/// <summary>Per-process transport diagnostics. Authorization and durable invocation audit remain with the MCP handler.</summary>
internal sealed class AzureMcpIntegration
{
    private readonly Lock _sync = new();
    private long _requests;
    private long _failed;
    private DateTimeOffset? _lastSuccessfulRequest;
    private DateTimeOffset? _lastSuccessfulProbe;
    private string? _version;
    private DateTimeOffset? _certificateExpiry;

    internal HttpMessageHandler CreateProbeHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        PlaintextStreamFilter = (connection, _) =>
        {
            if (connection.PlaintextStream is System.Net.Security.SslStream stream &&
                stream.RemoteCertificate is System.Security.Cryptography.X509Certificates.X509Certificate2 certificate)
            {
                lock (_sync) _certificateExpiry = certificate.NotAfter.ToUniversalTime();
            }
            return ValueTask.FromResult(connection.PlaintextStream);
        },
    };

    private string _health = "untested";

    internal AzureMcpIntegration(IConfiguration configuration)
    {
        var section = configuration.GetSection("SqlObserver:AzureMcp");
        DeploymentAllows = configuration["SqlObserver:Authentication:Provider"] == "Entra"
            && Guid.TryParse(configuration["SqlObserver:Entra:GatewayClientId"], out Guid gatewayClient)
            && gatewayClient != Guid.Empty && section.GetValue("AllowGateway", true);
        if (section["GatewayEndpoint"] is not { Length: > 0 } address) return;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsolutePath == "/")
            throw new InvalidOperationException("AzureMcp:GatewayEndpoint must be a fixed HTTPS MCP endpoint on a DNS host.");
        GatewayEndpoint = uri;
        Connectivity = section["Connectivity"] switch
        {
            null or "private" => "private",
            "outbound" => "outbound",
            "public" => "public",
            _ => throw new InvalidOperationException("Unknown AzureMcp:Connectivity setting."),
        };
    }

    internal bool DeploymentAllows { get; }
    internal Uri? GatewayEndpoint { get; }
    internal string? Connectivity { get; }

    internal void RecordRequest(HttpContext context, bool completed)
    {
        if (context.Items["SqlObserver.VerifiedGateway"] is not true) return;
        lock (_sync)
        {
            _requests++;
            bool invocationFailed = context.Items[McpHttpAuditBoundaryMiddleware.OutcomeItemKey] is McpInvocationOutcome outcome
                && outcome != McpInvocationOutcome.Succeeded;
            if (!completed || invocationFailed || context.Response.StatusCode is < 200 or >= 300) _failed++;
            else _lastSuccessfulRequest = DateTimeOffset.UtcNow;
            var header = context.Request.Headers["X-SqlObserver-Gateway-Version"];
            if (header.Count == 1 && header[0] is { Length: <= 32 } value && Version.TryParse(value, out var version))
                _version = version.ToString();
        }
    }

    internal async Task ProbeAsync(HttpClient client, CancellationToken cancellationToken)
    {
        if (GatewayEndpoint is null) return;
        bool success;
        try
        {
            using HttpResponseMessage response = await client.GetAsync(new Uri(GatewayEndpoint, "/health/ready"),
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            success = response.StatusCode == System.Net.HttpStatusCode.OK;
        }
        catch (HttpRequestException) { success = false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { success = false; }
        lock (_sync)
        {
            _health = success ? "ready" : "unavailable";
            if (success) _lastSuccessfulProbe = DateTimeOffset.UtcNow;
        }
    }

    internal static async Task EnforceAdmissionAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Items["SqlObserver.VerifiedGateway"] is true)
        {
            var integration = context.RequestServices.GetRequiredService<AzureMcpIntegration>();
            try
            {
                if (!integration.DeploymentAllows || !(await context.RequestServices.GetRequiredService<IGatewayAdmissionPort>()
                    .ReadAsync(context.RequestAborted).ConfigureAwait(false)).Enabled)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            catch (Exception exception) when (exception is DbException or TimeoutException)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
        }
        await next(context).ConfigureAwait(false);
    }

    private async Task<Status> ReadStatusAsync(HttpContext context)
    {
        GatewayAdmission? admission = DeploymentAllows
            ? await context.RequestServices.GetRequiredService<IGatewayAdmissionPort>().ReadAsync(context.RequestAborted).ConfigureAwait(false)
            : null;
        return Snapshot(admission);
    }

    internal Status Snapshot(GatewayAdmission? admission = null)
    {
        lock (_sync)
            return new Status(GatewayEndpoint is not null, GatewayEndpoint?.AbsoluteUri, Connectivity,
                _health, _lastSuccessfulProbe, _lastSuccessfulRequest, _version, _requests, _failed, _certificateExpiry, DeploymentAllows, admission);
    }

    internal sealed record Status(bool Configured, string? GatewayEndpoint, string? Connectivity, string Health,
        DateTimeOffset? LastSuccessfulProbe, DateTimeOffset? LastSuccessfulRequest, string? GatewayVersion,
        long VerifiedRequests, long FailedRequests, DateTimeOffset? CertificateExpires, bool DeploymentAllows, GatewayAdmission? Admission);

    internal sealed record AdmissionCommand(bool? Enabled, long? ExpectedRevision);

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/v1/integrations/azure-mcp").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            var resolver = context.HttpContext.RequestServices.GetRequiredService<WindowsGroupRoleResolver>();
            try
            {
                if (!resolver.Resolve(context.HttpContext.User).HasRoleForAllTargets(ApplicationRole.SecurityAdministrator))
                    return Results.Forbid();
            }
            catch (UnauthorizedAccessException) { return Results.Forbid(); }
            return await next(context).ConfigureAwait(false);
        });
        group.MapGet("", static async (HttpContext context, AzureMcpIntegration integration) =>
            Results.Ok(await integration.ReadStatusAsync(context).ConfigureAwait(false)));
        group.MapPost("/test", static async (HttpContext context, AzureMcpIntegration integration, IHttpClientFactory clients) =>
        {
            using var client = clients.CreateClient("AzureMcpProbe");
            await integration.ProbeAsync(client, context.RequestAborted).ConfigureAwait(false);
            return Results.Ok(await integration.ReadStatusAsync(context).ConfigureAwait(false));
        }).RequireRateLimiting(AdministrativeMutationRateLimitPolicy.PolicyName);

        // Route mutations through the application service so a denied administrative command
        // receives a durable terminal audit record alongside conflicts and successful changes.
        app.MapPut("/api/v1/integrations/azure-mcp/admission", static async (HttpContext context, AdmissionCommand command,
            WindowsGroupRoleResolver resolver, AzureMcpIntegration integration, GatewayAdmissionService service) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (command.Enabled is not bool enabled || command.ExpectedRevision is not long revision
                || revision is < 0 or > 9_007_199_254_740_991L) return Results.BadRequest();
            var actor = resolver.Resolve(context.User);
            var result = await service.SetAsync(actor, integration.DeploymentAllows, enabled, revision,
                ApiCorrelation.Begin(context), context.RequestAborted).ConfigureAwait(false);
            return result switch
            {
                GatewayAdmissionResult.Denied => Results.Forbid(),
                GatewayAdmissionResult.Conflict => Results.Conflict(),
                _ => Results.NoContent()
            };
        }).RequireAuthorization().RequireRateLimiting(AdministrativeMutationRateLimitPolicy.PolicyName);
    }
}
