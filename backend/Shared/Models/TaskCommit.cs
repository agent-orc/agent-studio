using System.Text.Json.Serialization;

namespace AgentStudio.Shared;

/// <summary>
/// Snapshot of the commit a job produced when transitioning from progress to
/// review. Cached in <c>job.json</c> so the board card and detail view can
/// render file count + SHA without re-running git per render.
///
/// <para>
/// Commit-attribution metadata (<see cref="Attribution"/> + <see cref="Confidence"/>)
/// is populated by the deterministic post-execution attribution step (ADR
/// "Commit-Attribution-Regel"). Legacy entries without an explicit
/// <see cref="Attribution"/> are treated as <see cref="CommitAttributionKinds.Legacy"/>
/// at render time so the UI distinguishes "we know this came from the rule
/// engine" from "this was stamped before attribution existed".
/// </para>
/// </summary>
public record TaskCommitInfo
{
    public string Sha { get; init; } = "";
    public string ShortSha { get; init; } = "";
    public string Message { get; init; } = "";
    /// <summary>
    /// Stable repository identity for this commit. New attribution writes the
    /// registered repository id when one is available, otherwise its remote
    /// URL. Legacy records are backfilled once from the informational
    /// <c>[repository]</c> message prefix.
    /// </summary>
    public string? Repository { get; init; }
    /// <summary>
    /// Delivery branch that carried this attributed commit. Remote attribution
    /// persists the exact runner/result ref here so acceptance can resolve the
    /// reviewed source from card data without reconstructing it from the task
    /// folder slug. Null on legacy and local commits that pre-date this field.
    /// </summary>
    public string? Branch { get; init; }
    /// <summary>
    /// Fenced run attempt that first produced this commit. Remote attribution
    /// stamps this together with <see cref="RunnerId"/> and
    /// <see cref="ResultSha"/> so a later generation can reuse the commit
    /// without claiming that it produced it. Null on legacy and local entries.
    /// </summary>
    public string? RunAttemptId { get; init; }
    /// <summary>Runner that owned <see cref="RunAttemptId"/>.</summary>
    public string? RunnerId { get; init; }
    /// <summary>
    /// Verified result tip whose delivery range proved this commit reachable.
    /// </summary>
    public string? ResultSha { get; init; }
    /// <summary>Most recent verified delivery containing this commit; null on legacy history.</summary>
    [JsonPropertyName("deliveryGeneration")]
    public int? DeliveryGeneration { get; init; }
    [JsonPropertyName("deliveryAttemptId")]
    public string? DeliveryAttemptId { get; init; }
    [JsonPropertyName("deliveryRef")]
    public string? DeliveryRef { get; init; }

    /// <summary>The just-in-time recovery of a missing reviewed commit chain produced this attribution.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecoveredAttribution { get; init; }
    /// <summary>Last reconciled decision, derived afresh by the integration projection.</summary>
    [JsonPropertyName("integrationRule")]
    public string? IntegrationRule { get; init; }
    /// <summary>
    /// Exact replacement object produced when the platform replayed this commit
    /// mechanically onto a newer integration base. The historical entry remains
    /// readable but no longer participates in integration completeness checks.
    /// </summary>
    [JsonPropertyName("supersededBySha")]
    public string? SupersededBySha { get; init; }
    /// <summary>
    /// Run attempt that replaced this commit's delivery generation. A non-null
    /// value keeps the commit as readable history while removing it from the
    /// current integration expectation. <see cref="TaskCommitSupersession.PendingAttempt"/>
    /// is used between an explicit requeue and publication of the replacement
    /// attempt, then resolved to the new fenced run attempt id.
    /// </summary>
    [JsonPropertyName("supersededByAttempt")]
    public string? SupersededByAttempt { get; init; }
    public int FilesChanged { get; init; }
    public List<string> Files { get; init; } = [];
    public DateTime At { get; init; }
    /// <summary>
    /// Completed-push backstop bookkeeping, distinct from
    /// <see cref="SupersededBySha"/>/<see cref="SupersededByAttempt"/> (which
    /// record a replacement delivery generation). One of
    /// <see cref="CommitPushStatuses"/>, or null while the commit is still a
    /// normal push candidate. <see cref="CommitPushStatuses.Superseded"/> means
    /// the commit is not reachable from the card's integrated result or from
    /// the remote target branch and the backstop has permanently stopped
    /// pushing it. <see cref="CommitPushStatuses.Rejected"/> means the remote
    /// rejected it as non-fast-forward through the full retry backoff and the
    /// backstop has permanently stopped retrying it.
    /// </summary>
    [JsonPropertyName("pushStatus")]
    public string? PushStatus { get; init; }
    /// <summary>Count of consecutive non-fast-forward push rejections recorded for this commit.</summary>
    [JsonPropertyName("pushAttempts")]
    public int PushAttempts { get; init; }
    /// <summary>Earliest time the backstop may retry a backed-off rejection. Null while not backing off.</summary>
    [JsonPropertyName("pushNextRetryAt")]
    public DateTime? PushNextRetryAtUtc { get; init; }
    /// <summary>Git error text from the most recent non-fast-forward rejection.</summary>
    [JsonPropertyName("pushError")]
    public string? PushError { get; init; }
    /// <summary>
    /// How the commit got attributed to this task. One of
    /// <see cref="CommitAttributionKinds"/>. Null on legacy job.json entries
    /// that pre-date the attribution step; the reader treats null as
    /// <see cref="CommitAttributionKinds.Legacy"/>.
    /// </summary>
    public string? Attribution { get; init; }
    /// <summary>
    /// Confidence of an automatic attribution (0..1). Null for legacy
    /// entries. The frontend renders a small badge when this is present so
    /// the operator can see where the system was uncertain.
    /// </summary>
    public double? Confidence { get; init; }
}

/// <summary>Compatibility parser for the historical <c>[repository]</c> subject prefix.</summary>
public static class TaskCommitRepository
{
    public static string? FromMessagePrefix(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) || message[0] != '[') return null;
        var close = message.IndexOf(']');
        if (close is <= 1 or > 160) return null;
        var value = message[1..close].Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static TaskCommitInfo NormalizeLegacy(TaskCommitInfo commit)
        => !string.IsNullOrWhiteSpace(commit.Repository)
            ? commit
            : commit with { Repository = FromMessagePrefix(commit.Message) };
}

/// <summary>Durable values used by commit-generation supersession.</summary>
public static class TaskCommitSupersession
{
    /// <summary>
    /// Replacement identity used after an integration-failure requeue but
    /// before the next remote delivery has supplied its run attempt id.
    /// </summary>
    public const string PendingAttempt = "next-attempt";

    public static bool IsSuperseded(TaskCommitInfo commit)
        => !string.IsNullOrWhiteSpace(commit.SupersededBySha)
            || !string.IsNullOrWhiteSpace(commit.SupersededByAttempt);

    /// <summary>
    /// AGT-2817 - the commit carries the <see cref="PendingAttempt"/>
    /// placeholder: it was requeued and the replacement has not published yet.
    /// This is a pending state, not the verdict "this commit was replaced".
    /// Rendering it as a replacement is what made AGT-2706's shipped delivery
    /// read as superseded long after it had been integrated.
    /// </summary>
    public static bool IsReplacementPending(TaskCommitInfo commit)
        => string.IsNullOrWhiteSpace(commit.SupersededBySha)
            && string.Equals(
                commit.SupersededByAttempt?.Trim(),
                PendingAttempt,
                StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A named successor exists: a replacement SHA, or a resolved run attempt
    /// id that is not the placeholder. Only this is "replaced by this".
    /// </summary>
    public static bool IsReplaced(TaskCommitInfo commit)
        => IsSuperseded(commit) && !IsReplacementPending(commit);

    /// <summary>
    /// A later run attempt took over this commit's delivery. A replacement SHA
    /// alone is the platform's own integration of the same delivery after a
    /// rebase, so the delivery stays current and the replacement can prove it.
    /// </summary>
    public static bool IsReplacedByLaterDelivery(TaskCommitInfo commit)
        => !string.IsNullOrWhiteSpace(commit.SupersededByAttempt)
            && !string.Equals(commit.SupersededByAttempt.Trim(), PendingAttempt, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Commits that still count towards the card's current delivery
    /// expectation. A pending placeholder keeps the commit effective: until a
    /// replacement publishes, it is still the only delivery the card has.
    /// </summary>
    public static bool IsEffectiveDelivery(TaskCommitInfo commit)
        => !IsReplaced(commit);

    /// <summary>
    /// One of <see cref="CommitSupersessionStates"/>, for callers that render
    /// the distinction instead of re-deriving it.
    /// </summary>
    public static string State(TaskCommitInfo commit)
    {
        if (IsReplaced(commit)) return CommitSupersessionStates.Replaced;
        return IsReplacementPending(commit)
            ? CommitSupersessionStates.ReplacementPending
            : CommitSupersessionStates.Current;
    }
}

/// <summary>
/// Wire values for <see cref="TaskCommitSupersession.State"/>. The UI must not
/// render <see cref="ReplacementPending"/> with replacement wording.
/// </summary>
public static class CommitSupersessionStates
{
    /// <summary>No supersession marker; the commit is the card's live delivery.</summary>
    public const string Current = "current";

    /// <summary>Requeued, replacement not published yet.</summary>
    public const string ReplacementPending = "replacement-pending";

    /// <summary>Replaced by a named successor SHA or resolved attempt id.</summary>
    public const string Replaced = "replaced";

    public static readonly string[] All = [Current, ReplacementPending, Replaced];
}

/// <summary>Terminal <see cref="TaskCommitInfo.PushStatus"/> values the completed-push backstop persists.</summary>
public static class CommitPushStatuses
{
    /// <summary>Not an ancestor of the card's integrated result or of the remote target branch; never attempted again.</summary>
    public const string Superseded = "superseded";
    /// <summary>Rejected as non-fast-forward through the full retry backoff; never attempted again.</summary>
    public const string Rejected = "push-rejected";
}

/// <summary>
/// New push-bookkeeping values to persist for one commit's <c>task.json</c>
/// entry, applied by <c>TaskMutationService.MarkCommitPushOutcomesOnFolder</c>.
/// Every field is a full replacement, not a merge, so callers pass the
/// complete next state for the fields this record owns.
/// </summary>
public sealed record CommitPushOutcome(
    string? PushStatus,
    int PushAttempts,
    DateTime? PushNextRetryAtUtc,
    string? PushError)
{
    public static readonly CommitPushOutcome Cleared = new(null, 0, null, null);

    public static CommitPushOutcome Superseded(TaskCommitInfo commit)
        => new(CommitPushStatuses.Superseded, commit.PushAttempts, null, null);

    public static CommitPushOutcome Backoff(int attempts, DateTime nextRetryAtUtc, string? error)
        => new(null, attempts, nextRetryAtUtc, error);

    public static CommitPushOutcome Rejected(int attempts, string? error)
        => new(CommitPushStatuses.Rejected, attempts, null, error);
}

/// <summary>
/// One commit that the deterministic attribution rule subtracted from a
/// task's commit set (see ADR "Commit-Attribution-Regel"). An internal
/// rule-engine value: the engine emits these so the post-step can log how
/// many commits it withheld and why. Not persisted onto <see cref="TaskInfo"/>
/// and not surfaced in the UI.
/// </summary>
public record TaskExcludedCommitInfo
{
    public string Sha { get; init; } = "";
    public string ShortSha { get; init; } = "";
    /// <summary>One of <see cref="CommitExclusionReasons"/>. Free-form on read.</summary>
    public string Reason { get; init; } = CommitExclusionReasons.Other;
    /// <summary>Commit subject (first line). Optional.</summary>
    public string? Subject { get; init; }
    public DateTime At { get; init; }
}

/// <summary>
/// String constants for <see cref="TaskCommitInfo.Attribution"/>. Kept as
/// constants (not an enum) so the wire format stays a literal string and
/// hand-written job.json files remain readable.
/// </summary>
public static class CommitAttributionKinds
{
    /// <summary>The deterministic rule engine attributed this commit.</summary>
    public const string Automatic = "automatic";
    /// <summary>
    /// An operator attached an already-existing integration commit through the
    /// API-owned integration backfill route. This is deliberately narrower
    /// than the retired generic include/exclude override surface.
    /// </summary>
    public const string Manual = "manual";
    /// <summary>
    /// Legacy entry without explicit attribution (job.json pre-dates the
    /// attribution step). Treated as "trust the existing stamp" by readers.
    /// </summary>
    public const string Legacy = "legacy";

    public static readonly string[] All = [Automatic, Manual, Legacy];

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Legacy;
        var v = value.Trim();
        foreach (var k in All)
            if (string.Equals(k, v, StringComparison.OrdinalIgnoreCase)) return k;
        return Legacy;
    }
}

/// <summary>
/// String constants for <see cref="TaskExcludedCommitInfo.Reason"/>. The
/// rule engine writes one of these; the UI maps each to a human-friendly
/// hover label.
/// </summary>
public static class CommitExclusionReasons
{
    /// <summary>Crash-recovery commit that names another task in its message.</summary>
    public const string CrashRecoveryOfOtherTask = "crash-recovery-of-other-task";
    /// <summary>Submodule / stable update commits that don't belong to any one task.</summary>
    public const string UpdateStableBump = "update-stable-bump";
    /// <summary>git pull merge commits produced by the update-stable workflow.</summary>
    public const string MergeCommit = "merge-commit";
    /// <summary>Commit landed before the task's first start; outside the window.</summary>
    public const string OutsideTaskWindow = "outside-task-window";
    /// <summary>Unrecognized exclusion reason.</summary>
    public const string Other = "other";

    public static readonly string[] All =
        [CrashRecoveryOfOtherTask, UpdateStableBump, MergeCommit, OutsideTaskWindow, Other];

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Other;
        var v = value.Trim();
        foreach (var r in All)
            if (string.Equals(r, v, StringComparison.OrdinalIgnoreCase)) return r;
        return Other;
    }
}

/// <summary>Per-commit integration evidence; persisted decisions never replace fresh Git facts.</summary>
public static class CommitIntegrationRules
{
    public const string Ancestor = "ancestor";
    public const string IntegratedByContent = "integrated-by-content";
    public const string Superseded = "superseded";
    public const string Missing = "missing";
    public const string LifecycleMarker = "lifecycle-marker";
}
