using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

public enum ReviewParallelismAction { Hold, Raise, Lower }

/// <summary>
/// One evaluation of the adaptive review-parallelism policy: the value this
/// card recommends running the review plane at, and why. This is a
/// recommendation only. Applying it means an operator (or an explicitly
/// opted-in executor) runs the AGT-2628 sanctioned command,
/// <c>sudo agent-runner-deploy config review RUNNER_MAX_PARALLELISM &lt;value&gt;</c>,
/// which this card does not invoke automatically - see
/// docs/system/domains/runner.md and the AGT-2645 results dossier for why
/// the actual execution step is a deliberate follow-up, not a default.
/// </summary>
public sealed record AdaptiveReviewParallelismDecision(
    ReviewParallelismAction Action,
    int RecommendedParallelism,
    string Reason);

public sealed record AdaptiveReviewParallelismOptions
{
    /// <summary>Steady-state target once the queue has drained. Matches the pre-AGT-2645 operating point (parallelism 2).</summary>
    public int BaselineParallelism { get; init; } = 2;

    /// <summary>Queue depth required for any adaptive raise. A stagnant queue below it never raises (AGT-3073).</summary>
    public int RaiseQueueDepthThreshold { get; init; } = 5;

    /// <summary>Whether a stagnant queue at or above <see cref="RaiseQueueDepthThreshold"/> may raise. <c>false</c> holds while the queue is stagnant, because stagnation under load usually means the host is already overbooked.</summary>
    public bool RaiseOnStagnation { get; init; } = true;

    /// <summary>Minimum time between two raises (and between a raise and a subsequent lower), so a single burst cannot ratchet parallelism up in lockstep with every poll tick.</summary>
    public TimeSpan RaiseCooldown { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Minimum time between two lowers. Longer than <see cref="RaiseCooldown"/>: scaling down is the flap-prone direction, since a drained queue can refill on the next completion wave.</summary>
    public TimeSpan LowerCooldown { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How long the queue must have been continuously empty before a lower is considered at all.</summary>
    public TimeSpan DrainedIdleBeforeLower { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Relative growth of the rolling review duration over the duration at the baseline operating point that identifies a regression.</summary>
    public double SlowdownThreshold { get; init; } = 0.25;

    /// <summary>Role-cgroup throttled wall-time share required to attribute slowdown to CPU supply.</summary>
    public double HighThrottledShareThreshold { get; init; } = 0.10;

    /// <summary>Review host 1-minute load average per CPU core at or above which the host has no headroom for another review.</summary>
    public double MaxLoadPerCore { get; init; } = 1.0;

    /// <summary>Share of review host memory that must stay available (MemAvailable / MemTotal) for the host to have headroom.</summary>
    public double MinAvailableMemoryShare { get; init; } = 0.15;

    /// <summary>
    /// CPU cores kept free for merge checks on a machine where a gate executor
    /// reports beside review executors (AGT-4653, KORI). Review raises on that
    /// machine stop once all co-located review recommendations would need more
    /// than the remaining cores at <see cref="AdaptiveReviewParallelismPolicy.MinimumCoresPerReview"/> each.
    /// </summary>
    public double GateReserveCores { get; init; } = 4.0;

    public static readonly AdaptiveReviewParallelismOptions Default = new();
}

/// <summary>
/// AGT-4653: what one review executor shares with the other review executors
/// on its machine (containers on one VM). <see cref="PeerRecommendations"/> is
/// the sum of the other co-located executors' current recommendations;
/// <see cref="GateReserveCores"/> is zero unless a gate executor reports from
/// the same machine.
/// </summary>
public sealed record ReviewMachineShare(int MachineCores, double GateReserveCores, int PeerRecommendations)
{
    /// <summary>Review slots this executor may hold before the machine, minus the gate reserve, is fully booked.</summary>
    public int SupportedSlots => Math.Max(0,
        (int)Math.Floor(Math.Max(0, MachineCores - GateReserveCores)
                        / AdaptiveReviewParallelismPolicy.MinimumCoresPerReview)
        - PeerRecommendations);

    public string Describe()
        => $"machine has {MachineCores} cores"
           + (GateReserveCores > 0 ? $", {GateReserveCores:0.#} reserved for gate merge checks" : string.Empty)
           + $", co-located review executors hold {PeerRecommendations} slots";
}

/// <summary>
/// Pure raise/hold/lower decision for the review plane's parallelism ceiling.
/// Two-sided hysteresis (distinct raise vs. lower cooldowns, plus a sustained-empty
/// requirement before lowering) keeps a queue oscillating around the raise threshold
/// from ratcheting parallelism up and down every poll tick. A raise needs proven
/// host headroom: a fresh plane budget and no saturation signal (AGT-3073).
/// </summary>
public static class AdaptiveReviewParallelismPolicy
{
    public const int SanctionedMin = 1;
    public const int SanctionedMax = 6;
    public const double MinimumCoresPerReview = 2.0;

    public static AdaptiveReviewParallelismDecision Evaluate(
        int currentRecommendation,
        int queueDepth,
        bool isStagnant,
        DateTime nowUtc,
        DateTime? lastChangeAtUtc,
        DateTime? queueEmptySinceUtc,
        AdaptiveReviewParallelismOptions? options = null,
        Contract.ReviewPlaneBudgetDto? planeBudget = null,
        double? durationAtBaselineSeconds = null,
        Contract.HostTelemetrySnapshotDto? hostTelemetry = null,
        ReviewMachineShare? machineShare = null)
    {
        var opts = options ?? AdaptiveReviewParallelismOptions.Default;
        var current = Math.Clamp(
            currentRecommendation,
            planeBudget is null ? SanctionedMin : 0,
            SanctionedMax);
        var sinceLastChange = lastChangeAtUtc is { } last ? nowUtc - last : TimeSpan.Zero;
        var planeCeiling = planeBudget is null
            ? SanctionedMax
            : Math.Clamp(
                (int)Math.Floor(planeBudget.PlaneCpuCores / MinimumCoresPerReview),
                0,
                SanctionedMax);

        if (current > planeCeiling)
        {
            return new AdaptiveReviewParallelismDecision(
                ReviewParallelismAction.Lower,
                planeCeiling,
                PlaneReason("ceiling reduced", planeBudget!, planeCeiling));
        }

        var pressure = PressureSignals(opts, planeBudget, durationAtBaselineSeconds, hostTelemetry);
        var saturated = pressure.Count > 0;
        var pressureReason = string.Join(", ", pressure);

        if (saturated && current > opts.BaselineParallelism)
        {
            return sinceLastChange >= opts.LowerCooldown
                ? new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Lower,
                    Math.Max(opts.BaselineParallelism, current - 1),
                    $"host saturated: {pressureReason}; returning toward the baseline ({opts.BaselineParallelism})")
                : new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"host saturated: {pressureReason}; waiting for lower cooldown");
        }

        // AGT-2848: an operator-raised baseline (AutoReviewQueueAdaptiveParallelism:
        // BaselineParallelism) used to only reach a running recommendation seeded
        // below it once a raise/lower crossed it in passing - a backend restart was
        // the only reliable way to pick up the new floor. A non-empty queue is
        // evidence the raised floor is needed. It is adopted with fresh host
        // headroom, ahead of and unblocked by the adaptive raise cooldown.
        if (queueDepth > 0 && opts.BaselineParallelism > current)
        {
            if (saturated)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"configured baseline raised to {opts.BaselineParallelism}, but host saturated: {pressureReason}");
            if (planeBudget is null)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"configured baseline raised to {opts.BaselineParallelism}, but no fresh review plane budget");
            var adopted = Math.Min(planeCeiling, Math.Min(SanctionedMax, opts.BaselineParallelism));
            if (machineShare is not null && adopted > machineShare.SupportedSlots)
            {
                adopted = machineShare.SupportedSlots;
                if (adopted <= current)
                    return new AdaptiveReviewParallelismDecision(
                        ReviewParallelismAction.Hold,
                        current,
                        $"configured baseline raised to {opts.BaselineParallelism}, but {machineShare.Describe()}");
            }
            if (adopted <= current)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    PlaneReason("raise refused", planeBudget, planeCeiling));
            return new AdaptiveReviewParallelismDecision(
                ReviewParallelismAction.Raise,
                adopted,
                $"configured baseline raised to {opts.BaselineParallelism}; adopted at runtime without a backend restart");
        }

        // AGT-3073: stagnation alone used to raise below the depth threshold, so
        // an overloaded host whose reviews slowed down answered its own slowdown
        // with more parallelism (3 -> 6 on 12.10.2026 with a threshold of 1000).
        if (queueDepth < opts.RaiseQueueDepthThreshold)
        {
            if (isStagnant)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"queue stagnant at depth {queueDepth}, below the raise threshold ({opts.RaiseQueueDepthThreshold})");
        }
        else if (current < SanctionedMax)
        {
            if (isStagnant && !opts.RaiseOnStagnation)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"queue stagnant at depth {queueDepth}; stagnation raises disabled (RaiseOnStagnation=false)");
            if (saturated)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"{(isStagnant ? "stagnant but " : "raise refused: ")}host saturated: {pressureReason}");
            if (planeBudget is null)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold, current, "raise refused: no fresh review plane budget");
            if (current >= planeCeiling)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    PlaneReason("raise refused", planeBudget, planeCeiling));
            if (machineShare is not null && current + 1 > machineShare.SupportedSlots)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"raise refused: {machineShare.Describe()}");
            if (sinceLastChange < opts.RaiseCooldown)
                return new AdaptiveReviewParallelismDecision(
                    ReviewParallelismAction.Hold,
                    current,
                    $"queue depth {queueDepth} warrants a raise; waiting for raise cooldown");
            var trigger = isStagnant
                ? $"queue stagnant at depth {queueDepth}"
                : $"queue depth {queueDepth} at or above the raise threshold ({opts.RaiseQueueDepthThreshold})";
            return new AdaptiveReviewParallelismDecision(
                ReviewParallelismAction.Raise,
                current + 1,
                $"{trigger}; host headroom: {HeadroomReason(hostTelemetry)}");
        }

        if (queueDepth == 0
            && current > opts.BaselineParallelism
            && sinceLastChange >= opts.LowerCooldown
            && queueEmptySinceUtc is { } emptySince
            && nowUtc - emptySince >= opts.DrainedIdleBeforeLower)
        {
            var target = Math.Max(opts.BaselineParallelism, current - 1);
            var idleMinutes = (nowUtc - emptySince).TotalMinutes;
            return new AdaptiveReviewParallelismDecision(
                ReviewParallelismAction.Lower,
                target,
                $"queue empty for {idleMinutes:F0}m, returning toward the baseline ({opts.BaselineParallelism})");
        }

        return new AdaptiveReviewParallelismDecision(ReviewParallelismAction.Hold, current, "within the current band");
    }

    /// <summary>
    /// The duration reference after an applied change: the rolling review
    /// duration at the baseline operating point, anchored by the first raise
    /// above the baseline and kept through further raises and lowers until the
    /// recommendation is back at the baseline. Re-anchoring on every raise
    /// compared each step against an already slowed average; clearing it on
    /// every lower stopped a duration-only regression after one step; keeping
    /// it at the baseline could hold the advisor saturated forever.
    /// </summary>
    public static double? NextDurationReference(
        AdaptiveReviewParallelismDecision appliedChange,
        AdaptiveReviewParallelismOptions options,
        double? currentReferenceSeconds,
        double? rollingDurationSeconds)
    {
        if (appliedChange.RecommendedParallelism <= options.BaselineParallelism)
            return null;
        return appliedChange.Action == ReviewParallelismAction.Raise
            ? currentReferenceSeconds ?? rollingDurationSeconds
            : currentReferenceSeconds;
    }

    private static string PlaneReason(
        string prefix,
        Contract.ReviewPlaneBudgetDto budget,
        int supportedWorkers)
        => $"{prefix}: plane {budget.PlaneCpuCores * 100:0}% supports {supportedWorkers} workers "
           + $"at {MinimumCoresPerReview:0} cores each (cpu.max={budget.CpuMax}, host={budget.HostCores} cores)";

    /// <summary>
    /// Every host-pressure signal that is present and past its threshold:
    /// role CPU throttling and rolling-duration growth from the plane budget,
    /// plus load per core and available memory from the same host snapshot.
    /// </summary>
    private static List<string> PressureSignals(
        AdaptiveReviewParallelismOptions opts,
        Contract.ReviewPlaneBudgetDto? budget,
        double? durationAtBaselineSeconds,
        Contract.HostTelemetrySnapshotDto? host)
    {
        var signals = new List<string>();
        if (budget?.ThrottledShare >= opts.HighThrottledShareThreshold)
            signals.Add($"role throttled share {budget.ThrottledShare:P0}");
        if (durationAtBaselineSeconds is > 0
            && budget?.RollingReviewDurationSeconds is { } rolling
            && rolling > durationAtBaselineSeconds.Value * (1 + opts.SlowdownThreshold))
        {
            var growth = (rolling / durationAtBaselineSeconds.Value - 1) * 100;
            signals.Add($"rolling review duration grew {growth:F0}% over the baseline");
        }
        if (LoadPerCore(host) is { } loadPerCore && loadPerCore >= opts.MaxLoadPerCore)
            signals.Add($"load/core {loadPerCore:0.00} at or above {opts.MaxLoadPerCore:0.00}");
        if (AvailableMemoryShare(host) is { } available && available < opts.MinAvailableMemoryShare)
            signals.Add($"memory available {available:P0} below {opts.MinAvailableMemoryShare:P0}");
        return signals;
    }

    private static string HeadroomReason(Contract.HostTelemetrySnapshotDto? host)
    {
        var parts = new List<string>();
        if (LoadPerCore(host) is { } loadPerCore)
            parts.Add($"load/core {loadPerCore:0.00}");
        if (AvailableMemoryShare(host) is { } available)
            parts.Add($"memory available {available:P0}");
        return parts.Count == 0 ? "plane budget unthrottled" : string.Join(", ", parts);
    }

    internal static double? LoadPerCore(Contract.HostTelemetrySnapshotDto? host)
        => host is { Load1: { } load } && (host.ReviewPlane?.HostCores ?? host.CpuCores) > 0
            ? load / (host.ReviewPlane?.HostCores ?? host.CpuCores)
            : null;

    private static double? AvailableMemoryShare(Contract.HostTelemetrySnapshotDto? host)
        => host is { MemoryUsedBytes: { } used, MemoryTotalBytes: { } total } && total > 0
            ? Math.Clamp(1 - (double)used / total, 0, 1)
            : null;
}

/// <summary>
/// AGT-4653: one review executor's recommendation, evaluated from that
/// executor's own host snapshot.
/// </summary>
public sealed record ReviewHostParallelismRecommendation(
    string RunnerId,
    string HostId,
    string MachineKey,
    ReviewParallelismAction Action,
    int RecommendedParallelism,
    string Reason,
    bool GateColocated,
    double? PlaneCpuCores,
    double? LoadPerCore);

/// <summary>
/// The advisor's last evaluation: the shared queue signal, the live policy
/// settings an operator needs to read it (the raise threshold first), and one
/// recommendation per review executor.
/// </summary>
public sealed record AdaptiveReviewParallelismSnapshot(
    DateTime EvaluatedAt,
    int QueueDepth,
    bool QueueStagnant,
    int BaselineParallelism,
    int RaiseQueueDepthThreshold,
    int DefaultRaiseQueueDepthThreshold,
    bool RaiseOnStagnation,
    double GateReserveCores,
    IReadOnlyList<ReviewHostParallelismRecommendation> Hosts);

/// <summary>
/// Tracks the review plane's queue-empty duration and applies
/// <see cref="AdaptiveReviewParallelismPolicy"/> on the same cadence as
/// <see cref="AutoReviewQueueStagnationWatchdog"/>. Owns one running
/// recommendation per review executor as its own state (seeded at the
/// configured baseline) rather than reading a live RUNNER_MAX_PARALLELISM value
/// from the fleet - see the AGT-2645 dossier. AGT-4653: each executor is
/// evaluated from its own host snapshot, so a saturated host holds only itself;
/// before that one global number was read from the smallest review plane and
/// applied to every host. The queue depth and stagnation flag stay shared: every
/// executor claims from the same combined legacy-queue-plus-attempt-authority
/// backlog the watchdog computes (AGT-2848).
/// </summary>
public sealed class AdaptiveReviewParallelismAdvisor : BackgroundService
{
    public const int DefaultIntervalSeconds = 30;

    private readonly AutoReviewQueueStagnationWatchdog _stagnation;
    private readonly IConfiguration _configuration;
    private readonly V1ReviewExecutorRegistry _registry;
    private readonly ILogger<AdaptiveReviewParallelismAdvisor> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, HostState> _hosts = new(StringComparer.Ordinal);

    private readonly DateTime _startedAtUtc;
    private DateTime? _queueEmptySince;
    private AdaptiveReviewParallelismSnapshot _current;
    private int? _warnedThreshold;

    public AdaptiveReviewParallelismAdvisor(
        AutoReviewQueueStagnationWatchdog stagnation,
        IConfiguration configuration,
        ILogger<AdaptiveReviewParallelismAdvisor> logger,
        V1ReviewExecutorRegistry registry,
        TimeProvider? time = null)
    {
        _stagnation = stagnation;
        _configuration = configuration;
        _logger = logger;
        _registry = registry;
        _time = time ?? TimeProvider.System;
        var options = ReadOptions(configuration);
        // AGT-3073: start-up counts as every executor's last change, so no
        // refresh can raise inside RaiseCooldownMinutes of a backend start.
        _startedAtUtc = _time.GetUtcNow().UtcDateTime;
        _current = Snapshot(_startedAtUtc, 0, false, options, []);
    }

    public AdaptiveReviewParallelismSnapshot Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>
    /// Refreshes every executor and returns <paramref name="runnerId"/>'s
    /// recommendation, or null when the registry does not list it as a review
    /// executor. A newly listed executor starts at the configured baseline.
    /// </summary>
    public ReviewHostParallelismRecommendation? RecommendationFor(string runnerId, DateTime? nowUtc = null)
        => Refresh(nowUtc).Hosts.FirstOrDefault(host => string.Equals(host.RunnerId, runnerId, StringComparison.Ordinal));

    public AdaptiveReviewParallelismSnapshot Refresh(DateTime? nowUtc = null)
    {
        var now = (nowUtc ?? _time.GetUtcNow().UtcDateTime).ToUniversalTime();
        var options = ReadOptions(_configuration);
        var reviewQueue = _stagnation.Current;
        var queueDepth = reviewQueue.QueueDepth;
        var isStagnant = reviewQueue.IsStagnant;
        var readings = _registry.ReviewHostCapacityReadings(now);

        lock (_gate)
        {
            WarnOnRaisedThreshold(options);
            _queueEmptySince = queueDepth == 0 ? (_queueEmptySince ?? now) : null;
            foreach (var gone in _hosts.Keys.Where(id => readings.All(reading => reading.RunnerId != id)).ToArray())
                _hosts.Remove(gone);

            var hosts = new List<ReviewHostParallelismRecommendation>(readings.Count);
            foreach (var reading in readings)
            {
                if (!_hosts.TryGetValue(reading.RunnerId, out var state))
                {
                    state = new HostState(new AdaptiveReviewParallelismDecision(
                        ReviewParallelismAction.Hold, options.BaselineParallelism, "startup baseline"), _startedAtUtc);
                    _hosts[reading.RunnerId] = state;
                }
                var host = reading.Telemetry;
                var budget = host?.ReviewPlane;
                var share = MachineShare(reading, readings, options);
                var decision = AdaptiveReviewParallelismPolicy.Evaluate(
                    state.Decision.RecommendedParallelism,
                    queueDepth,
                    isStagnant,
                    now,
                    state.LastChangeAtUtc,
                    _queueEmptySince,
                    options,
                    budget,
                    state.DurationAtBaselineSeconds,
                    host,
                    share);
                Record(reading.RunnerId, state, decision, options, queueDepth, isStagnant, host, now);
                hosts.Add(new ReviewHostParallelismRecommendation(
                    reading.RunnerId,
                    reading.HostId,
                    reading.MachineKey,
                    decision.Action,
                    decision.RecommendedParallelism,
                    decision.Reason,
                    reading.GateColocated,
                    budget?.PlaneCpuCores,
                    AdaptiveReviewParallelismPolicy.LoadPerCore(host)));
            }

            _current = Snapshot(now, queueDepth, isStagnant, options, hosts);
            return _current;
        }
    }

    /// <summary>
    /// The machine share of one executor: the cores of its host snapshot, the
    /// gate reserve when a gate executor reports from the same machine, and the
    /// current recommendations of the other review executors on that machine.
    /// </summary>
    private ReviewMachineShare? MachineShare(
        V1ReviewExecutorRegistry.ReviewHostCapacityReading reading,
        IReadOnlyList<V1ReviewExecutorRegistry.ReviewHostCapacityReading> readings,
        AdaptiveReviewParallelismOptions options)
    {
        if (reading.Telemetry is not { } host) return null;
        var cores = host.ReviewPlane?.HostCores is > 0 ? host.ReviewPlane.HostCores : host.CpuCores;
        if (cores <= 0) return null;
        // A peer counts while it reports a fresh review plane from this machine.
        var peers = readings
            .Where(other => other.RunnerId != reading.RunnerId && other.Telemetry is not null
                && string.Equals(other.MachineKey, reading.MachineKey, StringComparison.Ordinal))
            .Sum(other => _hosts.TryGetValue(other.RunnerId, out var peer)
                ? peer.Decision.RecommendedParallelism
                : options.BaselineParallelism);
        return new ReviewMachineShare(cores, reading.GateColocated ? options.GateReserveCores : 0, peers);
    }

    private void Record(
        string runnerId,
        HostState state,
        AdaptiveReviewParallelismDecision decision,
        AdaptiveReviewParallelismOptions options,
        int queueDepth,
        bool isStagnant,
        Contract.HostTelemetrySnapshotDto? host,
        DateTime now)
    {
        var budget = host?.ReviewPlane;
        if (decision.Action != ReviewParallelismAction.Hold
            && decision.RecommendedParallelism != state.Decision.RecommendedParallelism)
        {
            state.DurationAtBaselineSeconds = AdaptiveReviewParallelismPolicy.NextDurationReference(
                decision, options, state.DurationAtBaselineSeconds, budget?.RollingReviewDurationSeconds);
            state.LastChangeAtUtc = now;
            _logger.LogInformation(
                "auto-review-parallelism-recommendation-changed runner={Runner} action={Action} from={From} to={To} reason={Reason}",
                runnerId, decision.Action, state.Decision.RecommendedParallelism, decision.RecommendedParallelism, decision.Reason);
        }
        else if (!string.Equals(decision.Reason, "within the current band", StringComparison.Ordinal)
                 && !string.Equals(decision.Reason, state.Decision.Reason, StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "auto-review-parallelism-decision runner={Runner} action={Action} current={Current} queueDepth={QueueDepth} stagnant={Stagnant} planeCpuCores={PlaneCpuCores} throttledShare={ThrottledShare} rollingDurationSeconds={RollingDurationSeconds} load1={Load1} cpuCores={CpuCores} reason={Reason}",
                runnerId,
                decision.Action,
                state.Decision.RecommendedParallelism,
                queueDepth,
                isStagnant,
                budget?.PlaneCpuCores,
                budget?.ThrottledShare,
                budget?.RollingReviewDurationSeconds,
                host?.Load1,
                host?.CpuCores,
                decision.Reason);
        }
        state.Decision = decision;
    }

    /// <summary>
    /// AGT-4653: a threshold far above any real queue (1000 on 2026-11-29)
    /// silently switches every adaptive raise off. Say so once per value.
    /// </summary>
    private void WarnOnRaisedThreshold(AdaptiveReviewParallelismOptions options)
    {
        var defaults = AdaptiveReviewParallelismOptions.Default.RaiseQueueDepthThreshold;
        if (options.RaiseQueueDepthThreshold <= defaults || _warnedThreshold == options.RaiseQueueDepthThreshold)
            return;
        _warnedThreshold = options.RaiseQueueDepthThreshold;
        _logger.LogWarning(
            "auto-review-parallelism-threshold-above-default threshold={Threshold} default={Default}: "
            + "review parallelism raises only once that many reviews wait. Set "
            + "AutoReviewQueueAdaptiveParallelism:RaiseQueueDepthThreshold back to the default, or use "
            + "RaiseOnStagnation=false to stop stagnation raises alone.",
            options.RaiseQueueDepthThreshold, defaults);
    }

    private static AdaptiveReviewParallelismSnapshot Snapshot(
        DateTime now,
        int queueDepth,
        bool isStagnant,
        AdaptiveReviewParallelismOptions options,
        IReadOnlyList<ReviewHostParallelismRecommendation> hosts)
        => new(now, queueDepth, isStagnant, options.BaselineParallelism, options.RaiseQueueDepthThreshold,
            AdaptiveReviewParallelismOptions.Default.RaiseQueueDepthThreshold, options.RaiseOnStagnation,
            options.GateReserveCores, hosts);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        RefreshSafely();
        var intervalSeconds = Math.Clamp(
            _configuration.GetValue<int?>("AutoReviewQueueAdaptiveParallelism:IntervalSeconds")
            ?? DefaultIntervalSeconds,
            5, 15 * 60);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                RefreshSafely();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("auto-review-parallelism-advisor-stopped");
        }
    }

    private void RefreshSafely()
    {
        try
        {
            Refresh();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "auto-review-parallelism-advisor-failed");
        }
    }

    private sealed class HostState(AdaptiveReviewParallelismDecision decision, DateTime lastChangeAtUtc)
    {
        public AdaptiveReviewParallelismDecision Decision { get; set; } = decision;
        public DateTime? LastChangeAtUtc { get; set; } = lastChangeAtUtc;
        public double? DurationAtBaselineSeconds { get; set; }
    }

    private static AdaptiveReviewParallelismOptions ReadOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection("AutoReviewQueueAdaptiveParallelism");
        var defaults = AdaptiveReviewParallelismOptions.Default;
        return new AdaptiveReviewParallelismOptions
        {
            BaselineParallelism = Math.Clamp(
                section.GetValue<int?>("BaselineParallelism") ?? defaults.BaselineParallelism,
                AdaptiveReviewParallelismPolicy.SanctionedMin, AdaptiveReviewParallelismPolicy.SanctionedMax),
            RaiseQueueDepthThreshold = Math.Max(1,
                section.GetValue<int?>("RaiseQueueDepthThreshold") ?? defaults.RaiseQueueDepthThreshold),
            RaiseOnStagnation = section.GetValue<bool?>("RaiseOnStagnation") ?? defaults.RaiseOnStagnation,
            RaiseCooldown = TimeSpan.FromMinutes(Math.Max(1,
                section.GetValue<double?>("RaiseCooldownMinutes") ?? defaults.RaiseCooldown.TotalMinutes)),
            LowerCooldown = TimeSpan.FromMinutes(Math.Max(1,
                section.GetValue<double?>("LowerCooldownMinutes") ?? defaults.LowerCooldown.TotalMinutes)),
            DrainedIdleBeforeLower = TimeSpan.FromMinutes(Math.Max(1,
                section.GetValue<double?>("DrainedIdleBeforeLowerMinutes") ?? defaults.DrainedIdleBeforeLower.TotalMinutes)),
            SlowdownThreshold = Math.Clamp(
                section.GetValue<double?>("SlowdownThreshold") ?? defaults.SlowdownThreshold,
                0.05, 2),
            HighThrottledShareThreshold = Math.Clamp(
                section.GetValue<double?>("HighThrottledShareThreshold") ?? defaults.HighThrottledShareThreshold,
                0.01, 1),
            MaxLoadPerCore = Math.Clamp(
                section.GetValue<double?>("MaxLoadPerCore") ?? defaults.MaxLoadPerCore,
                0.1, 10),
            MinAvailableMemoryShare = Math.Clamp(
                section.GetValue<double?>("MinAvailableMemoryShare") ?? defaults.MinAvailableMemoryShare,
                0, 0.9),
            GateReserveCores = Math.Clamp(
                section.GetValue<double?>("GateReserveCores") ?? defaults.GateReserveCores,
                0, 64),
        };
    }
}

public static class AdaptiveReviewParallelismEndpoints
{
    public static void MapAdaptiveReviewParallelismEndpoints(this WebApplication app)
    {
        app.MapGet("/api/runner/auto-review-parallelism-recommendation",
            (AdaptiveReviewParallelismAdvisor advisor) => Results.Ok(advisor.Refresh()));
    }
}
