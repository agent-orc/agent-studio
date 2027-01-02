namespace AgentStudio.Git;

/// <summary>
/// Decides whether a checkout needs the full <c>git fsck</c> and whether a
/// failed repair may run again. The check reads
/// the whole object graph (seconds on a large repository), so a healthy
/// checkout runs it rarely; the search for empty object files runs every time.
/// </summary>
internal static class CheckoutIntegritySchedule
{
    internal static readonly TimeSpan FullCheckInterval = TimeSpan.FromHours(6);

    /// <summary>The reason to run a full check now, or null when none is due.</summary>
    internal static string? FullCheckReason(
        bool emptyObjects, bool damaged, TimeSpan? sinceLastSuccess, bool damageReported)
        => emptyObjects ? "empty-objects"
            : damaged ? "remaining-damage"
            : sinceLastSuccess is not { } age ? "process-start"
            : damageReported ? "git-error"
            : age >= FullCheckInterval ? "interval"
            : null;

    /// <summary>How long the next repair waits after so many failed ones in a row.</summary>
    internal static TimeSpan RepairPause(int failedRepairs) => failedRepairs switch
    {
        <= 0 => TimeSpan.Zero,
        1 => TimeSpan.FromMinutes(5),
        2 => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromMinutes(60),
    };

    /// <summary>
    /// Whether a call returns the recorded damage without a check or a fetch.
    /// New damage ends the pause, because a repair can have another result then.
    /// </summary>
    internal static bool RepairPaused(int failedRepairs, TimeSpan? sinceLastFailure, bool newDamage)
        => !newDamage && sinceLastFailure is { } age && age < RepairPause(failedRepairs);

    /// <summary>
    /// Whether a passed check for <paramref name="reason"/> proves that the
    /// object IDs reported before it are unknown to the repository. During a
    /// repair a report can name an object that was damaged and then restored,
    /// so those checks prove nothing about it. The regular check starts afresh.
    /// </summary>
    internal static bool RemembersUnknownObjects(string reason) => reason is "process-start" or "git-error";
}
