using System.Text.Json;

namespace AgentStudio.Improvements;

public static class ImprovementStates
{
    public const string Planned = "planned";
    public const string Measuring = "measuring";
    public const string Closed = "closed";
}

/// <summary>One card of <c>GET /api/projects/{projectName}/improvements</c>.</summary>
public sealed record ImprovementCard(string Key, string Title, string Lane, string LossKey, string Label,
    double? StartMinutesPerCard, DateOnly? StartDay, double TargetMinutesPerCard, DateTime? LiveSince, string State,
    string? Outcome, double? BeforeMinutesPerCard, double? AfterMinutesPerCard, bool? TargetReached, string? Reason,
    string? Summary = null, TaskImprovementLesson? Lesson = null);

public sealed record ImprovementCardsResponse(IReadOnlyList<ImprovementCard> Cards);

internal enum ImprovementSaveStatus
{
    Saved,
    /// <summary>The policy refused the request.</summary>
    Refused,
    /// <summary>The card is live or its check is closed.</summary>
    Fixed,
    /// <summary>The card could not be written; <see cref="ImprovementSaveOutcome.Write"/> says why.</summary>
    NotWritten,
}

internal sealed record ImprovementSaveOutcome(ImprovementSaveStatus Status, TaskImprovement? Improvement = null,
    ImprovementRefusal? Refusal = null, TaskJsonWriteStatus Write = TaskJsonWriteStatus.Persisted);

/// <summary>
/// Saves the improvement of a card and closes its check once the list of
/// the week after the deploy is stored (AGT-5422). It never moves a card.
/// </summary>
public class ImprovementEffectService(
    ImprovementLossStore store,
    ImprovementLiveTimes liveTimes,
    TaskScannerService scanner,
    TaskMutationService mutations,
    TimelineLog timeline,
    ILogger<ImprovementEffectService> logger)
{
    /// <summary>Applies <see cref="ImprovementTargetPolicy"/> with the newest list of the project.</summary>
    internal ImprovementTargetDecision Decide(string? projectId, SetImprovementRequest? request)
        => ImprovementTargetPolicy.Decide(request, projectId is null ? null : store.ReadNewest(projectId));

    /// <summary>The newest list of the project, or null without one.</summary>
    internal ImprovementLossList? NewestList(string projectId) => store.ReadNewest(projectId);

    internal ImprovementSaveOutcome Save(TaskInfo card, string? projectId, SetImprovementRequest? request)
    {
        if (IsFixed(card)) return new(ImprovementSaveStatus.Fixed);
        var decision = Decide(projectId, request);
        return decision.Refusal is { } refusal
            ? new(ImprovementSaveStatus.Refused, Refusal: refusal) : Write(card, decision.Improvement);
    }

    internal ImprovementSaveOutcome Clear(TaskInfo card)
        => IsFixed(card) ? new(ImprovementSaveStatus.Fixed) : Write(card, null);

    private ImprovementSaveOutcome Write(TaskInfo card, TaskImprovement? improvement)
    {
        lock (TaskJsonFile.SyncRoot(card.FolderPath))
        {
            try
            {
                // The check can close between the read of the card and this write.
                if (mutations.ReadImprovement(card)?.Effect is not null) return new(ImprovementSaveStatus.Fixed);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                SilentCatch.Note(ex, "ImprovementEffectService: the card was removed before the write.");
                return new(ImprovementSaveStatus.NotWritten, Write: TaskJsonWriteStatus.Missing);
            }
            var written = mutations.WriteImprovement(card, improvement);
            return written == TaskJsonWriteStatus.Persisted
                ? new(ImprovementSaveStatus.Saved, improvement) : new(ImprovementSaveStatus.NotWritten, Write: written);
        }
    }

    /// <summary>
    /// Closes every check of the project whose lists are complete. False when a
    /// card could not be written or a list could not be opened, so the caller tries again.
    /// </summary>
    public virtual bool Run(ProjectRecord project)
    {
        var cards = Cards(project);
        if (cards.All(card => card.Improvement!.Effect is not null)) return true;
        var live = Live(cards);
        var complete = true;
        foreach (var card in cards.Where(card => card.Improvement!.Effect is null))
        {
            if (LiveSince(card, live) is not { } liveSince) continue;
            var improvement = card.Improvement!;
            var others = cards.Where(other => !ReferenceEquals(other, card) && other.Improvement!.LossKey == improvement.LossKey)
                .Select(other => (Key: KeyOf(other), Since: LiveSince(other, live)))
                .Where(other => other.Since is not null)
                .Select(other => new ImprovementOtherCard(other.Key, other.Since!.Value));
            var listInaccessible = false;
            var effect = ImprovementEffectCalculator.Evaluate(improvement, liveSince, day =>
            {
                var list = store.Read(project.Id, day, out var inaccessible);
                listInaccessible |= inaccessible;
                return list;
            }, others);
            if (listInaccessible)
            {
                // The result is final, so it must not rest on a list that is only unreadable now.
                complete = false;
                continue;
            }
            if (effect is null) continue;
            try
            {
                complete &= Close(card, improvement, effect);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(ex, "improvement-effect-failed card={Card}; the next sweep tries again", KeyOf(card));
                complete = false;
            }
        }
        return complete;
    }

    public ImprovementCardsResponse List(ProjectRecord project)
    {
        var cards = Cards(project);
        var live = cards.Any(card => card.Improvement!.Effect is null) ? Live(cards) : new Dictionary<string, DateTime>();
        return new(cards.Select(card => (Card: card, Row: Row(card, LiveSince(card, live))))
            .OrderBy(item => item.Row.State switch { ImprovementStates.Measuring => 0, ImprovementStates.Planned => 1, _ => 2 })
            .ThenByDescending(item => item.Row.LiveSince).ThenByDescending(item => item.Card.CreatedAt)
            .Select(item => item.Row).ToList());
    }

    /// <summary>
    /// Writes the event before the card: a repeated run after a failed card
    /// write finds the event and only stores the result, so there is one event.
    /// </summary>
    private bool Close(TaskInfo card, TaskImprovement improvement, TaskImprovementEffect effect)
    {
        lock (TaskJsonFile.SyncRoot(card.FolderPath))
        {
            // Changed, removed or closed since the scan: the next run reads the card again.
            if (mutations.ReadImprovement(card) != improvement) return false;
            var recorded = timeline.ReadHistory(card.FolderPath, row => row.Kind == TimelineEventKinds.ImprovementMeasured).Any();
            if (!recorded && !timeline.Append(card.FolderPath, TimelineEventKinds.ImprovementMeasured, TimelineActors.System,
                    ImprovementEffectCalculator.Summary(improvement, effect), details: new()
                    {
                        ["lossKey"] = improvement.LossKey,
                        ["outcome"] = effect.Outcome,
                        ["targetReached"] = effect.TargetReached ? "true" : "false",
                        ["reason"] = effect.Reason,
                    }))
                return false;
            if (mutations.WriteImprovement(card, improvement with { Effect = effect }) != TaskJsonWriteStatus.Persisted) return false;
        }
        logger.LogInformation("improvement-measured card={Card} loss={Loss} outcome={Outcome} targetReached={TargetReached}",
            KeyOf(card), improvement.LossKey, effect.Outcome, effect.TargetReached);
        return true;
    }

    private static ImprovementCard Row(TaskInfo card, DateTime? liveSince)
    {
        var improvement = card.Improvement!;
        var effect = improvement.Effect;
        return new(KeyOf(card), card.Title, card.State, improvement.LossKey, ImprovementLossBuilder.Label(improvement.LossKey),
            improvement.StartMinutesPerCard, improvement.StartDay, improvement.TargetMinutesPerCard, liveSince,
            effect is not null ? ImprovementStates.Closed
                : liveSince is not null ? ImprovementStates.Measuring : ImprovementStates.Planned,
            effect?.Outcome, effect?.BeforeMinutesPerCard, effect?.AfterMinutesPerCard, effect?.TargetReached, effect?.Reason,
            string.IsNullOrWhiteSpace(card.Summary) ? null : card.Summary.Trim(), improvement.Lesson);
    }

    private IReadOnlyList<TaskInfo> Cards(ProjectRecord project)
        => scanner.ScanAllJobsWithArchive().Where(card => card.Improvement is not null
            && WatchPathComparison.PathsEqual(card.WatchPath, project.StorageLocation)).ToList();

    private bool IsFixed(TaskInfo card)
        => card.Improvement?.Effect is not null || LiveSince(card, Live([card])) is not null;

    private IReadOnlyDictionary<string, DateTime> Live(IReadOnlyList<TaskInfo> cards)
        => cards.Count == 0 ? new Dictionary<string, DateTime>() : liveTimes.Read(cards[0].ProjectName);

    private static DateTime? LiveSince(TaskInfo card, IReadOnlyDictionary<string, DateTime> live)
        => card.Improvement?.Effect?.LiveSince ?? (live.TryGetValue(KeyOf(card), out var since) ? since : null);

    private static string KeyOf(TaskInfo card) => string.IsNullOrWhiteSpace(card.Key) ? card.Id : card.Key;
}
