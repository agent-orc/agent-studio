using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentStudio.Runner;

/// <summary>
/// The unfinished files of a coding run whose host went down. The runner saves
/// them on a branch before it releases the dead attempt.
///
/// <para>
/// The card's timeline entry is the only record. The prompt of the next run is
/// derived from it, so a repeated release adds nothing and a delivery retires the
/// prompt section without a second write.
/// </para>
/// </summary>
public sealed partial record InterruptedRunWork(string Ref, string CommitSha, int? ChangedFiles)
{
    /// <summary>The outcome a runner reports when the lease deadline passed while its host was down.</summary>
    public const string DeadlineOutcome = "authority-deadline-exhausted";

    public const string Heading = "## Unfinished work of an interrupted run";

    private const string SalvagePrefix = "refs/heads/agent-studio/salvage/";

    /// <summary>
    /// The saved work a release names, or null. Both values reach a prompt and a
    /// shell command in it, so only a runner salvage ref and a full commit id pass.
    /// </summary>
    public static InterruptedRunWork? From(string? branch, string? commitSha, int? changedFiles)
    {
        if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(commitSha)) return null;
        var reference = branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch : $"refs/heads/{branch}";
        return reference.StartsWith(SalvagePrefix, StringComparison.Ordinal)
               && RefShape().IsMatch(reference) && CommitShape().IsMatch(commitSha)
            ? new InterruptedRunWork(reference, commitSha, changedFiles is > 0 ? changedFiles : null)
            : null;
    }

    /// <summary>Writes the timeline entry once per run attempt.</summary>
    public bool Record(TimelineLog timeline, string folderPath, string attemptId, string? host, DateTime nowUtc)
    {
        var details = new Dictionary<string, string> { ["ref"] = Ref, ["sha"] = CommitSha };
        if (ChangedFiles is { } count) details["changedFiles"] = count.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(host)) details["host"] = host;
        return timeline.Append(folderPath, new TimelineEvent
        {
            Ts = nowUtc,
            Kind = TimelineEventKinds.InterruptedWorkSaved,
            Actor = TimelineActors.System,
            Summary = $"The host cut the run off. Its unfinished work{FileCount()} is saved as commit {CommitSha} on {Ref}.",
            RunId = attemptId,
            Details = details,
        }, previous => previous.Kind == TimelineEventKinds.InterruptedWorkSaved && previous.RunId == attemptId);
    }

    /// <summary>The newest saved work that no later run of the card has delivered past.</summary>
    public static InterruptedRunWork? Pending(IReadOnlyList<TimelineEvent> timeline)
    {
        for (var index = timeline.Count - 1; index >= 0; index--)
        {
            var entry = timeline[index];
            if (IsDelivery(entry)) return null;
            if (entry.Kind != TimelineEventKinds.InterruptedWorkSaved) continue;
            var details = entry.Details;
            return From(details?.GetValueOrDefault("ref"), details?.GetValueOrDefault("sha"),
                int.TryParse(details?.GetValueOrDefault("changedFiles"), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var count) ? count : null);
        }
        return null;
    }

    public static string AppendSection(string prompt, IReadOnlyList<TimelineEvent> timeline)
        => Pending(timeline) is { } work
            ? (prompt.TrimEnd() + "\n\n" + work.Section()).TrimStart()
            : prompt;

    private string Section()
        => $"{Heading}\n\n"
           + $"A previous run of this card was cut off by its host. Its unfinished files{FileCount()} are saved "
           + $"on `{Ref}` at commit `{CommitSha}`. They are not merged into your worktree.\n\n"
           + $"Read the change before you start: `git fetch origin {Ref}`, then `git diff HEAD...{CommitSha}`. "
           + "Take over what fits the card and check it like your own work. Nobody has reviewed or tested it.";

    private string FileCount() => ChangedFiles switch
    {
        null => string.Empty,
        1 => " (1 changed file)",
        { } count => $" ({count.ToString(CultureInfo.InvariantCulture)} changed files)",
    };

    // A remote delivery is a done run that was not sent back. A local run records
    // no such verdict, so its move into review counts.
    private static bool IsDelivery(TimelineEvent entry)
        => entry.Kind switch
        {
            TimelineEventKinds.AgentRunFinished =>
                string.Equals(entry.Details?.GetValueOrDefault("status"), "done", StringComparison.OrdinalIgnoreCase)
                && entry.Details?.ContainsKey("deliveryAction") != true,
            TimelineEventKinds.LaneChanged => entry.Details?.GetValueOrDefault("to") is TaskStates.AutoReview,
            _ => false,
        };

    [GeneratedRegex(@"\A[A-Za-z0-9._/\-]+\z")]
    private static partial Regex RefShape();

    [GeneratedRegex(@"\A[0-9a-fA-F]{40}(?:[0-9a-fA-F]{24})?\z")]
    private static partial Regex CommitShape();
}
