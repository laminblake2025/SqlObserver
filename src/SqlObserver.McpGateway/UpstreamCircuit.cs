namespace SqlObserver.McpGateway;

/// <summary>Each permit covers one client request. Outcomes from previous open/closed cycles
/// cannot reset a newer cycle. After cooldown only one request can test the upstream.</summary>
internal sealed class UpstreamCircuit(TimeProvider clock)
{
    private readonly Lock _sync = new();
    private int _failures;
    private int _delaySeconds;
    private long _openedAt;
    private bool _testing;
    private long _generation;

    internal bool TryEnter(out long generation)
    {
        lock (_sync)
        {
            generation = _generation;
            if (_delaySeconds == 0) return true;
            if (_testing || clock.GetElapsedTime(_openedAt).TotalSeconds < _delaySeconds)
            {
                GatewayHost.CircuitEvents.Add(1, new KeyValuePair<string, object?>("state", "rejected"));
                return false;
            }
            _testing = true;
            GatewayHost.CircuitEvents.Add(1, new KeyValuePair<string, object?>("state", "half_open"));
            return true;
        }
    }

    internal void Complete(long generation, bool? healthy)
    {
        lock (_sync)
        {
            if (generation != _generation) return;
            if (healthy == true)
            {
                _failures = 0;
                if (!_testing) return;
                _delaySeconds = 0;
                _testing = false;
                _generation++;
                GatewayHost.CircuitEvents.Add(1, new KeyValuePair<string, object?>("state", "closed"));
            }
            else if (_testing || healthy == false && ++_failures >= 3)
            {
                // An abandoned recovery probe releases its reservation and applies cooldown.
                _delaySeconds = Math.Clamp(2 * _delaySeconds, 1, 60);
                _openedAt = clock.GetTimestamp();
                _testing = false;
                _generation++;
                GatewayHost.CircuitEvents.Add(1, new KeyValuePair<string, object?>("state", "open"));
            }
        }
    }
}
