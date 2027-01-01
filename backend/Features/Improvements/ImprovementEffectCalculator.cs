using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;

namespace AgentStudio.Improvements;

/// <summary>Another card of the project that names the same loss and is live.</summary>
public sealed record ImprovementOtherCard(string Key, DateTime LiveSince);

/// <summary>
/// The before and after rules of a card's improvement (AGT-5422). Day L is the
/// UTC day the card went live; a list of day D covers the seven days before D.
/// Variation and movement are those of <see cref="ChangeEffectCalculator"/>.
/// </summary>
public static class ImprovementEffectCalculator
{
    private const int DaysToAfterList = 8;

    /// <summary>The outcome, or null while the list of day L + 8 does not exist.</summary>
    public static TaskImprovementEffect? Evaluate(TaskImprovement improvement, DateTime liveSince,
        Func<DateOnly, ImprovementLossList?> listOfDay, IEnumerable<ImprovementOtherCard> others)
    {
        var day = DateOnly.FromDateTime(liveSince);
        if (listOfDay(ClosingDay(liveSince)) is not { } afterList) return null;

        var beforeLists = new[] { -21, -14, -7, 0 }.Select(offset => listOfDay(day.AddDays(offset))).ToArray();
        var weeks = beforeLists.Select(list => list is null ? null : MinutesPerCard(list, improvement.LossKey)).ToArray();
        var before = weeks[^1];
        var after = MinutesPerCard(afterList, improvement.LossKey);

        var from = day.AddDays(-7).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var until = day.AddDays(DaysToAfterList).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var overlapping = others.Where(card => card.LiveSince >= from && card.LiveSince < until)
            .Select(card => card.Key).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

        var (outcome, reason) = Decide(improvement.LossKey, beforeLists.Count(list => list is not null), weeks, before, after, overlapping);
        return new TaskImprovementEffect
        {
            LiveSince = liveSince,
            BeforeMinutesPerCard = before,
            AfterMinutesPerCard = after,
            Outcome = outcome,
            TargetReached = after <= improvement.TargetMinutesPerCard,
            Reason = reason,
        };
    }

    /// <summary>The day whose list closes the check of a card that went live at <paramref name="liveSince"/>.</summary>
    internal static DateOnly ClosingDay(DateTime liveSince) => DateOnly.FromDateTime(liveSince).AddDays(DaysToAfterList);

    /// <summary>The text of the timeline event, for example "Builds in coding runs: 29.4 to 18.1 minutes per card. Better. Target 20 reached."</summary>
    public static string Summary(TaskImprovement improvement, TaskImprovementEffect effect)
    {
        var outcome = effect.Outcome switch
        {
            StudioChangeOutcomes.Better => "Better",
            StudioChangeOutcomes.Worse => "Worse",
            StudioChangeOutcomes.NoVisibleEffect => "No visible effect",
            _ => "Not attributable",
        };
        var text = $"{ImprovementLossBuilder.Label(improvement.LossKey)}: {Number(effect.BeforeMinutesPerCard)} to "
            + $"{Number(effect.AfterMinutesPerCard)} minutes per card. {outcome}. "
            + $"Target {Number(improvement.TargetMinutesPerCard)} {(effect.TargetReached ? "reached" : "not reached")}.";
        return effect.Outcome == StudioChangeOutcomes.NotAttributable ? $"{text} {effect.Reason}" : text;
    }

    /// <summary>
    /// The value of a loss in a stored list. A list leaves out a loss without
    /// hours. Lists predating the finished count need another row to show that cards finished.
    /// </summary>
    internal static double? MinutesPerCard(ImprovementLossList list, string lossKey)
    {
        if (list.Losses.FirstOrDefault(loss => loss.Key == lossKey) is { } row) return row.MinutesPerCard;
        var finished = list.FinishedCards is { } count ? count > 0 : list.Losses.Any(loss => loss.MinutesPerCard is not null);
        return finished ? 0 : null;
    }

    internal static string Number(double? value)
        => value is { } number ? number.ToString("0.##", CultureInfo.InvariantCulture) : "no value";

    private static (string Outcome, string Reason) Decide(string lossKey, int lists, IReadOnlyList<double?> weeks,
        double? before, double? after, IReadOnlyList<string> overlapping)
    {
        if (overlapping.Count > 0)
            return (StudioChangeOutcomes.NotAttributable, overlapping.Count == 1
                ? $"Another card for the same loss went live in the measured weeks: {overlapping[0]}."
                : $"Other cards for the same loss went live in the measured weeks: {string.Join(", ", overlapping)}.");
        var variation = ChangeEffectCalculator.Variation(weeks);
        if (lists < 2 || variation is null)
            return (StudioChangeOutcomes.NotAttributable, "Too few weeks before the deploy.");
        if (before is null)
            return (StudioChangeOutcomes.NotAttributable, "The week before the deploy has no value.");
        if (after is null)
            return (StudioChangeOutcomes.NotAttributable, "No card finished in the week after the deploy.");

        var figure = new TeamFigureDefinition(lossKey, lossKey, ImprovementLossBuilder.Label(lossKey), "minutes", LowerIsBetter: true);
        var spread = Number(variation);
        return ChangeEffectCalculator.Movement(figure, before, after, variation) switch
        {
            StudioEffectMovements.Better => (StudioChangeOutcomes.Better,
                $"The value fell by more than its week-to-week variation of {spread} minutes before the deploy."),
            StudioEffectMovements.Worse => (StudioChangeOutcomes.Worse,
                $"The value rose by more than its week-to-week variation of {spread} minutes before the deploy."),
            _ => (StudioChangeOutcomes.NoVisibleEffect,
                $"The value did not move by more than its week-to-week variation of {spread} minutes before the deploy."),
        };
    }
}
