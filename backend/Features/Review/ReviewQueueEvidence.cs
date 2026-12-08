using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

internal sealed record ReviewCapabilityRefusal(
    string AttemptId, string ExecutorId, string InstanceId, string HostId, string Reason,
    DateTime ObservedAt, IReadOnlyList<string> CapabilityKeys, IReadOnlyList<ReviewStepRequirement> Steps);

internal sealed record ReviewStepRequirement(string StepId, string CapabilityKey);

internal sealed record ReviewClaimDelivery(
    string AttemptId, string TaskKey, string ExecutorId, string InstanceId, string HostId, DateTime DeliveredAt,
    string? CardReference = null);

internal sealed record ReviewQueueStall(
    string AttemptId, string TaskKey, DateTime? StartedAt, DateTime ObservedAt, DateTime? EndedAt, string? Cause,
    int ActiveJobs);

internal sealed record ReviewQueueRepair(
    string Id, string AttemptId, string TaskKey, string Project, DateTime? At, string Summary, IReadOnlyList<string> Executors,
    string CardReference);

/// <summary>Bounded evidence for the Operations read model, independent of admission and repair decisions.</summary>
public sealed class ReviewQueueEvidence(TimeProvider time)
{
    internal static readonly TimeSpan History = TimeSpan.FromHours(24);
    private const int Limit = 2048;
    private readonly object _gate = new();
    private readonly Dictionary<(string Attempt, string Executor), Refusal> _refusals = [];
    private readonly Queue<ReviewClaimDelivery> _claims = new();
    private readonly Queue<ReviewQueueStall> _stalls = new();
    private ReviewQueueStall? _open;
    private DateTime _lastSnapshot;

    internal sealed record Refusal(ReviewCapabilityRefusal View, Contract.ReviewPlanDto? Plan);
    internal sealed record Snapshot(Refusal[] Refusals, ReviewClaimDelivery[] Claims, ReviewQueueStall[] Stalls);

    internal void RecordRefusal(string executor, string instance, string host,
        Contract.ReviewUnclaimableAttemptDto attempt, Contract.ReviewPlanDto? plan, string reason,
        IReadOnlyList<ReviewStepRequirement>? steps = null)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var keys = attempt.MissingCapabilities.Take(32).ToArray();
        lock (_gate)
        {
            var key = (attempt.AttemptId, executor);
            if (!_refusals.ContainsKey(key) && _refusals.Count == Limit)
                _refusals.Remove(_refusals.MinBy(row => row.Value.View.ObservedAt).Key);
            _refusals[key] = new(new(attempt.AttemptId, executor, instance, host, reason, now, keys,
                (steps ?? StepRequirements(plan, keys)).Take(64).ToArray()), plan);
        }
    }

    private static IReadOnlyList<ReviewStepRequirement> StepRequirements(
        Contract.ReviewPlanDto? plan, string[] keys)
    {
        if (plan is null) return [];
        return plan.Commands.SelectMany(command => Contract.ReviewLibraryStepPolicy
                .ExecutionCapabilities(plan with { Commands = [command], Preparation = [] })
                .Select(key => new ReviewStepRequirement(command.StepId, key)))
            .Concat((plan.Preparation ?? []).SelectMany(step => (step.LibraryStep?.RequiredCapabilities ?? [])
                .Select(key => new ReviewStepRequirement(step.StepId, key))))
            .Where(step => keys.Contains(step.CapabilityKey, StringComparer.Ordinal)).ToArray();
    }

    internal void RecordDelivery(string taskKey, Contract.ReviewLeaseDto lease)
    {
        lock (_gate)
        {
            _claims.Enqueue(new(lease.AttemptId, taskKey, lease.ExecutorId, lease.InstanceId, lease.HostId,
                time.GetUtcNow().UtcDateTime));
            if (_claims.Count > Limit) _claims.Dequeue();
        }
    }

    internal void ObserveStall(AutoReviewQueueSnapshot snapshot, DateTime? startedAt)
    {
        lock (_gate)
        {
            if (snapshot.ObservedAt < _lastSnapshot) return;
            _lastSnapshot = snapshot.ObservedAt;
            if (_open is not null && (!snapshot.ReviewClaimStagnant || _open.StartedAt != startedAt
                || _open.AttemptId != snapshot.OldestPendingAttemptId
                || !string.Equals(_open.TaskKey, snapshot.OldestPendingTaskKey, StringComparison.OrdinalIgnoreCase)))
            {
                _stalls.Enqueue(_open with { EndedAt = snapshot.ObservedAt });
                if (_stalls.Count > Limit) _stalls.Dequeue();
                _open = null;
            }
            if (snapshot.ReviewClaimStagnant && snapshot.OldestPendingAttemptId is { } attempt
                && snapshot.OldestPendingTaskKey is { } task)
            {
                _open ??= new(attempt, task, startedAt, snapshot.ObservedAt, null, snapshot.StagnationCause, snapshot.ActiveJobs);
            }
        }
    }

    internal Snapshot Read(DateTime now)
    {
        lock (_gate)
        {
            var cutoff = now - History;
            return new(_refusals.Values.Where(row => row.View.ObservedAt >= now
                    - V1ReviewExecutorRegistry.ReviewExecutorHeartbeatStaleAfter).ToArray(),
                _claims.Where(row => row.DeliveredAt >= cutoff).ToArray(),
                _stalls.Where(row => row.EndedAt >= cutoff).Concat(_open is { } open ? [open] : []).ToArray());
        }
    }
}
