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

    public void Observe(ReviewSlotAdmissionDecision decision, int activeSlots, DateTime now)
    {
        if (decision.LoadPerCore is not { } load) return;
        var state = decision.Admitted ? "open" : "closed";
        lock (_sync)
        {
            if (state != _state) _since = now;
            _state = state;
            _loadPerCore = load;
            _activeSlots = activeSlots;
        }
    }

    /// <summary>The gate with the threshold in force now, or null before the first load decision.</summary>
    public ClaimLoadGateDto? Snapshot(double threshold, string thresholdSource, DateTime now)
    {
        lock (_sync)
        {
            if (_state is null) return null;
            return new ClaimLoadGateDto(_state, _loadPerCore, threshold,
                _state == "closed" ? Math.Max(0, (long)(now - _since).TotalSeconds) : 0,
                _since, _activeSlots, thresholdSource);
        }
    }
}
