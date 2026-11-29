namespace AgentStudio.OrchestrationDecisions;

public readonly record struct AuthorCheckLifecycleFacts(
    bool ParentCurrent, bool ExecutorCurrent, bool Claimed, bool ChildCurrent,
    bool HasReceipt, bool Contained, DateTime QueuedUntil, DateTime? ExecutionDeadline,
    DateTime? ContainmentDeadline, DateTime Now);

public readonly record struct AuthorCheckLifecycleDecision(string? Status, string? Reason, bool ReleaseGrant);

/// <summary>Admission and terminal transitions for advisory author checks.</summary>
public static class AuthorCheckPolicy
{
    public const int CardHourlyLimit = 2;
    public const int ProjectHourlyLimit = 4;
    public const int SubmissionMinuteLimit = 8;
    public const int UploadMinuteLimit = 6;
    public static readonly TimeSpan ReceiptReuse = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan CapacityFreshness = TimeSpan.FromSeconds(25);

    public static bool Reusable(string? status, DateTime? settled, DateTime now)
        => status is "passed" or "failed" && settled > now - ReceiptReuse;

    public static string? RefuseEnqueue(bool cardOpen, bool awaitingContainment, int cardCount, int projectCount)
        => awaitingContainment ? "author-check-containment-pending"
            : cardOpen || cardCount >= CardHourlyLimit || projectCount >= ProjectHourlyLimit
                ? "author-check-quota" : null;

    public static bool HasGrantRoom(int occupied, int limit, int reserved = 0)
        => occupied + reserved < limit;

    public static bool CanClaim(bool protectedFactsCurrent, bool protectedWaiting, bool checkGrantHeld,
        int occupied, int limit)
        => protectedFactsCurrent && !protectedWaiting && !checkGrantHeld && HasGrantRoom(occupied, limit, reserved: 1);

    public static AuthorCheckLifecycleDecision Reconcile(AuthorCheckLifecycleFacts facts)
    {
        // A lost fence ends authority immediately. Occupancy survives until
        // containment is acknowledged or the independently enforced deadline.
        var release = facts.Claimed && (facts.Contained || facts.ContainmentDeadline <= facts.Now);
        if (facts.HasReceipt) return new(null, null, release);
        if (!facts.ParentCurrent || facts.Claimed && !facts.ExecutorCurrent)
            return new("canceled", "The author-check parent, executor or approval is no longer current.", release);
        if (!facts.Claimed)
            return facts.QueuedUntil <= facts.Now
                ? new("unavailable", "No protected-capacity grant within 90 seconds.", false) : default;
        if (!facts.ChildCurrent)
            return new("unavailable", "The check lease expired. Execution will not be retried.", release);
        if (facts.Contained)
            return new("unavailable", "The host contained the interrupted check.", true);
        if (release && facts.ExecutionDeadline <= facts.Now)
            return new("timed-out", "The author check exceeded its execution budget.", true);
        return default;
    }
}
