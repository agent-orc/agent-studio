using AgentRunner.WorkContainers;

namespace AgentRunner;

/// <summary>One sample of a worker cgroup's memory files. Limits and counter are negative when unknown.</summary>
internal sealed record WorkerMemoryReading(
    long MaxBytes, long HighBytes, long HighEvents, double SomeAvg10, double SomeAvg60);

/// <summary>
/// Decides from consecutive samples whether the kernel throttles a worker at
/// <c>memory.high</c> (AGT-5623): the <c>high</c> counter grew in every sample
/// of the last 60 seconds and <c>some avg60</c> is at or above 40 percent.
/// </summary>
internal sealed class WorkerThrottleWindow
{
    internal static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan ThrottledFor = TimeSpan.FromSeconds(60);
    /// <summary>A longer gap between two samples proves nothing about the time between them.</summary>
    internal static readonly TimeSpan MaximumGap = SampleInterval * 2;
    internal const double MinimumPressureAvg60 = 40;

    private DateTime _growingSince;
    private DateTime _lastAt;
    private long? _lastHighEvents;

    public bool Observe(DateTime now, WorkerMemoryReading reading)
    {
        var grew = _lastHighEvents is { } last && reading.HighEvents > last && now - _lastAt <= MaximumGap;
        if (!grew) _growingSince = now;
        _lastAt = now;
        _lastHighEvents = reading.HighEvents;
        return grew && now - _growingSince >= ThrottledFor && reading.SomeAvg60 >= MinimumPressureAvg60;
    }

    /// <summary>Forgets what was seen, so only another full throttled minute counts.</summary>
    public void Reset() => _lastHighEvents = null;
}

internal enum WorkerMemoryAction
{
    Raise,
    Wait,
    Stop,
}

/// <param name="Obstacle">Why no raise is possible; null for a raise.</param>
internal sealed record WorkerMemoryDecision(
    WorkerMemoryAction Action, long MaxBytes, long HighBytes, string? Obstacle = null);

/// <summary>What happens to a throttled worker. Pure: limits, host memory and the elapsed wait in, action out.</summary>
internal static class WorkerMemoryRaisePolicy
{
    internal const double RaiseFactor = 1.5;
    internal const int MaximumRaises = 2;
    internal static readonly TimeSpan WaitForMemory = TimeSpan.FromMinutes(5);

    internal const string RaisesUsed = "raises-used";
    internal const string HostMemoryShort = "host-memory";
    internal const string RaiseRefused = "raise-refused";

    public static WorkerMemoryDecision Decide(
        long maxBytes, long highBytes, int raises, HostMemory host, bool raiseRefused, TimeSpan waited)
    {
        var raised = WorkerCgroup.PageAlignedMemory((long)(maxBytes * RaiseFactor));
        var spare = host.AvailableBytes - WorkerResourceEnvelope.HostReserve(host.TotalBytes);
        var obstacle = raises >= MaximumRaises ? RaisesUsed
            : raiseRefused ? RaiseRefused
            : host.TotalBytes <= 0 || spare < raised - maxBytes ? HostMemoryShort
            : null;
        if (obstacle is null)
            return new(WorkerMemoryAction.Raise, raised,
                WorkerCgroup.PageAlignedMemory((long)(raised * WorkerResourceEnvelope.MemoryHighFraction)));
        return new(waited >= WaitForMemory ? WorkerMemoryAction.Stop : WorkerMemoryAction.Wait,
            maxBytes, highBytes, obstacle);
    }
}
