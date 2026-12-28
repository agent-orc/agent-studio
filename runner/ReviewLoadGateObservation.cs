using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// AGT-4781: the review role's claim load gate for its heartbeat. Review
/// admission checks load immediately before each claim instead of over a
/// sustained interval, so the gate is the last admission decision that
/// compared load with the threshold: closed while load stays at or above it.
/// Decisions about slots, disk or a missing sample leave the gate unchanged.
/// </summary>
internal sealed class ReviewLoadGateObservation
{
    private readonly object _sync = new();
    private string? _state;
    private double _loadPerCore;
    private DateTime _since;
    private int _activeSlots;
    private HostMemoryAdmissionDecision? _memory;

    public void Observe(ReviewSlotAdmissionDecision decision, int activeSlots, DateTime now)
    {
        if (decision.LoadPerCore is not { } load) return;
        var state = decision.Admitted ? "open" : "closed";
        lock (_sync)
        {
            if (state != _state || decision.Memory?.Reason != _memory?.Reason) _since = now;
            _state = state;
            _loadPerCore = load;
            _activeSlots = activeSlots;
            _memory = decision.Memory;
        }
    }

    /// <summary>The gate with the threshold in force now, or null before the first load decision.</summary>
    public ClaimLoadGateDto? Snapshot(double threshold, string thresholdSource, DateTime now)
    {
        lock (_sync)
        {
            if (_state is null) return null;
            return ClaimGateSnapshot.WithMemory(new ClaimLoadGateDto(_state, _loadPerCore, threshold,
                _state == "closed" ? Math.Max(0, (long)(now - _since).TotalSeconds) : 0,
                _since, _activeSlots, thresholdSource), _memory);
        }
    }
}

/// <summary>
/// AGT-4234: one way for both roles to put the memory half of admission on the
/// claim gate the waiting line and Operations read. A closed gate names its
/// typed reason: memory when memory closed it, load otherwise. An open gate
/// names one only when a throttled worker explains the host's pressure (AGT-5623).
/// </summary>
internal static class ClaimGateSnapshot
{
    public static ClaimLoadGateDto WithMemory(ClaimLoadGateDto gate, HostMemoryAdmissionDecision? memory)
        => gate with
        {
            Reason = gate.State == "closed" ? memory?.Reason ?? ClaimGateReasons.Load
                : memory?.ThrottledWorker is null ? null : ClaimGateReasons.WorkerThrottled,
            ThrottledWorker = memory?.ThrottledWorker?.Worker,
            MemoryAvailableBytes = memory?.AvailableBytes,
            MinimumMemoryAvailableBytes = memory?.MinimumAvailableBytes,
            MemoryPressureAvg10 = memory?.PressureAvg10,
            MaximumMemoryPressureAvg10 = memory is null ? null : HostMemoryAdmission.MaximumPressureSomeAvg10,
            MemoryFactsMissing = memory is { MissingFacts.Count: > 0 } ? memory.MissingFacts : null,
        };
}
