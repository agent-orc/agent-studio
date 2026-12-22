namespace AgentStudio.RunnerProtocol;

/// <summary>
/// Pure server-side guard for returning an interrupted remote run to Ready.
/// Lease expiry alone is insufficient: the grace must have elapsed and the
/// assigned runner must explicitly report that the task is not active locally.
/// For a pool placement every runner of the class is "assigned", so a poll from
/// a runner that does not hold the lease may requeue only once the lease's own
/// runner has been out of contact for the grace (AGT-5332).
/// </summary>
public static class RemoteRunRequeuePolicy
{
    public static RemoteRunRequeueDecision Decide(RemoteRunRequeueFacts facts)
    {
        if (facts.CompletionPending)
            return new RemoteRunRequeueDecision(
                RemoteRunRequeueAction.KeepProgress,
                "remote-completion-pending",
                "the current fenced attempt owns pending completion");

        if (facts.SecondsSinceLastAuthorityActivity < facts.GraceSeconds)
            return new RemoteRunRequeueDecision(
                RemoteRunRequeueAction.WaitForGrace,
                "remote-requeue-grace",
                $"lease authority has been silent for {facts.SecondsSinceLastAuthorityActivity:F0}s " +
                $"(< {facts.GraceSeconds:F0}s grace)");

        if (facts.LeaseHeldByOtherRunner && facts.SecondsSinceLeaseOwnerSeen < facts.GraceSeconds)
            return new RemoteRunRequeueDecision(
                RemoteRunRequeueAction.WaitForRunner,
                "remote-lease-owner-in-contact",
                $"the lease belongs to another runner, last seen {facts.SecondsSinceLeaseOwnerSeen:F0}s ago " +
                $"(< {facts.GraceSeconds:F0}s grace); only that runner may hand the task back");

        if (!facts.RunnerRespondedWithActiveSet)
            return new RemoteRunRequeueDecision(
                RemoteRunRequeueAction.WaitForRunner,
                "remote-runner-status-unknown",
                "the assigned runner has not answered with its active task set");

        if (facts.RunnerReportsTaskActive)
            return new RemoteRunRequeueDecision(
                RemoteRunRequeueAction.KeepProgress,
                "remote-runner-still-active",
                "the assigned runner reports that the original attempt still has work or a result to deliver");

        return new RemoteRunRequeueDecision(
            RemoteRunRequeueAction.Requeue,
            "remote-runner-confirmed-inactive",
            "grace elapsed and the assigned runner confirms that the task is no longer active");
    }

    /// <summary>
    /// Who holds the lease relative to the polling runner, and how long its
    /// owner has been out of contact: the later of its last lease renewal and
    /// the last request its host identity made to the server.
    /// </summary>
    public static (bool HeldByOtherRunner, double SecondsSinceOwnerSeen) LeaseOwner(
        RunLeaseInfoDto? lease, string pollingRunnerId, DateTime? ownerClientLastSeen, DateTime now)
    {
        if (lease is null
            || string.Equals(lease.RunnerId.Trim(), pollingRunnerId.Trim(), StringComparison.Ordinal))
            return (false, 0);
        var lastSeen = lease.LastHeartbeatAt.ToUniversalTime();
        if (ownerClientLastSeen?.ToUniversalTime() is { } seen && seen > lastSeen) lastSeen = seen;
        return (true, Math.Max(0, (now - lastSeen).TotalSeconds));
    }
}

public sealed record RemoteRunRequeueFacts(
    double SecondsSinceLastAuthorityActivity,
    double GraceSeconds,
    bool RunnerRespondedWithActiveSet,
    bool RunnerReportsTaskActive,
    bool CompletionPending = false,
    bool LeaseHeldByOtherRunner = false,
    double SecondsSinceLeaseOwnerSeen = 0);

public sealed record RemoteRunRequeueDecision(
    RemoteRunRequeueAction Action,
    string ReasonCode,
    string Detail);

public enum RemoteRunRequeueAction
{
    WaitForGrace,
    WaitForRunner,
    KeepProgress,
    Requeue,
}
