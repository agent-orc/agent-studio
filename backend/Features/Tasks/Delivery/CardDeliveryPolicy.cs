using System.Text.RegularExpressions;
using AgentStudio.Deploy;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>The facts of the newest state of the installation that no deploy record holds.</summary>
/// <param name="Waiting">Keys on the integration branch that are not live; null before the first refresh.</param>
/// <param name="LiveKeys">Keys the running release contains.</param>
/// <param name="LiveSince">When the running release went live.</param>
/// <param name="LiveSinceByCommit">When each release commit went live.</param>
internal sealed record CardDeliveryInstallation(IReadOnlyCollection<string>? Waiting, IReadOnlyCollection<string> LiveKeys,
    DateTimeOffset? LiveSince, IReadOnlyDictionary<string, DateTimeOffset> LiveSinceByCommit);

/// <summary>Joins the recorded events of a card to its delivery. Pure: no files, Git or clock.</summary>
internal static partial class CardDeliveryPolicy
{
    private const int LatestDeploys = 4;
    private const int MaxDeploys = 40;

    /// <summary>
    /// When the current delivery was handed in: the time its review subject names, else the last move
    /// from work to review. The subject is cleared when a new round starts, so a card at work has none.
    /// </summary>
    internal static DateTimeOffset? DeliveredAt(string state, DateTimeOffset? subjectCompletedAt, DateTimeOffset? lastHandover)
        => subjectCompletedAt is { } completed && completed != default ? completed
            : state is TaskStates.AutoReview or TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive
                ? lastHandover : null;

    /// <summary>
    /// The reviews of a card, oldest first. Only the claimed review of a card in review still runs; any
    /// other claim without a report was given up and is left out, as is a report without a time.
    /// </summary>
    internal static IReadOnlyList<CardDeliveryReview> Reviews(string state, string? currentAttempt,
        IReadOnlyDictionary<string, DateTimeOffset> claims,
        IReadOnlyList<(string AttemptId, DateTimeOffset? ReceivedAt, string? Outcome)> reports)
    {
        var reviews = reports.Select(report => (Start: claims.TryGetValue(report.AttemptId, out var start)
            ? start : (DateTimeOffset?)null, End: report.ReceivedAt, report.Outcome)).ToList();
        if (state == TaskStates.AutoReview && currentAttempt is not null && claims.TryGetValue(currentAttempt, out var running)
            && reports.All(report => report.AttemptId != currentAttempt))
            reviews.Add((running, null, null));
        return reviews.Where(review => review.Start is not null || review.End is not null)
            .OrderBy(review => review.Start ?? review.End)
            .Select((review, index) => new CardDeliveryReview(index + 1, review.Start, review.End, review.Outcome)).ToArray();
    }

    /// <summary>
    /// The integration that carries the current delivery. An event counts from the start of the last
    /// attempt and after the last stop, so the merge of an earlier round is not taken for this one.
    /// </summary>
    internal static CardDeliveryMerge? Merge(TaskIntegrationStatus? integration, DateTimeOffset? lastAttempt,
        DateTimeOffset? lastStop, IReadOnlyList<DateTimeOffset> own,
        IReadOnlyList<(string Key, bool Published, IReadOnlyList<DateTimeOffset> Merges)> repairs)
    {
        var integrated = integration?.Status == IntegrationStatuses.Integrated;
        if (integration is not null && !integrated && IntegrationStatuses.IsNotIntegrated(integration.Status)) return null;
        var from = new[] { lastAttempt, lastStop }.Max();
        var all = own.Select(at => (At: at, Through: (string?)null))
            .Concat(repairs.SelectMany(repair => repair.Merges.Select(at => (At: at, Through: (string?)repair.Key))))
            .OrderBy(item => item.At).ToArray();
        var current = all.Where(item => from is null || item.At >= from).Take(1).ToArray();
        if (current.Length == 0 && integrated) current = all.TakeLast(1).ToArray();
        if (current.Length > 0) return new(current[0].At, integration?.Sha, current[0].Through);
        var publisher = repairs.Where(repair => repair.Published).Select(repair => repair.Key).LastOrDefault();
        return integrated || publisher is not null ? new(null, integration?.Sha, publisher) : null;
    }

    /// <summary>
    /// The full check after the merge. A run closes its window on the tip of the integration branch, so
    /// a run whose window closed after the merge contains it. Null when the project has no full check.
    /// </summary>
    internal static CardDeliveryCheck? Check(CardDeliveryMerge? merge, TaskFullCheck? proven, PostMergeProjectState runs,
        DeployRecord? live, bool configured)
    {
        if (!configured) return null;
        if (merge is null) return new("waiting", null);
        bool After(PostMergeRunRecord run) => merge.At is { } at && (run.WindowClosedAtUtc ?? run.StartedAtUtc) > at
            && FaultRatePolicy.IsFull(run);
        var green = runs.Runs.Where(run => run is { Status: "green", FinishedAtUtc: not null } && After(run))
            .Select(run => run.FinishedAtUtc).Min() ?? proven?.FinishedAtUtc;
        if (green is not null) return new("green", green);
        if (live is not null && DeployCheck(live, runs) == "green") return new("green", CheckStep(live)?.EndedAtUtc);
        if (runs.ActiveRun is { } active && After(active)) return new("running", active.StartedAtUtc);
        var red = runs.Runs.Where(run => run.Status == "red" && After(run)).MaxBy(run => run.StartedAtUtc);
        return red is null ? new("waiting", null) : new("red", red.FinishedAtUtc);
    }

    internal static CardDeliveryDeploys Deploys(IReadOnlyCollection<string> keys, CardDeliveryMerge? merge,
        DateTimeOffset? since, IReadOnlyList<DeployRecord> records, PostMergeProjectState runs,
        CardDeliveryInstallation? installation)
    {
        bool Contains(DeployRecord record) => (record.CardsInRange ?? []).Intersect(keys, StringComparer.OrdinalIgnoreCase).Any();
        var switched = records.Where(record => record.Outcome is "succeeded" or "partial" or "rolled-back")
            .OrderByDescending(record => record.StartedAtUtc).ToArray();
        var live = LiveDeploy(keys, merge, switched);
        // A release without a record still tells that the card is live, not since when.
        var isLive = live is not null || merge is not null && installation is { } state
            && state.LiveKeys.Intersect(keys, StringComparer.OrdinalIgnoreCase).Any()
            && state.Waiting?.Intersect(keys, StringComparer.OrdinalIgnoreCase).Any() != true
            && (merge.At is null || merge.At <= state.LiveSince);
        var until = live?.StartedAtUtc;
        var shown = switched.Where((record, index) => index < LatestDeploys + 1 || ReferenceEquals(record, live)
                || since is not null && record.StartedAtUtc >= since && (until is null || record.StartedAtUtc <= until))
            .ToArray();
        if (shown.Length > MaxDeploys)
            shown = shown.Where((record, index) => index < MaxDeploys || ReferenceEquals(record, live)).ToArray();
        var next = isLive ? null : new CardDeliveryNextDeploy(merge is not null, installation?.Waiting?.Count);
        return new(isLive, live?.Id, next, shown.Select(record => new CardDeliveryDeploy(record.Id, Name(record),
            record.StartedAtUtc, LiveSince(record, installation), record.Outcome!,
            (record.CardsShipped ?? record.CardsInRange)?.Length, DeployCheck(record, runs), record.OutageSeconds,
            Contains(record))).ToArray());
    }

    /// <summary>The first deploy after the merge that brought the card and was not taken back.</summary>
    internal static DeployRecord? LiveDeploy(IReadOnlyCollection<string> keys, CardDeliveryMerge? merge,
        IEnumerable<DeployRecord> records)
    {
        if (merge is null) return null;
        var with = records.Where(record => record.Outcome == "succeeded"
                && (record.CardsShipped ?? []).Intersect(keys, StringComparer.OrdinalIgnoreCase).Any())
            .OrderBy(record => record.StartedAtUtc).ToArray();
        return merge.At is { } at ? with.FirstOrDefault(record => (record.EndedAtUtc ?? record.StartedAtUtc) >= at) : with.LastOrDefault();
    }

    /// <summary>The full check a deploy stands on: its own verification step, else the run on its exact commit.</summary>
    internal static string? DeployCheck(DeployRecord record, PostMergeProjectState runs)
        => (FullCheckEvidence.DeployStep(record) ?? FullCheckEvidence.PostMerge(runs, record.ToCommit))?.Status switch
        {
            FullCheckStatus.Green => "green",
            FullCheckStatus.Red => "red",
            FullCheckStatus.Unfinished => "running",
            _ => null,
        };

    private static DeployRecordStep? CheckStep(DeployRecord record)
        => (record.Steps ?? []).LastOrDefault(step => step.Name is "Full verification" or "verification");

    private static DateTimeOffset? LiveSince(DeployRecord record, CardDeliveryInstallation? installation)
    {
        if (record.Outcome != "succeeded") return null;
        if (installation?.LiveSinceByCommit.TryGetValue(record.ToCommit, out var observed) == true
            && observed >= record.StartedAtUtc && observed <= (record.EndedAtUtc ?? observed)) return observed;
        return (record.Steps ?? []).LastOrDefault(step => step.Outcome == "succeeded"
                && InstanceDeployStepKinds.FromName(step.Name.ToLowerInvariant().Replace(' ', '-')) == InstanceDeployStepKinds.ServerSwitch)
            ?.EndedAtUtc ?? record.EndedAtUtc;
    }

    // Some reporters number their deploys. Every other attempt id is opaque.
    private static string Name(DeployRecord record)
        => DeployNumber().Match(record.Id) is { Success: true } match ? match.Groups[1].Value
            : string.IsNullOrWhiteSpace(record.Version) ? record.ToCommit[..7] : record.Version;

    [GeneratedRegex(@"^(?:deploy[- ]+)?([1-9]\d*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeployNumber();
}
