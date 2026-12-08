using System.Collections.Concurrent;
using AgentStudio.Shared;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>One runner identity's latest load facts on a host, with that identity's central load target.</summary>
public sealed record ReviewHostLoadReading(
    string RunnerId,
    Contract.HostTelemetrySnapshotDto? Telemetry,
    int? TargetLoadPercent,
    string? RampStrategy);

/// <summary>Whether a host is above its load target, and the facts that say so.</summary>
public sealed record ReviewHostLoadVerdict(bool Loaded, string Detail);

/// <summary>
/// AGT-4803: a host with a free review slot is only an alternative for a
/// review when it can start that review soon. On 7 December 2026 runner-01
/// had free review slots at load 40.8 on 12 cores with its coding load gate
/// closed, and every KORI-coded review waited three hours for it while
/// KORI's own review executors idled at load 4.5 on 28 cores.
///
/// <para>
/// A host is loaded when any fresh reading of any identity on it says so:
/// its claim load gate is closed, or its CPU is above the target load that
/// <see cref="HostCapacityPolicy"/> applies to coding on that host. An
/// aggressive ramp ignores the CPU target there, so it does here too. A
/// host without a fresh reading keeps the pre-AGT-4803 behaviour and counts
/// as idle; this policy adds no probe.
/// </para>
/// </summary>
public static class ReviewHostLoadPolicy
{
    /// <summary>Matches the review host telemetry freshness of the executor registry.</summary>
    public static readonly TimeSpan TelemetryFreshFor = TimeSpan.FromMinutes(3);

    public static ReviewHostLoadVerdict Evaluate(IEnumerable<ReviewHostLoadReading> readings, DateTime nowUtc)
    {
        var now = nowUtc.ToUniversalTime();
        var fresh = readings
            .Where(reading => reading.Telemetry is { } telemetry
                && now - telemetry.ObservedAt.ToUniversalTime() <= TelemetryFreshFor)
            .OrderByDescending(reading => reading.Telemetry!.ObservedAt)
            .ThenBy(reading => reading.RunnerId, StringComparer.Ordinal)
            .ToArray();
        if (fresh.Length == 0)
            return new(false, "no fresh load reading");

        string? within = null;
        foreach (var reading in fresh)
        {
            var telemetry = reading.Telemetry!;
            var load = LoadText(telemetry);
            if (telemetry.ClaimLoadGate is { State: "closed" } gate)
                return new(true, $"load gate closed at {gate.LoadPerCore:0.##} per core "
                    + $"(threshold {gate.Threshold:0.##}){load}");
            var target = HostCapacityPolicy.ClampTargetLoad(
                reading.TargetLoadPercent ?? HostCapacityPolicy.DefaultTargetLoadPercent);
            if (telemetry.CpuPercent is not { } cpu) continue;
            if (HostCapacityPolicy.HonoursTargetLoad(reading.RampStrategy) && cpu > target)
                return new(true, $"CPU {cpu:0}% above its {target}% target{load}");
            within ??= $"CPU {cpu:0}% within its {target}% target{load}";
        }
        return new(false, within ?? "no CPU reading");
    }

    private static string LoadText(Contract.HostTelemetrySnapshotDto telemetry)
        => telemetry.Load1 is { } load && telemetry.CpuCores > 0
            ? $", load {load:0.#} on {telemetry.CpuCores} cores"
            : "";
}

/// <summary>A placement verdict the claim endpoint gave one review attempt.</summary>
public sealed record ReviewHostPlacementObservation(
    string AttemptId,
    string TaskKey,
    string ExecutorId,
    Contract.ReviewHostPlacementDto Placement,
    DateTime ObservedAt);

/// <summary>
/// AGT-4803: remembers, per review attempt, when it first yielded to another
/// host and the latest placement verdict, so the coding host can take a
/// review that no other host claimed within
/// <see cref="Contract.ReviewHostPlacementPolicy.PreferenceWait"/>, and so
/// <c>studio-op why</c> can name the reason. In memory: a server restart
/// restarts the preference wait, which only delays a review by that wait.
/// </summary>
public sealed class ReviewHostPlacementLog
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, ReviewHostPlacementObservation> _latest = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _yieldingSince = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _lastLoggedState = new(StringComparer.Ordinal);
    private readonly ILogger<ReviewHostPlacementLog> _logger;

    public ReviewHostPlacementLog(ILogger<ReviewHostPlacementLog> logger)
    {
        _logger = logger;
    }

    public DateTime? YieldingSince(string attemptId)
        => _yieldingSince.TryGetValue(attemptId, out var since) ? since : null;

    /// <summary>Records one verdict; a yield starts the attempt's preference wait if none runs.</summary>
    public Contract.ReviewHostPlacementDto Record(
        string attemptId,
        string taskKey,
        string executorId,
        Contract.ReviewHostPlacementDecision decision,
        string reason,
        string detail,
        string codingHostId,
        DateTime nowUtc)
    {
        Prune(nowUtc);
        DateTime? since = decision == Contract.ReviewHostPlacementDecision.YieldToOtherHost
            ? _yieldingSince.GetOrAdd(attemptId, nowUtc)
            : YieldingSince(attemptId);
        var placement = new Contract.ReviewHostPlacementDto(
            DecisionName(decision), reason, detail, codingHostId, since);
        _latest[attemptId] = new(attemptId, taskKey, executorId, placement, nowUtc);
        // Load figures change every poll; log a change of verdict, not of numbers.
        if (!_lastLoggedState.TryGetValue(attemptId, out var last) || last != reason)
        {
            _lastLoggedState[attemptId] = reason;
            _logger.LogInformation(
                "review-host-placement attempt={AttemptId} task={TaskKey} executor={ExecutorId} "
                + "codingHost={CodingHost} decision={Decision} reason={Reason} yieldingSince={YieldingSince:O} detail={Detail}",
                attemptId, taskKey, executorId, codingHostId, placement.Decision, reason, since, detail);
        }
        return placement;
    }

    /// <summary>The latest verdicts for the given attempts, oldest card first.</summary>
    public IReadOnlyList<ReviewHostPlacementObservation> ForAttempts(IEnumerable<string> attemptIds)
        => attemptIds.Distinct(StringComparer.Ordinal)
            .Select(id => _latest.TryGetValue(id, out var observation) ? observation : null)
            .OfType<ReviewHostPlacementObservation>()
            .OrderBy(observation => observation.TaskKey, StringComparer.Ordinal)
            .ThenBy(observation => observation.AttemptId, StringComparer.Ordinal)
            .ToArray();

    internal static string DecisionName(Contract.ReviewHostPlacementDecision decision) => decision switch
    {
        Contract.ReviewHostPlacementDecision.WaitForRequiredHost => "wait-for-required-host",
        Contract.ReviewHostPlacementDecision.YieldToOtherHost => "yield-to-other-host",
        _ => "admit",
    };

    private void Prune(DateTime now)
    {
        foreach (var (attemptId, observation) in _latest)
        {
            if (now - observation.ObservedAt <= Retention) continue;
            ((ICollection<KeyValuePair<string, ReviewHostPlacementObservation>>)_latest)
                .Remove(new(attemptId, observation));
            _yieldingSince.TryRemove(attemptId, out _);
            _lastLoggedState.TryRemove(attemptId, out _);
        }
    }
}
