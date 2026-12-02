using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SqlObserver.Observability;

namespace SqlObserver.McpGateway.Tests;

[CollectionDefinition("Gateway metrics", DisableParallelization = true)]
public sealed class GatewayMetricsTestGroup;

[Collection("Gateway metrics")]
public sealed class GatewayLimitsTests
{
    private static readonly GatewayOptions Options = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        new Uri("https://observer.test/mcp"), $"api://{Guid.NewGuid()}/Mcp.Read", "/mcp", false, null, 2, 1, 10);

    [Theory]
    [InlineData("http://server.test/mcp")]
    [InlineData("https://user@server.test/mcp")]
    [InlineData("https://server.test/mcp?other=1")]
    [InlineData("https://server.test/mcp#fragment")]
    [InlineData("https://server.test/admin")]
    [InlineData("https://127.0.0.1/mcp")]
    public void InvalidDestinationsFailAtStartup(string url)
    {
        var conf = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gateway:UpstreamUrl"] = url, ["Gateway:TenantId"] = Options.TenantId.ToString(),
            ["Gateway:ClientId"] = Options.ClientId.ToString(), ["Gateway:UpstreamScope"] = Options.UpstreamScope,
            ["Gateway:ManagedIdentityClientId"] = Options.ManagedIdentityClientId.ToString()
        }).Build();
        Assert.Throws<InvalidOperationException>(() => GatewayOptions.Read(conf));
    }

    [Fact]
    public async Task OversizeOrWrongMediaTypeOrRedirectReleasesNoUpstreamBody()
    {
        var responses = new Queue<HttpResponseMessage>(
        [
            Response(new string('d', 1_048_577)),
            new(HttpStatusCode.OK) { Content = new StringContent("body", Encoding.UTF8, "text/html") },
            new(HttpStatusCode.Redirect) { Content = new StringContent("redirect body") }
        ]);
        using var http = new HttpClient(new Upstream((_, _) => Task.FromResult(responses.Dequeue())));
        using var proxy = new GatewayProxy(http, Options, new Identity());
        for (int i = 0; i < 3; i++)
        {
            var ctx = Context();
            await proxy.ForwardAsync(ctx);
            Assert.Equal(502, ctx.Response.StatusCode);
            Assert.Equal(0, ctx.Response.Body.Length);
        }
    }

    [Fact]
    public async Task UpstreamOutageBacksOffAndAcceptsNextCallAfterRecoveryWithoutReplayingRequests()
    {
        var metrics = new ConcurrentBag<string>();
        using var listener = Listen(metrics);
        var clock = new CircuitClock();
        int sends = 0;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Upstream(async (_, ct) =>
        {
            if (Interlocked.Increment(ref sends) <= 3) throw new HttpRequestException();
            received.SetResult();
            await release.Task.WaitAsync(ct);
            return Response("{}");
        }));
        using var proxy = new GatewayProxy(http, Options with { ConcurrencyLimit = 2 }, new Identity(), clock);
        for (int i = 0; i < 3; i++)
        {
            var ctx = Context();
            await proxy.ForwardAsync(ctx);
            Assert.Equal(502, ctx.Response.StatusCode);
        }
        var rejected = Context();
        await proxy.ForwardAsync(rejected);
        Assert.Equal(503, rejected.Response.StatusCode);
        Assert.Equal(3, sends);

        clock.Advance(TimeSpan.FromSeconds(1));
        var recovered = Context();
        Task pending = proxy.ForwardAsync(recovered);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var competing = Context();
        await proxy.ForwardAsync(competing);
        Assert.Equal(503, competing.Response.StatusCode);
        release.SetResult();
        await pending;
        Assert.Equal(200, recovered.Response.StatusCode);
        Assert.Equal(4, sends);
        Assert.Contains("sqlobserver.gateway.circuit.events:state=open", metrics);
        Assert.Contains("sqlobserver.gateway.circuit.events:state=half_open", metrics);
        Assert.Contains("sqlobserver.gateway.circuit.events:state=closed", metrics);
        Assert.Equal(2, metrics.Count(name => name == "sqlobserver.gateway.circuit.events:state=rejected"));
        Assert.Equal(3, metrics.Count(name => name == "sqlobserver.gateway.upstream.failures:operation=mcp,reason=network"));
        Assert.Equal(4, metrics.Count(name => name == "sqlobserver.gateway.upstream.duration:operation=mcp"));
        Assert.DoesNotContain(metrics, name => name.StartsWith("sqlobserver.gateway.upstream.retries", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadinessRetriesOnceAndReportsItsOwnLatencyAndFailure()
    {
        var metrics = new ConcurrentBag<string>();
        using var listener = Listen(metrics);
        int sends = 0;
        using var http = new HttpClient(new Upstream((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            int status = ++sends == 1 ? 503 : 200;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        }));
        using var proxy = new GatewayProxy(http, Options, new Identity());
        var result = Assert.IsAssignableFrom<IStatusCodeHttpResult>(await proxy.ReadyAsync(CancellationToken.None));
        Assert.Equal(200, result.StatusCode);
        await proxy.ReadyAsync(CancellationToken.None);
        Assert.Equal(2, sends);
        Assert.Single(metrics, name => name == "sqlobserver.gateway.upstream.retries:operation=readiness");
        Assert.Single(metrics, name => name == "sqlobserver.gateway.upstream.failures:operation=readiness,reason=status");
        Assert.Equal(2, metrics.Count(name => name == "sqlobserver.gateway.upstream.duration:operation=readiness"));
    }

    [Fact]
    public async Task ServerTokenRejectionAndUnavailableCredentialsProduceDistinctAuthMetrics()
    {
        var metrics = new ConcurrentBag<string>();
        using var listener = Listen(metrics);
        int sends = 0;
        using var http = new HttpClient(new Upstream((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }));
        using var rejectedProxy = new GatewayProxy(http, Options, new Identity());
        using var failedProxy = new GatewayProxy(http, Options, new UnavailableIdentity());
        var rejected = Context();
        await rejectedProxy.ForwardAsync(rejected);
        Assert.Equal(401, rejected.Response.StatusCode);
        var unavailable = Context();
        await failedProxy.ForwardAsync(unavailable);
        Assert.Equal(503, unavailable.Response.StatusCode);
        Assert.Equal(1, sends);
        Assert.Single(metrics, name => name == "sqlobserver.gateway.authentication.failures:stage=upstream");
        Assert.Single(metrics, name => name == "sqlobserver.gateway.authentication.failures:stage=token_exchange");
    }

    [Fact]
    public void LateSuccessCannotCloseANewerCircuitAndCancelledRecoveryDoesNotBlockIt()
    {
        var clock = new CircuitClock();
        var circuit = new UpstreamCircuit(clock);
        Assert.True(circuit.TryEnter(out long late));
        for (int i = 0; i < 3; i++)
        {
            Assert.True(circuit.TryEnter(out long current));
            circuit.Complete(current, false);
        }
        circuit.Complete(late, true);
        Assert.False(circuit.TryEnter(out _));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(circuit.TryEnter(out long probe));
        circuit.Complete(probe, null);
        Assert.False(circuit.TryEnter(out _));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(circuit.TryEnter(out probe));
        circuit.Complete(probe, true);
        Assert.True(circuit.TryEnter(out _));
    }

    private static MeterListener Listen(ConcurrentBag<string> metrics)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == ObservabilityContract.GatewayServiceName)
                    l.EnableMeasurementEvents(instrument);
            }
        };
        void Record<T>(Instrument instrument, T _, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
            where T : struct => metrics.Add(instrument.Name + ":" +
                string.Join(",", tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}")));
        listener.SetMeasurementEventCallback<long>(Record);
        listener.SetMeasurementEventCallback<double>(Record);
        listener.Start();
        return listener;
    }

    private sealed class CircuitClock : TimeProvider
    {
        private long _timestamp;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan interval) => _timestamp += interval.Ticks;
    }

    [Fact]
    public async Task CancellationReleasesUpstreamSlotAndConcurrentCallsAreBounded()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Upstream(async (_, ct) =>
        {
            received.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Response("{}");
        }));
        using var proxy = new GatewayProxy(http, Options with { TimeoutSeconds = 1 }, new Identity());
        var slow = Context();
        Task pending = proxy.ForwardAsync(slow);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var limited = Context();
        await proxy.ForwardAsync(limited);
        Assert.Equal(429, limited.Response.StatusCode);
        await pending;
        Assert.Equal(504, slow.Response.StatusCode);
    }

    [Fact]
    public void AmbiguousJsonRpcFramesCannotReachSdk()
    {
        Assert.Null(GatewayProtocol.Parse("""[{"jsonrpc":"2.0","method":"ping","id":1}]"""u8.ToArray()));
        Assert.Throws<JsonException>(() => GatewayProtocol.Parse("""{"jsonrpc":"2.0","method":"ping","method":"tools/call"}"""u8.ToArray()));
        Assert.Null(GatewayProtocol.Parse("""{"jsonrpc":"2.0","method":"ping","METHOD":"tools/call"}"""u8.ToArray()));
        Assert.Null(GatewayProtocol.Parse("""{"jsonrpc":"2.0","method":"tools/call","params":{"name":"list_instances","NAME":"other"}}"""u8.ToArray()));
    }

    [Fact]
    public void DiscoveryWithholdsUnexpectedUpstreamToolsAndVersions()
    {
        var tools = new GatewayProtocol("tools/list", null);
        Assert.False(tools.AcceptsResponse("application/json", """{"result":{"tools":[{"name":"unregistered_tool"}]}}"""u8.ToArray()));
        Assert.False(tools.AcceptsResponse("text/event-stream",
            "event: message\ndata: {\"result\":{\"tools\":[{\"name\":\"unregistered_tool\"}]}}\n\n"u8.ToArray()));
        var initialize = new GatewayProtocol("initialize", null);
        Assert.False(initialize.AcceptsResponse("application/json", """{"result":{"serverInfo":{"version":"unexpected"}}}"""u8.ToArray()));
    }

    private static DefaultHttpContext Context()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream("""{"jsonrpc":"2.0","method":"ping","id":1}"""u8.ToArray());
        ctx.Response.Body = new MemoryStream();
        ctx.Response.Headers["X-Correlation-ID"] = Guid.NewGuid().ToString("D");
        return ctx;
    }

    private static HttpResponseMessage Response(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class UnavailableIdentity : IUpstreamIdentity
    {
        public Task AuthorizeAsync(HttpContext context, HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new AuthenticationFailedException("Unavailable token service");
    }

    private sealed class Identity : IUpstreamIdentity
    {
        public Task AuthorizeAsync(HttpContext context, HttpRequestMessage request, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Upstream(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
