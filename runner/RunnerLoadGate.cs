namespace AgentRunner;

/// <summary>
/// Sustained load/core evidence for the coding host. Fresh work also passes
/// the immediate host resource admission policy.
/// </summary>
public sealed class RunnerLoadGate
{
    private double _threshold;
    private readonly TimeSpan _sustainedFor;
    private DateTime? _highSince;
    private DateTime? _closedSince;
    private DateTime? _openSince;
    private double _lastNormalized;
    private bool _reported;

    public RunnerLoadGate(double threshold = 1.5, TimeSpan? sustainedFor = null)
    {
        _threshold = threshold;
        _sustainedFor = sustainedFor ?? TimeSpan.FromMinutes(2);
    }

    public double Threshold => _threshold;

    /// <summary>
    /// AGT-4781: adopt a changed threshold without a restart. The next
    /// observation compares against it: a closed gate opens once load is at or
    /// below the new value, and an open gate closes after the sustained
    /// interval above it. Returns whether the threshold changed.
    /// </summary>
    public bool SetThreshold(double threshold)
    {
        if (!double.IsFinite(threshold) || threshold <= 0 || threshold == _threshold) return false;
        _threshold = threshold;
        return true;
    }

    public RunnerLoadGateDecision Observe(HostTelemetrySample? sample, DateTime now)
    {
        // Freshness belongs to the immediate claim and start admission
        // (HostAdmissionPolicy.DecideResources); this gate tracks sustained
        // load over minutes and keeps the last sample's evidence.
        if (sample?.Load1 is not { } load || !double.IsFinite(load) || load < 0 || sample.CpuCores <= 0)
        {
            return Decide(now);
        }

        var normalized = load / sample.CpuCores;
        _lastNormalized = normalized;
        if (normalized <= _threshold)
        {
            var wasClosed = _closedSince is not null;
            var closedFor = wasClosed ? now - _closedSince!.Value : TimeSpan.Zero;
            _highSince = null;
            _closedSince = null;
            _openSince = wasClosed ? now : _openSince ?? now;
            _reported = false;
            return new(false, normalized, closedFor, false, _openSince, wasClosed);
        }

        _highSince ??= now;
        _openSince ??= now;
        return Decide(now);
    }

    private RunnerLoadGateDecision Decide(DateTime now)
    {
        if (_highSince is null)
            return new(false, _lastNormalized, TimeSpan.Zero, false, _openSince ??= now);
        var duration = now - _highSince.Value;
        var throttled = duration >= _sustainedFor;
        var emit = throttled && !_reported;
        if (emit)
        {
            _reported = true;
            _closedSince = now;
            _openSince = null;
        }
        return new(throttled, _lastNormalized, duration, emit,
            throttled ? _closedSince : _openSince);
    }
}

public sealed record RunnerLoadGateDecision(
    bool Throttle,
    double LoadPerCore,
    TimeSpan SustainedFor,
    bool EmitEvent,
    DateTime? Since = null,
    bool EmitOpenEvent = false);
