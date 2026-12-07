namespace AgentStudio.Runner;

/// <summary>Kinds of <see cref="RemoteClaimDecision"/>.</summary>
public static class RemoteClaimDecisionKinds
{
    public const string Claimed = "claimed";
    public const string Rejected = "rejected";
    public const string LeaseRefused = "lease-refused";
    public const string Starvation = "starvation";
    public const string StarvationRecovered = "starvation-recovered";
}

/// <summary>One waiting card of a starvation summary and the cause the watchdog names for it.</summary>
public sealed record RemoteClaimStarvationCause(string Project, string TaskKey, string Cause);

/// <summary>
/// AGT-4780: one claim decision the server took for a runner, or a fleet-wide
/// starvation summary (no runner). Identical repeats coalesce: <see cref="Count"/>
/// counts them between <see cref="FirstAtUtc"/> and <see cref="LastAtUtc"/>.
/// </summary>
public sealed record RemoteClaimDecision(
    string Kind,
    string? RunnerId,
    string? RunnerName,
    string? Project,
    string? TaskKey,
    string? Code,
    string? Reason,
    DateTime FirstAtUtc,
    DateTime LastAtUtc,
    int Count)
{
    public int? AvailableSlots { get; init; }
    public int? WaitingTasks { get; init; }
    public IReadOnlyList<RemoteClaimStarvationCause>? Causes { get; init; }
}

/// <summary>
/// AGT-4780: a bounded in-memory record of recent claim decisions per runner,
/// so the operator reads claimed, refused and starvation decisions over a route
/// instead of the API log. Nothing is persisted; a restart starts empty.
/// Each runner keeps at most <see cref="CapacityPerRunner"/> distinct entries
/// and nothing older than <see cref="Retention"/>; at most <see cref="MaxRunners"/>
/// runners are tracked, the least recently active one is dropped first.
/// Starvation summaries are fleet-wide and live in their own bucket under the
/// same bounds.
/// </summary>
public sealed class RemoteClaimDecisionLog
{
    public const int CapacityPerRunner = 500;
    public const int MaxRunners = 64;
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(60);
    private const string FleetBucket = "";

    private sealed class Bucket
    {
        public readonly LinkedList<(string Key, RemoteClaimDecision Decision)> Order = new();
        public readonly Dictionary<string, LinkedListNode<(string Key, RemoteClaimDecision Decision)>> ByKey = new(StringComparer.Ordinal);
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock;

    public RemoteClaimDecisionLog(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    public void Claimed(string runnerId, string runnerName, string project, string taskKey, string? reason = null)
        => Add(new(RemoteClaimDecisionKinds.Claimed, runnerId, runnerName, project, taskKey, null, reason, default, default, 1));

    public void Rejected(string runnerId, string runnerName, string project, string taskKey, string code, string? reason,
        bool leaseRefused = false)
        => Add(new(leaseRefused ? RemoteClaimDecisionKinds.LeaseRefused : RemoteClaimDecisionKinds.Rejected,
            runnerId, runnerName, project, taskKey, code, reason, default, default, 1));

    public void Starvation(int waitingTasks, int availableSlots, IReadOnlyList<RemoteClaimStarvationCause> causes,
        string? operatorAction)
        => Add(new(RemoteClaimDecisionKinds.Starvation, null, null, null, null, null, operatorAction,
            default, default, 1) { WaitingTasks = waitingTasks, AvailableSlots = availableSlots, Causes = causes });

    public void StarvationRecovered()
        => Add(new(RemoteClaimDecisionKinds.StarvationRecovered, null, null, null, null, null, null, default, default, 1));

    private void Add(RemoteClaimDecision decision)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var bucketKey = decision.RunnerName ?? decision.RunnerId ?? FleetBucket;
        var key = string.Join('\u001f', decision.Kind, decision.RunnerId, decision.Project, decision.TaskKey,
            decision.Code, decision.Reason, decision.AvailableSlots, decision.WaitingTasks,
            decision.Causes is null ? null : string.Join('\u001e', decision.Causes));
        lock (_gate)
        {
            if (!_buckets.TryGetValue(bucketKey, out var bucket))
            {
                if (_buckets.Count >= MaxRunners)
                    _buckets.Remove(_buckets.MinBy(pair => pair.Value.Order.Last?.Value.Decision.LastAtUtc ?? DateTime.MinValue).Key);
                _buckets[bucketKey] = bucket = new Bucket();
            }
            var next = decision with { FirstAtUtc = now, LastAtUtc = now };
            if (bucket.ByKey.Remove(key, out var previous))
            {
                bucket.Order.Remove(previous);
                next = next with { FirstAtUtc = previous.Value.Decision.FirstAtUtc, Count = previous.Value.Decision.Count + 1 };
            }
            bucket.ByKey[key] = bucket.Order.AddLast((key, next));
            while (bucket.Order.Count > CapacityPerRunner) RemoveFirst(bucket);
            Prune(bucket, now);
        }
    }

    /// <summary>
    /// Entries oldest first. <paramref name="runner"/> matches a runner name or
    /// id and keeps fleet starvation summaries; <paramref name="taskKey"/> keeps
    /// the card's decisions and summaries naming it. Cards of projects
    /// <paramref name="canSee"/> rejects are left out, also inside summaries.
    /// </summary>
    public IReadOnlyList<RemoteClaimDecision> Read(string? runner = null, DateTime? sinceUtc = null,
        string? taskKey = null, Func<string, bool>? canSee = null)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        List<RemoteClaimDecision> entries;
        lock (_gate)
        {
            foreach (var bucket in _buckets.Values) Prune(bucket, now);
            foreach (var empty in _buckets.Where(pair => pair.Value.Order.Count == 0).Select(pair => pair.Key).ToArray())
                _buckets.Remove(empty);
            entries = _buckets.Values.SelectMany(bucket => bucket.Order.Select(node => node.Decision)).ToList();
        }
        static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        return entries
            .Where(entry => sinceUtc is null || entry.LastAtUtc >= sinceUtc)
            .Where(entry => string.IsNullOrWhiteSpace(runner) || entry.RunnerId is null && entry.RunnerName is null
                || Same(entry.RunnerName, runner) || Same(entry.RunnerId, runner))
            .Select(entry => entry.Causes is null ? entry : entry with
            {
                Causes = entry.Causes.Where(cause => canSee?.Invoke(cause.Project) ?? true)
                    .Where(cause => string.IsNullOrWhiteSpace(taskKey) || Same(cause.TaskKey, taskKey)).ToArray(),
            })
            .Where(entry => entry.Project is null ? entry.Causes is null ? string.IsNullOrWhiteSpace(taskKey) : entry.Causes.Count > 0
                : (canSee?.Invoke(entry.Project) ?? true) && (string.IsNullOrWhiteSpace(taskKey) || Same(entry.TaskKey, taskKey)))
            .OrderBy(entry => entry.LastAtUtc)
            .ToArray();
    }

    private static void Prune(Bucket bucket, DateTime now)
    {
        while (bucket.Order.First is { } first && now - first.Value.Decision.LastAtUtc > Retention) RemoveFirst(bucket);
    }

    private static void RemoveFirst(Bucket bucket)
    {
        bucket.ByKey.Remove(bucket.Order.First!.Value.Key);
        bucket.Order.RemoveFirst();
    }
}
