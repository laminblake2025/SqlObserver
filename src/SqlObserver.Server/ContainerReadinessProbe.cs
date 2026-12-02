namespace SqlObserver.Server;

internal static class ContainerReadinessProbe
{
    public static async Task<int> CheckAsync()
    {
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        try
        {
            using HttpResponseMessage response = await client.GetAsync(
                "http://127.0.0.1:9000/health/ready", HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return 0;
            Console.Error.WriteLine($"Readiness endpoint returned HTTP {(int)response.StatusCode}.");
        }
        catch (HttpRequestException)
        {
            Console.Error.WriteLine("Could not reach the loopback readiness endpoint.");
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("The loopback readiness check timed out.");
        }

        return 1;
    }
}
