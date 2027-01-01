namespace AgentStudio.Git;

/// <summary>
/// Decides whether a checkout needs the full <c>git fsck</c>. The check reads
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

    /// <summary>
    /// Whether a passed check for <paramref name="reason"/> proves that the
    /// object IDs reported before it are unknown to the repository. During a
    /// repair a report can name an object that was damaged and then restored,
    /// so those checks prove nothing about it. The regular check starts afresh.
    /// </summary>
    internal static bool RemembersUnknownObjects(string reason) => reason is "process-start" or "git-error";
}
