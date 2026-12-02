using SqlObserver.Application.Ports;
using SqlObserver.Observability;

namespace SqlObserver.Collector;

/// <summary>A port-free container probe. The health check also checks freshness to detect a stalled process.</summary>
internal sealed class CollectorHealthWorker(IRepositoryReadinessMonitor readiness, IConfiguration configuration) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string path = configuration["SqlObserver:Collector:HealthFile"]!;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Collector health file must be an absolute path.");
        File.Delete(path);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var status = await readiness.CheckAsync(new RepositoryCallTimeout(TimeSpan.FromSeconds(5)), stoppingToken).ConfigureAwait(false);
                if (status.IsReady)
                    await File.WriteAllTextAsync(path, "ready\n", stoppingToken).ConfigureAwait(false);
                else
                    File.Delete(path);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
