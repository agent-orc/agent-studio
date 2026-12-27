namespace AgentStudio.Improvements;

/// <summary>A coding attempt that repeats work, with the timeline event that queued it.</summary>
public sealed record ImprovementExtraRound(string Trigger, string TaskKey, double Seconds);

/// <summary>
/// Finds the extra coding rounds. An attempt is an extra round when the card's
/// timeline has a queue event between the start of its previous attempt and its
/// own start; the latest such event names the reason, so an attempt counts once.
/// </summary>
public static class ImprovementExtraRounds
{
    public static bool IsTrigger(TimelineEvent row)
        => row.Kind is TimelineEventKinds.IntegrationRecoveryQueued or TimelineEventKinds.QualityLoopReopened;

    /// <summary>
    /// The extra rounds that started in <c>[since, until)</c>. <paramref name="attempts"/>
    /// also holds the earlier attempts, which bound the search. Attempts without
    /// command events are left out, as in the coding composition of the run-time report.
    /// </summary>
    public static IReadOnlyList<ImprovementExtraRound> Find(IEnumerable<RunTimeBreakdown> attempts,
        DateTime since, DateTime until, Func<string, IReadOnlyList<TimelineEvent>> eventsOfCard)
    {
        var rounds = new List<ImprovementExtraRound>();
        foreach (var card in attempts.Where(a => a.Kind == RunTimeAttemptKinds.Coding)
                     .GroupBy(a => a.TaskKey, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = card.OrderBy(a => a.StartedAt).ToList();
            if (!ordered.Any(a => InWindow(a))) continue;
            var triggers = eventsOfCard(card.Key).Where(IsTrigger).Select(e => (At: Utc(e.Ts), e.Kind)).ToList();
            var previous = DateTime.MinValue;
            foreach (var attempt in ordered)
            {
                if (InWindow(attempt) && attempt.HasCommandEvents)
                {
                    var trigger = triggers.Where(t => t.At > previous && t.At <= attempt.StartedAt)
                        .OrderBy(t => t.At).Select(t => t.Kind).LastOrDefault();
                    if (trigger is not null)
                        rounds.Add(new ImprovementExtraRound(trigger, attempt.TaskKey, attempt.WallSeconds));
                }
                previous = attempt.StartedAt;
            }
        }
        return rounds;

        bool InWindow(RunTimeBreakdown attempt) => attempt.StartedAt >= since && attempt.StartedAt < until;
    }

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Local
        ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
