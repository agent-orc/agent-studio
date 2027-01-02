namespace AgentStudio.Integration;

/// <summary>
/// One stop of a delivery at the merge (AGT-5864). Null files or cards mean that the record
/// does not hold them, which is not the same as none.
/// </summary>
/// <param name="DevelopSha">The commit of the integration branch the delivery was merged into.</param>
/// <param name="ChangedBy">Keys of the other cards that changed these files, newest change first.</param>
public sealed record MergeStop(DateTimeOffset At, string? DeliverySha, string? DevelopSha,
    IReadOnlyList<string>? Files, IReadOnlyList<string>? ChangedBy);

/// <summary>
/// The record of stops at the merge. New stops are append-only <c>merge_stopped</c> rows in the
/// timeline of the card. Older stops are read from the recovery rows of the timeline and from the
/// conflict reports of the pipeline. See docs/system/domains/pipeline.md, "Stops at the merge".
/// </summary>
internal static class MergeStopLog
{
    private const string StopIdKey = "stopId";
    private static readonly TimeSpan SameStopWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Records a merge attempt that ended in a conflict. A repeated attempt of the same delivery
    /// with the same conflicting files adds nothing, also when develop moved in between. A failed
    /// write or an unreadable Git range never changes the outcome of the integration.
    /// </summary>
    internal static void Record(TimelineLog timeline, GitService? git, TaskInfo card, string integrationBranch,
        string? deliverySha, MergeIntoIntegrationResult result, ILogger logger)
    {
        if (result.Outcome is not (MergeIntoIntegrationOutcome.Conflict or MergeIntoIntegrationOutcome.AgentRoundRequired))
            return;
        var files = result.ConflictedFiles.Concat(result.ConflictReport?.ConflictedFiles ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0) return;
        var branch = TaskIntegrationBranch.Name(integrationBranch);
        var delivery = Known(result.ConflictReport?.DeliverySha) ?? Known(deliverySha);
        var tip = Known(result.ConflictReport?.IntegrationTipSha) ?? Known(result.PreviousIntegrationSha);
        var stopId = IntegrationConflictLedger.Hash($"{branch}\n{delivery}\n{string.Join('\n', files)}");
        bool Same(TimelineEvent row) => row.Kind == TimelineEventKinds.MergeStopped
            && row.Details?.GetValueOrDefault(StopIdKey) == stopId;
        if (timeline.ReadAll(card.FolderPath).Any(Same)) return;

        var details = new Dictionary<string, string>
        {
            [StopIdKey] = stopId,
            ["integrationBranch"] = branch,
            ["files"] = string.Join('\n', files),
        };
        if (delivery is not null) details["resultSha"] = delivery;
        if (tip is not null) details["integrationTipSha"] = tip;
        if (ChangedBy(git, card, delivery, tip, files, logger) is { } cards)
            details["changedBy"] = string.Join(", ", cards);
        timeline.Append(card.FolderPath, new TimelineEvent
        {
            Ts = DateTime.UtcNow,
            Kind = TimelineEventKinds.MergeStopped,
            Actor = TimelineActors.System,
            Summary = $"The merge into {branch} stopped: {files.Length} {(files.Length == 1 ? "file" : "files")} "
                + "clashed with changes of other cards.",
            Details = details,
        }, Same);
    }

    private static IReadOnlyList<string>? ChangedBy(GitService? git, TaskInfo card, string? delivery, string? tip,
        IReadOnlyList<string> files, ILogger logger)
    {
        if (git is null || delivery is null || tip is null) return null;
        try
        {
            return git.ResolveRepoRootForWatchPath(card.WatchPath) is { } repo
                ? git.CardsBehindMergeStop(repo, card.ProjectName, card.Key ?? card.Id, delivery, tip, files) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning(ex, "The cards behind a merge stop of {JobId} could not be read", card.Id);
            return null;
        }
    }

    /// <summary>Every stop of one card, oldest first.</summary>
    /// <param name="attribution">Cards an older conflict record names for a delivery, a develop commit and a branch.</param>
    internal static IReadOnlyList<MergeStop> Read(IReadOnlyList<TimelineEvent> ledger, PipelineExecutionRecord? pipeline,
        string cardKey, Func<string, string, string, IReadOnlyList<string>?>? attribution = null)
    {
        var stops = new List<MergeStop>();
        foreach (var row in ledger.Where(row => row.Kind == TimelineEventKinds.MergeStopped)) Add(stops, FromStopRow(row));
        foreach (var row in ledger.Where(IsOlderStop)) Add(stops, FromOlderRow(row));
        foreach (var step in new[] { pipeline }.Concat(pipeline?.PreviousAttempts ?? [])
                     .SelectMany(record => record?.Steps ?? []))
            if (step is { ConflictReport: { } report } && (step.CompletedAt ?? step.StartedAt) is { } at)
                Add(stops, FromReport(report, at) with
                {
                    ChangedBy = Known(report.DeliverySha) is { } delivery && Known(report.IntegrationTipSha) is { } tip
                        ? attribution?.Invoke(report.IntegrationBranch, delivery, tip) : null,
                });
        return stops.OrderBy(stop => stop.At).Select(stop => stop with
        {
            ChangedBy = stop.ChangedBy?.Where(key => !key.Equals(cardKey, StringComparison.OrdinalIgnoreCase)).ToArray(),
        }).ToArray();
    }

    private static MergeStop FromStopRow(TimelineEvent row) => new(Utc(row.Ts), Detail(row, "resultSha"),
        Detail(row, "integrationTipSha"), List(Detail(row, "files"), "\n"), Detail(row, "changedBy", keepEmpty: true) is { } cards
            ? List(cards, ", ") ?? [] : null);

    private static MergeStop FromOlderRow(TimelineEvent row) => new(Utc(row.Ts), Known(Detail(row, "resultSha")),
        Known(Detail(row, "integrationTipSha")), List(Detail(row, "conflictedFiles"), ", "), List(Detail(row, "involvedCards"), ", "));

    private static MergeStop FromReport(IntegrationConflictReport report, DateTime at) => new(Utc(at),
        Known(report.DeliverySha), Known(report.IntegrationTipSha),
        report.ConflictedFiles.Count == 0 ? null : report.ConflictedFiles, null);

    // A recovery row without files can also stand for a red gate or an unclear attribution.
    private static bool IsOlderStop(TimelineEvent row)
        => row.Kind is TimelineEventKinds.IntegrationRecoveryQueued or TimelineEventKinds.IntegrationFailed
           && (Detail(row, "conflictedFiles") is not null
               || Detail(row, "outcome") == nameof(MergeIntoIntegrationOutcome.Conflict)
               || Detail(row, "reason") == AcceptedIntegrationFailureCodes.MergeConflict);

    private static void Add(List<MergeStop> stops, MergeStop next)
    {
        var index = stops.FindIndex(stop => SameStop(stop, next));
        if (index < 0) { stops.Add(next); return; }
        var known = stops[index];
        stops[index] = known with
        {
            At = known.At < next.At ? known.At : next.At,
            DeliverySha = known.DeliverySha ?? next.DeliverySha,
            DevelopSha = known.DevelopSha ?? next.DevelopSha,
            Files = known.Files ?? next.Files,
            ChangedBy = known.ChangedBy ?? next.ChangedBy,
        };
    }

    private static bool SameStop(MergeStop left, MergeStop right)
    {
        if (left.DeliverySha is not null && right.DeliverySha is not null && !Same(left.DeliverySha, right.DeliverySha))
            return false;
        if (left.DevelopSha is not null && Same(left.DevelopSha, right.DevelopSha)) return true;
        if (left.Files is not null && right.Files is not null)
            return left.DeliverySha is not null && right.DeliverySha is not null
                && left.Files.ToHashSet(StringComparer.Ordinal).SetEquals(right.Files);
        return (left.At - right.At).Duration() <= SameStopWindow;
    }

    private static bool Same(string left, string? right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static string? Known(string? sha) => ReviewSubjectStore.IsValidResultSha(sha) ? sha : null;

    private static string? Detail(TimelineEvent row, string key, bool keepEmpty = false)
        => row.Details?.GetValueOrDefault(key) is { } value && (keepEmpty || value.Length > 0) ? value : null;

    private static IReadOnlyList<string>? List(string? value, string separator)
        => value?.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } items
            ? items : null;

    private static DateTimeOffset Utc(DateTime value)
        => new(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
