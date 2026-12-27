using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>Bounded, process-local provider circuit. Expiry permits a recovery attempt.</summary>
public sealed class ProviderRoutingHealth(TimeProvider? timeProvider = null, ILogger<ProviderRoutingHealth>? logger = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly Dictionary<string, Queue<(DateTimeOffset At, string Cause)>> _samples = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _blockedUntil = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Counts an outage as failed and a call that ended normally as successful. Any other
    /// <see cref="ProviderCallCauses">cause</see> says nothing about the provider and is ignored.
    /// </summary>
    public void Observe(string provider, string cause)
    {
        var failed = ProviderOutagePolicy.IsOutage(cause);
        if (!failed && cause != ProviderCallCauses.Completed) return;
        DateTimeOffset until;
        string causes;
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            if (!_samples.TryGetValue(provider, out var samples)) _samples[provider] = samples = new();
            while (samples.TryPeek(out var first) && (now - first.At > TimeSpan.FromMinutes(15) || samples.Count >= 20))
                samples.Dequeue();
            samples.Enqueue((now, cause));
            if (!failed)
            {
                _blockedUntil.Remove(provider);
                return;
            }
            var outages = samples.Where(sample => ProviderOutagePolicy.IsOutage(sample.Cause)).ToArray();
            if (samples.Count < 5 || outages.Length * 2 < samples.Count) return;
            _blockedUntil[provider] = until = now.AddMinutes(2);
            causes = string.Join(", ", outages.GroupBy(sample => sample.Cause)
                .Select(group => $"{group.Key}={group.Count()}"));
            samples.Clear();
        }
        logger?.LogWarning("provider_circuit_open provider={Provider} until={Until:O} causes={Causes}",
            provider, until, causes);
    }

    public string? UnavailableReason(string provider)
    {
        lock (_sync)
            return _blockedUntil.TryGetValue(provider, out var until) && until > _time.GetUtcNow()
                ? $"provider error rate circuit open until {until:O}" : null;
    }
}
