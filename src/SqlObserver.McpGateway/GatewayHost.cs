using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Claims;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using SqlObserver.Observability;

namespace SqlObserver.McpGateway;

internal static partial class GatewayHost
{
    internal static readonly ActivitySource Activities = new(ObservabilityContract.GatewayServiceName);
    private sealed class GatewayRoute;
    private static readonly string[] BearerMethods = ["header"];
    private static readonly Meter Metrics = new(ObservabilityContract.GatewayServiceName);
    internal static readonly Counter<long> AuthenticationFailures = Metrics.CreateCounter<long>("sqlobserver.gateway.authentication.failures");
    private static readonly Counter<long> Requests = Metrics.CreateCounter<long>("sqlobserver.gateway.requests");
    private static readonly Histogram<double> Latency = Metrics.CreateHistogram<double>("sqlobserver.gateway.duration", "ms");
    internal static readonly Counter<long> CircuitEvents = Metrics.CreateCounter<long>("sqlobserver.gateway.circuit.events");
    internal static readonly Counter<long> Retries = Metrics.CreateCounter<long>("sqlobserver.gateway.upstream.retries");
    internal static readonly Histogram<double> UpstreamDuration = Metrics.CreateHistogram<double>("sqlobserver.gateway.upstream.duration", "ms");
    internal static readonly Counter<long> UpstreamFailures = Metrics.CreateCounter<long>("sqlobserver.gateway.upstream.failures");

    internal static WebApplication Build(WebApplicationBuilder builder, Action<IServiceCollection>? configureServices = null)
    {
        GatewayOptions options = GatewayOptions.Read(builder.Configuration);
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole();
        // Request targets and authentication-library exceptions may contain untrusted or sensitive data.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication", LogLevel.None);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = GatewayProxy.RequestLimit);
        builder.Services.AddSingleton(options);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(bearer => GatewayIdentity.Configure(bearer, options));
        builder.Services.AddAuthorizationBuilder().AddPolicy("Invocation", policy =>
            policy.RequireAuthenticatedUser().RequireAssertion(c => GatewayIdentity.Authorized(c.User, options)));
        builder.Services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddFixedWindowLimiter("Requests", limit =>
            {
                limit.PermitLimit = options.RequestsPerMinute;
                limit.Window = TimeSpan.FromMinutes(1);
                limit.QueueLimit = 0;
            });
        });
        builder.Services.AddSingleton<TokenCredential>(_ => new ManagedIdentityCredential(
            ManagedIdentityId.FromUserAssignedClientId(options.ManagedIdentityClientId.ToString("D"))));
        builder.Services.AddSingleton(new OnBehalfOfCredentialOptions());
        builder.Services.AddSingleton<IUpstreamIdentity, UpstreamIdentity>();
        builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, CheckCertificateRevocationList = true,
            MaxConnectionsPerServer = options.ConcurrencyLimit + 1
        }) { Timeout = Timeout.InfiniteTimeSpan });
        builder.Services.AddSingleton<GatewayProxy>();
        builder.Services.AddSqlObserverObservability(builder.Configuration, ObservabilityContract.GatewayServiceName);
        configureServices?.Invoke(builder.Services);

        WebApplication app = builder.Build();
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<GatewayRoute>() is null)
            {
                await next(context).ConfigureAwait(false);
                return;
            }
            using Activity? activity = Activities.StartActivity("MCP gateway", ActivityKind.Server);
            string correlation = Guid.NewGuid().ToString("D");
            activity?.SetTag("sqlobserver.correlation.id", correlation);
            context.Response.Headers["X-Correlation-ID"] = correlation;
            context.Response.Headers.CacheControl = "no-store";
            long started = Stopwatch.GetTimestamp();
            int? exceptionStatus = null;
            try
            {
                // Ignore all forwarded identity and transport headers from clients. This service
                // accepts bearer clients. Browser Origins require a preconfigured canonical origin.
                if (!context.Request.IsHttps && !options.TlsTerminatedAtIngress ||
                    context.Request.Headers.TryGetValue("Origin", out var origin) &&
                    (options.PublicEndpoint is null || origin.Count != 1 ||
                     !string.Equals(origin[0], options.PublicEndpoint.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal)) ||
                    context.Request.QueryString.HasValue)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                exceptionStatus = 499;
                if (!context.Response.HasStarted) context.Response.StatusCode = 499;
            }
            catch (Exception)
            {
                exceptionStatus = 500;
                if (context.Response.HasStarted) context.Abort();
                else context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            }
            finally
            {
                double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                int status = exceptionStatus ?? context.Response.StatusCode;
                Requests.Add(1, new KeyValuePair<string, object?>("http.response.status_code", status));
                if (status == StatusCodes.Status401Unauthorized && context.User.Identity?.IsAuthenticated != true)
                    AuthenticationFailures.Add(1, new KeyValuePair<string, object?>("stage", "client"));
                Latency.Record(elapsed);
                string actor = Guid.TryParse(context.User.FindFirstValue("oid"), out Guid oid) ? oid.ToString("D") : "anonymous";
                Audit(app.Logger, correlation, actor, context.Items["gateway.method"] as string ?? "unclassified",
                    context.Items["gateway.tool"] as string ?? "none", status, elapsed);
            }
        });
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/health/live", () => Results.Ok());
        app.MapGet("/health/ready", (GatewayProxy proxy, CancellationToken token) => proxy.ReadyAsync(token));
        if (options.PublicEndpoint is { } external)
        {
            app.MapGet("/.well-known/oauth-protected-resource" + options.Path, () => Results.Json(new
            {
                resource = external.AbsoluteUri,
                authorization_servers = new[] { options.Authority },
                scopes_supported = new[] { $"api://{options.ClientId:D}/Mcp.Invoke" },
                bearer_methods_supported = BearerMethods
            }));
        }
        app.Map(options.Path, (HttpContext context, GatewayProxy proxy) => proxy.ForwardAsync(context))
            .WithMetadata(new GatewayRoute()).RequireAuthorization("Invocation").RequireRateLimiting("Requests");
        return app;
    }

    [LoggerMessage(1301, LogLevel.Information,
        "MCP transport audit {CorrelationId} actor {ActorObjectId} method {Method} tool {Tool} HTTP {StatusCode} duration {ElapsedMilliseconds} ms")]
    private static partial void Audit(ILogger logger, string correlationId, string actorObjectId, string method, string tool, int statusCode, double elapsedMilliseconds);
}
