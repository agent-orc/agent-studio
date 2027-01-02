using AgentStudio.Review;

namespace AgentStudio.Clients;

/// <summary>
/// AGT-5431: reads the facts for <see cref="HostStartMemoryPolicy"/> and
/// serializes the last check with the lease acquire, so a coding claim and a
/// review claim of the same machine cannot both spend the same memory. Starts
/// come from the active leases and readings from the telemetry store. Both are
/// durable, so a server restart gives the same answer.
/// </summary>
public sealed class HostStartAdmission(
    AttemptAuthorityService authority,
    V1ReviewExecutorRegistry registry,
    HostTelemetryStore telemetry,
    IConfiguration configuration,
    TimeProvider time)
{
    private readonly object _startGate = new();

    /// <summary>Whether the machine of this runner may receive one more run now.</summary>
    /// <param name="hostId">The machine to assume while the runner is not registered.</param>
    public HostAdmissionVerdict Decide(string runnerId, string hostId)
    {
        var settings = new HostStartMemorySettings(
            configuration.GetValue("HostStarts:ReservedMemoryMiB", 6144L),
            Math.Max(0, configuration.GetValue("HostStarts:SettleMinutes", 10)));
        var now = time.GetUtcNow().UtcDateTime;
        // A runner that has not registered since a server restart is placed by its lease.
        var registered = registry.ListCapabilitySnapshots()
            .ToDictionary(snapshot => snapshot.RunnerId, snapshot => snapshot.HostId, StringComparer.Ordinal);
        var host = registered.GetValueOrDefault(runnerId, hostId);
        bool OnHost(string? id) => string.Equals(id, host, StringComparison.OrdinalIgnoreCase);

        var active = authority.ReadExecutionLeases().Attempts
            .Where(lease => OnHost(registered.GetValueOrDefault(lease.ExecutorId) ?? lease.HostId))
            .ToArray();
        var recent = active.Where(lease => now - lease.AcquiredAt < settings.SettleTime)
            .Select(lease => lease.AcquiredAt).ToArray();
        var reading = registered.Where(runner => OnHost(runner.Value)).Select(runner => runner.Key)
            .Concat(active.Select(lease => lease.ExecutorId))
            .Append(runnerId)
            .Distinct(StringComparer.Ordinal)
            .Select(telemetry.Latest)
            .Select(sample => sample is { MemoryTotalBytes: { } total, MemoryAvailableBytes: { } available }
                ? new HostMemoryReading(total, available, sample.Timestamp.ToUniversalTime()) : null)
            .OfType<HostMemoryReading>()
            .MaxBy(sample => sample.ObservedAt);
        return HostStartMemoryPolicy.Decide(settings, new HostStartMemoryFacts(
            host, reading, active.Length, recent.Length, recent.Length == 0 ? null : recent.Min(), now));
    }

    /// <summary>
    /// Runs <paramref name="acquire"/> when the machine may receive one more
    /// run; otherwise returns null and the refusal. No other start of any
    /// machine is decided in between.
    /// </summary>
    public T? TryStart<T>(string runnerId, string hostId, Func<T> acquire, out HostAdmissionVerdict verdict)
        where T : class
    {
        lock (_startGate)
        {
            verdict = Decide(runnerId, hostId);
            return verdict.Admitted ? acquire() : null;
        }
    }
}
