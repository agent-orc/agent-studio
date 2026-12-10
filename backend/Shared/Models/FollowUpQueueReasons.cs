namespace AgentStudio.Shared;

/// <summary>
/// Wire values of <see cref="ContinueJobQueuedInfo.Reason"/>. Also used as the
/// <see cref="PendingIntent.SavedReason"/> and as the qualifier of the lane
/// transition detail (<c>follow-up-queued-&lt;reason&gt;</c>), so one string
/// explains the 202 response, the saved file, and the ledger row.
/// </summary>
public static class FollowUpQueueReasons
{
    /// <summary>The project's runner slots were all taken by another task.</summary>
    public const string ProjectBusy = "project-busy";

    /// <summary>The card's lane does not admit a locally spawned follow-up run.</summary>
    public const string LaneNotRunnable = "lane-not-runnable";

    /// <summary>A finished delivery is being post-processed or judged.</summary>
    public const string DeliveryUnderReview = "delivery-under-review";

    /// <summary>The project routes execution to a remote runner.</summary>
    public const string RemoteExecution = "remote-execution";

    /// <summary>
    /// Prefix of the <see cref="PendingIntent.SavedReason"/> written when a stop
    /// path rescued an unconsumed follow-up from a run it killed. Distinguishes
    /// a rescued follow-up from one that was queued by admission, which is how
    /// the start-window check tells a lost run from a leftover queue entry.
    /// </summary>
    public const string RunStoppedPrefix = "run-stopped:";

    /// <summary>Reason string for a follow-up rescued from a stopped run.</summary>
    public static string RunStopped(string why) => RunStoppedPrefix + why;

    /// <summary>True for a <see cref="PendingIntent.SavedReason"/> written by a stop path.</summary>
    public static bool IsRunStopped(string? savedReason) =>
        savedReason?.StartsWith(RunStoppedPrefix, StringComparison.Ordinal) == true;
}
