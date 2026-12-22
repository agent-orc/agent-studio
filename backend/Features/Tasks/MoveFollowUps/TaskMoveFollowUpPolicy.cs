namespace AgentStudio.Tasks;

/// <summary>What the worker does after a follow-up failed: retry after <see cref="Pause"/>, or park it.</summary>
public sealed record TaskMoveFollowUpRetry(bool Park, TimeSpan Pause);

/// <summary>
/// AGT-5318: the decisions of the lane-move follow-up queue, over plain
/// inputs. The queue and the worker collect the facts (the record, the failure
/// count, the clock) and apply the result; this type does no I/O.
/// </summary>
public static class TaskMoveFollowUpPolicy
{
    /// <summary>Failures after which a follow-up is parked so it cannot hold the queue.</summary>
    public const int MaxAttempts = 8;

    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Why the follow-up cannot run, or null when it can. The queue refuses an
    /// invalid follow-up (the move then runs the work itself); the worker parks
    /// one it reads from disk at once instead of retrying it.
    /// </summary>
    public static string? Invalid(TaskMoveFollowUp? followUp)
    {
        if (followUp is null) return "empty";
        if (string.IsNullOrWhiteSpace(followUp.JobId) && string.IsNullOrWhiteSpace(followUp.TaskKey))
            return "no card";
        return followUp.Kind switch
        {
            TaskMoveFollowUpKinds.Provenance => followUp.Anchor is null ? "provenance without an anchor" : null,
            TaskMoveFollowUpKinds.BranchReclaim => string.IsNullOrWhiteSpace(followUp.RepositoryRoot)
                ? "branch reclaim without a repository" : null,
            _ => $"unknown kind '{followUp.Kind}'",
        };
    }

    /// <summary>
    /// The retry after <paramref name="failedAttempts"/> failures: the pause
    /// doubles from <see cref="FirstRetry"/> up to <see cref="LastRetry"/>, and
    /// the follow-up is parked at <see cref="MaxAttempts"/>.
    /// </summary>
    public static TaskMoveFollowUpRetry AfterFailure(int failedAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failedAttempts, 1);
        if (failedAttempts >= MaxAttempts) return new TaskMoveFollowUpRetry(true, TimeSpan.Zero);
        var pause = TimeSpan.FromTicks(Math.Min(LastRetry.Ticks, FirstRetry.Ticks << (failedAttempts - 1)));
        return new TaskMoveFollowUpRetry(false, pause);
    }

    /// <summary>
    /// The next sequence: above the last one of this process and at least the
    /// current clock ticks, so it also sorts after files an earlier process left.
    /// </summary>
    public static long NextSequence(long lastSequence, long nowTicks) => Math.Max(lastSequence + 1, nowTicks);
}
