using System.Buffers;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Identity;
using SqlObserver.Application.Ports;
using SqlObserver.Mcp;

namespace SqlObserver.McpGateway;

internal sealed class GatewayProxy(HttpClient http, GatewayOptions options, IUpstreamIdentity identity, TimeProvider? clock = null) : IDisposable
{
    internal const int RequestLimit = 65_536;
    private readonly SemaphoreSlim _slots = new(options.ConcurrencyLimit);
    private readonly SemaphoreSlim _probe = new(1);
    private DateTimeOffset _nextProbe;
    private bool _lastReady;
    private readonly UpstreamCircuit _circuit = new(clock ?? TimeProvider.System);
    private static readonly string Version = typeof(GatewayProxy).Assembly.GetName().Version!.ToString();

    internal async Task<IResult> ReadyAsync(CancellationToken cancellationToken)
    {
        // Coalesce concurrent probes. No caller credential is sent to the readiness endpoint.
        await _probe.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (DateTimeOffset.UtcNow >= _nextProbe)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    _lastReady = await ProbeAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    GatewayHost.UpstreamFailures.Add(1, Label("operation", "readiness"), Label("reason", "timeout"));
                    _lastReady = false;
                }
                _nextProbe = DateTimeOffset.UtcNow.AddSeconds(3);
            }
            return Results.StatusCode(_lastReady ? 200 : 503);
        }
        finally { _probe.Release(); }
    }

    private async Task<bool> ProbeAsync(CancellationToken ct)
    {
        // Readiness is an idempotent GET. Allow one retry within the original deadline.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (attempt != 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
                GatewayHost.Retries.Add(1, Label("operation", "readiness"));
            }
            long start = Stopwatch.GetTimestamp();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(options.Upstream, "/health/ready"));
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return true;
                GatewayHost.UpstreamFailures.Add(1, Label("operation", "readiness"), Label("reason", "status"));
                if ((int)response.StatusCode is not (502 or 503 or 504 or 408)) return false;
            }
            catch (HttpRequestException)
            {
                GatewayHost.UpstreamFailures.Add(1, Label("operation", "readiness"), Label("reason", "network"));
            }
            finally { GatewayHost.UpstreamDuration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, Label("operation", "readiness")); }
        }
        return false;
    }

    internal async Task ForwardAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers.Allow = "POST";
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        if (!context.Request.HasJsonContentType())
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        if (!_slots.Wait(0))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        CancellationToken ct = timeout.Token;
        try
        {
            byte[]? input = await ReadBoundedAsync(context.Request.Body, RequestLimit, ct).ConfigureAwait(false);
            if (input is null)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            GatewayProtocol? frame = GatewayProtocol.Parse(input);
            if (frame is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Items["gateway.method"] = frame.Method;
            context.Items["gateway.tool"] = frame.Tool;
            using var outgoing = new HttpRequestMessage(HttpMethod.Post, options.Upstream) { Content = new ByteArrayContent(input) };
            outgoing.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            outgoing.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (!CopyProtocolHeaders(context.Request, frame, outgoing))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            outgoing.Headers.Add("X-SqlObserver-Gateway-Version", Version);
            outgoing.Headers.Add("X-Correlation-ID", context.Response.Headers["X-Correlation-ID"].ToString());
            GatewayReply reply = await ForwardOnceAsync(context, frame, outgoing, ct).ConfigureAwait(false);
            context.Response.StatusCode = reply.Status;
            if (reply.Body is not null)
            {
                context.Response.ContentType = reply.MediaType;
                context.Response.ContentLength = reply.Body.Length;
                await context.Response.Body.WriteAsync(reply.Body, ct).ConfigureAwait(false);
            }
        }
        catch (JsonException) { context.Response.StatusCode = StatusCodes.Status400BadRequest; }
        catch (BadHttpRequestException e) { context.Response.StatusCode = e.StatusCode; }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
        }
        finally { _slots.Release(); }
    }

    private static bool CopyProtocolHeaders(HttpRequest incoming, GatewayProtocol frame, HttpRequestMessage outgoing)
    {
        var headers = incoming.Headers;
        if (headers.ContainsKey("Mcp-Session-Id")) return false;
        if (headers.TryGetValue("Mcp-Protocol-Version", out var version))
        {
            if (version.Count != 1 || version[0] is not (McpCatalog.CurrentProtocolVersion or McpCatalog.DownlevelProtocolVersion)) return false;
            outgoing.Headers.Add("Mcp-Protocol-Version", version[0]);
        }
        foreach ((string key, string? expected) in new[] { ("Mcp-Method", frame.Method), ("Mcp-Name", frame.Tool) })
        {
            if (!headers.TryGetValue(key, out var supplied)) continue;
            if (expected is null || supplied.Count != 1 || supplied[0] != expected) return false;
            outgoing.Headers.Add(key, expected);
        }
        return true;
    }

    private sealed record GatewayReply(int Status, string? MediaType = null, byte[]? Body = null);

    private async Task<GatewayReply> ForwardOnceAsync(HttpContext context, GatewayProtocol frame, HttpRequestMessage outgoing, CancellationToken ct)
    {
        if (!_circuit.TryEnter(out long generation)) return new(503);
        bool? healthy = null;
        long start = 0;
        try
        {
            await identity.AuthorizeAsync(context, outgoing, ct).ConfigureAwait(false);
            start = Stopwatch.GetTimestamp();
            using var response = await http.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                healthy = status is >= 400 and < 500;
                if (status == 401) GatewayHost.AuthenticationFailures.Add(1, Label("stage", "upstream"));
                if (healthy == false) Failure("status");
                return new(status is >= 400 and <= 599 ? status : 502);
            }
            if (status is 202 or 204)
            {
                healthy = true;
                return new(status);
            }
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is "application/json" or "text/event-stream")
            {
                using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[]? bytes = await ReadBoundedAsync(stream, McpQueryBounds.MaximumResponseBytes, ct).ConfigureAwait(false);
                if (bytes is not null && frame.AcceptsResponse(mediaType, bytes))
                {
                    healthy = true;
                    return new(status, mediaType, bytes);
                }
            }
            healthy = false;
            Failure("protocol");
            return new(502);
        }
        catch (Exception e) when (e is AuthenticationFailedException || start == 0 && e is (HttpRequestException or IOException))
        {
            GatewayHost.AuthenticationFailures.Add(1, Label("stage", "token_exchange"));
            return new(503);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            healthy = false;
            Failure("network");
            return new(502);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            // Only upstream execution deadlines signal unhealthy server transport.
            if (start != 0)
            {
                healthy = false;
                Failure("timeout");
            }
            else GatewayHost.AuthenticationFailures.Add(1, Label("stage", "token_exchange"));
            throw;
        }
        finally
        {
            if (start != 0)
                GatewayHost.UpstreamDuration.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, Label("operation", "mcp"));
            _circuit.Complete(generation, healthy);
        }
    }

    private static void Failure(string reason) =>
        GatewayHost.UpstreamFailures.Add(1, Label("operation", "mcp"), Label("reason", reason));

    private static KeyValuePair<string, object?> Label(string key, string value) => new(key, value);

    private static async Task<byte[]?> ReadBoundedAsync(Stream source, int maximum, CancellationToken ct)
    {
        using var result = new MemoryStream();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int read;
            while ((read = await source.ReadAsync(chunk.AsMemory(0, 8192), ct).ConfigureAwait(false)) != 0)
            {
                if (result.Length + read > maximum) return null;
                result.Write(chunk, 0, read);
            }
            return result.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(chunk, clearArray: true); }
    }

    public void Dispose()
    {
        _slots.Dispose();
        _probe.Dispose();
    }
}
