using AgentStudio.Operator;

namespace AgentStudio.DailyUpdate;

/// <summary>The order of the open decisions, as on the phone's Decide page (<c>decide-order.ts</c>). Pure.</summary>
internal static class EpisodeOrder
{
    /// <summary>More finished results than this stand behind everything else.</summary>
    private const int MaxResults = 10;

    /// <summary>A date within 24 hours first, then the most cards that wait, then the longest wait.</summary>
    internal static IReadOnlyList<DecisionBriefItem> MostImportant(IReadOnlyList<DecisionBriefItem> items, DateTime nowUtc, TimeZoneInfo zone)
    {
        var manyResults = items.Count(item => item.Group == DecisionBriefGroups.Accept) > MaxResults;
        bool IsDue(DecisionBriefItem item) => Deadline(item, zone) is { } at && at - nowUtc <= TimeSpan.FromDays(1);
        return items.OrderBy(item => manyResults && item.Group == DecisionBriefGroups.Accept)
            .ThenByDescending(IsDue).ThenBy(item => IsDue(item) ? Deadline(item, zone) : null)
            .ThenByDescending(item => item.HeldCards).ThenBy(item => item.WaitingSince)
            .ThenBy(item => item.OccurrenceId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>When the answer is due. Midnight UTC stands for the whole day and lasts until its local end.</summary>
    internal static DateTime? Deadline(DecisionBriefItem item, TimeZoneInfo zone) => item.DueAt switch
    {
        null => null,
        { TimeOfDay.Ticks: 0 } day => Tokens.UsageCockpitProjection.ToUtc(day.Date.AddDays(1), zone).AddSeconds(-1),
        { } at => at,
    };
}
