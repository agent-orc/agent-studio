using System.Collections.Concurrent;
using System.Globalization;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// One card a pending release holds back. <see cref="Freed"/> is true when this
/// release is the last thing the card waits for.
/// </summary>
public sealed record ReleaseWaitingCard(string Key, string Title, string Project, string State, DateTime WaitingSince, bool Freed);

/// <summary>
/// AGT-5389: a finished card whose explicit release holds back other cards.
/// The counts cover every waiting card; <see cref="WaitingCards"/> holds only
/// the cards of projects the reader may see.
/// </summary>
public sealed record PendingRelease(string JobId, string WatchPath, string? Summary,
    IReadOnlyList<ReleaseWaitingCard> WaitingCards, int WaitingCount, int FreedCount, int ReadyCount)
{
    /// <summary>The reader holds the permission <c>PUT /api/tasks/{id}/release</c> checks; that route stays the authority.</summary>
    public bool CanRelease { get; init; }

    /// <summary>AGT-5469: why the green deploy policy does not release the card, in one sentence. Null while the project setting is off.</summary>
    public string? PolicyHold { get; init; }
}

/// <summary>
/// AGT-5389: finds the finished cards whose missing release holds back open
/// cards. A card counts as waiting when every dependency it still waits for is
/// a pending release, so a card behind two of them appears on both. Reads the
/// waits-on evaluation the pickup gate uses; it releases nothing.
/// </summary>
public static class PendingReleases
{
    public static IReadOnlyList<OperatorDecisionFact> Find(IEnumerable<TaskInfo> cards,
        Func<TaskInfo, WaitsOnStatus> waitsOn, Func<string, TaskInfo?> resolve, Func<TaskInfo, DateTime?> completedAt,
        Func<TaskInfo, string?>? policyHold = null)
    {
        var held = new Dictionary<string, (TaskInfo Finished, List<(TaskInfo Card, bool Freed)> Waiting)>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in Candidates(cards))
        {
            var status = waitsOn(card);
            var open = status.Items.Where(item => !item.Fulfilled).ToArray();
            if (status.CycleDetected || open.Length == 0 || !open.All(item => item.WaitingForRelease)) continue;
            foreach (var item in open)
            {
                if (resolve(item.Key) is not { } finished) continue;
                var key = OperatorDecisionFacts.CardKey(finished);
                if (!held.TryGetValue(key, out var entry)) held[key] = entry = (finished, []);
                entry.Waiting.Add((card, open.Length == 1));
            }
        }
        return held.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => Fact(pair.Key, pair.Value.Finished, pair.Value.Waiting, completedAt(pair.Value.Finished),
                policyHold?.Invoke(pair.Value.Finished)))
            .ToArray();
    }

    /// <summary>Open cards with at least one release-gated dependency.</summary>
    public static IReadOnlyList<TaskInfo> Candidates(IEnumerable<TaskInfo> cards)
        => cards.Where(card => !card.Fixture && !WaitsOnEvaluator.IsFulfilledState(card.State)
            && card.References.DependsOn.Any(edge => edge.ReleaseGate)).ToArray();

    /// <summary>
    /// Whether a fact still holds against the current cards. The facts are cached
    /// for one sweep, and a released card must leave the list at once.
    /// </summary>
    public static bool IsOpen(OperatorDecisionFact fact, Func<string, TaskInfo?> resolve)
        => fact is { CardKey: { } key, PendingRelease: { } release }
            && resolve(key) is { Released: false } finished && WaitsOnEvaluator.IsFulfilledState(finished.State)
            && release.WaitingCards.Any(waiting => resolve(waiting.Key) is { } card
                && !WaitsOnEvaluator.IsFulfilledState(card.State)
                && card.References.DependsOn.Any(edge => edge.ReleaseGate
                    && string.Equals(edge.Key.Trim(), key, StringComparison.OrdinalIgnoreCase)));

    private static OperatorDecisionFact Fact(string key, TaskInfo finished,
        IReadOnlyList<(TaskInfo Card, bool Freed)> waiting, DateTime? completedAt, string? policyHold)
    {
        // Without a recorded completion the lane entry is the latest possible one, so the wait is never overstated.
        var finishedAt = Utc(completedAt ?? finished.EnteredLaneAt);
        var rows = waiting.Select(entry => new ReleaseWaitingCard(OperatorDecisionFacts.CardKey(entry.Card), entry.Card.Title,
                entry.Card.ProjectName, entry.Card.State, Max(Utc(entry.Card.EnteredLaneAt), finishedAt), entry.Freed))
            .OrderByDescending(row => row.State == TaskStates.Ready).ThenBy(row => row.WaitingSince)
            .ThenBy(row => row.Key, StringComparer.Ordinal).ToArray();
        var ready = rows.Count(row => row.State == TaskStates.Ready);
        // The recorded completion separates a card that finishes again from its earlier occurrence.
        var stamp = (completedAt ?? finished.RecordedLaneEntryAt) is { } at ? Utc(at).ToString("O", CultureInfo.InvariantCulture) : "";
        var reason = $"{key} is finished but not released. {rows.Length} card{(rows.Length == 1 ? " waits" : "s wait")} for its release, "
            + $"{ready} in Ready.";
        return new OperatorDecisionFact(OperatorDecisionTypes.ReleasePending,
            string.Join("|", OperatorDecisionTypes.ReleasePending, finished.ProjectName, key, stamp),
            finished.ProjectName, key, reason, rows.Min(row => row.WaitingSince),
            [new("card", "/api/tasks/" + Uri.EscapeDataString(finished.Id))], Title: finished.Title)
        {
            PendingRelease = new(finished.Id, finished.WatchPath, finished.Summary, rows, rows.Length, rows.Count(row => row.Freed), ready)
                { PolicyHold = policyHold },
        };
    }

    private static DateTime Max(DateTime left, DateTime right) => left > right ? left : right;

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}

/// <summary>Reads the pending releases from the published board, so a sweep never refreshes the task index.</summary>
public sealed class PendingReleaseFactSource(
    Func<TaskIndexPublication?> published,
    Func<IReadOnlyCollection<TaskInfo>, IReadOnlyDictionary<string, TaskIntegrationStatus>> dependencyIntegration,
    Func<string, string?> integrationBranch,
    Func<TaskInfo, DateTime?> lastCompletion,
    Func<TaskInfo, string?>? policyHold = null) : IOperatorDecisionFactSource
{
    // Archiving restamps the lane entry, so an archived card's completion comes from its history, read once per lane entry.
    private readonly ConcurrentDictionary<string, (DateTime EnteredLaneAt, DateTime? Completed)> _completions = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.ReleasePending];

    public IReadOnlyList<OperatorDecisionFact>? Collect(DateTime nowUtc)
    {
        if (published() is not { } board) return null;
        var candidates = PendingReleases.Candidates(board.Live);
        if (candidates.Count == 0) return [];
        var references = board.AutomationReferences;
        var integration = dependencyIntegration(references.DependencyTargets(candidates));
        return PendingReleases.Find(candidates,
            card => references.EvaluateWaitsOn(card, integration, integrationBranch(card.ProjectName)),
            references.Resolve, CompletedAt, policyHold);
    }

    private DateTime? CompletedAt(TaskInfo card)
    {
        if (card.State != TaskStates.Archive) return card.RecordedLaneEntryAt;
        if (_completions.TryGetValue(card.TaskKey, out var known) && known.EnteredLaneAt == card.EnteredLaneAt)
            return known.Completed;
        var completed = lastCompletion(card);
        _completions[card.TaskKey] = (card.EnteredLaneAt, completed);
        return completed;
    }
}
