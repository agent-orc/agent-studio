using AgentStudio.DecisionRecords;

namespace AgentStudio.TeamMembers;

/// <summary>
/// An affected run and when it started. For instructions it tells whether the run used the new
/// version; the after-window counts only those runs and the before-window only the others.
/// </summary>
internal sealed record EffectRun(string Run, DateTime AtUtc, bool? UsedAfterVersion = null);

/// <summary>Another watched change, platform deploy or model first used, with whether it shares the area.</summary>
internal sealed record EffectEvent(string Kind, DateTime AtUtc, string Label, string? DecisionId, bool SameArea);

/// <summary>
/// Everything one evaluation needs. <see cref="Measure"/> returns the figures of a period;
/// <c>after</c> is true for the after-window, so instruction figures count only runs that used
/// the new version there and only runs that did not before.
/// </summary>
internal sealed record EffectInput(string DecisionId, DateTime ChangedAtUtc, StudioEffectArea Area,
    IReadOnlyList<TeamFigureDefinition> Definitions, IReadOnlyList<EffectRun> Runs, IReadOnlyList<EffectEvent> Events,
    Func<DateTime, DateTime, bool, IReadOnlyList<TeamFigureValue>> Measure);

/// <summary>
/// Owner decision E56 (AGT-4978): the after-window starts at the change and closes when both 14
/// days and 20 affected runs are reached. The before-window has the same length and ends at the
/// change. Another watched change in the same area inside the windows makes the outcome "not
/// attributable" before any figure is looked at. Otherwise a figure counts as moved when it moved
/// by more than the largest week-to-week difference it showed in the before-window.
/// </summary>
internal static class ChangeEffectCalculator
{
    internal static readonly TimeSpan MinimumWindow = TimeSpan.FromDays(14);
    internal const int MinimumRuns = 20;
    internal static readonly TimeSpan StillMeasuringAfter = TimeSpan.FromDays(60);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    internal static StudioChangeEffect Evaluate(EffectInput input, DateTime now)
    {
        var at = input.ChangedAtUtc;
        var afterRuns = input.Runs.Where(run => run.UsedAfterVersion != false && run.AtUtc >= at && run.AtUtc <= now)
            .OrderBy(run => run.AtUtc).ToArray();
        var daysReached = at + MinimumWindow;
        DateTime? closesAt = afterRuns.Length >= MinimumRuns
            ? Max(daysReached, afterRuns[MinimumRuns - 1].AtUtc.AddTicks(1)) : null;
        var closed = closesAt is { } end && end <= now;
        var afterEnd = closed ? closesAt!.Value : Max(now, at);
        var length = Max(afterEnd - at, MinimumWindow);
        var beforeStart = at - length;

        var events = input.Events.Where(item => item.AtUtc >= beforeStart && item.AtUtc < afterEnd
                && item.DecisionId != input.DecisionId)
            .OrderBy(item => item.AtUtc).ToArray();
        var overlapping = events.Where(item => item.Kind == "change" && item.SameArea).ToArray();

        var figures = Figures(input, beforeStart, at, afterEnd, length);
        var state = closed ? StudioChangeEffectStates.Closed
            : now - at > StillMeasuringAfter ? StudioChangeEffectStates.StillMeasuring : StudioChangeEffectStates.Measuring;
        var (outcome, reason) = overlapping.Length > 0
            ? (StudioChangeOutcomes.NotAttributable,
                $"{Count(overlapping.Length, "other watched change")} in the same area fell inside the window.")
            : closed ? Outcome(figures)
            : (null, Waiting(afterRuns.Length, daysReached, now));
        var runsBefore = input.Runs.Count(run => run.UsedAfterVersion != true && run.AtUtc >= beforeStart && run.AtUtc < at);
        return new(input.DecisionId, at, input.Area,
            new(beforeStart, at, runsBefore),
            new(at, afterEnd, afterRuns.Count(run => run.AtUtc < afterEnd)),
            state, outcome, reason, figures,
            events.Select(item => new StudioEffectOverlap(item.Kind, item.AtUtc, item.Label, item.DecisionId, item.SameArea)).ToArray(),
            now);
    }

    private static IReadOnlyList<StudioEffectFigure> Figures(EffectInput input, DateTime beforeStart, DateTime at,
        DateTime afterEnd, TimeSpan length)
    {
        var before = input.Measure(beforeStart, at, false);
        var after = input.Measure(at, afterEnd, true);
        var weeks = Math.Max(1, (int)(length.Ticks / Week.Ticks));
        var weekly = Enumerable.Range(0, weeks).Reverse()
            .Select(index => input.Measure(at - Week * (index + 1), at - Week * index, false)).ToArray();
        return input.Definitions.Select(definition =>
        {
            var old = before.FirstOrDefault(value => value.Figure == definition.Id);
            var current = after.FirstOrDefault(value => value.Figure == definition.Id);
            var series = weekly.Select(week => week.FirstOrDefault(value => value.Figure == definition.Id)?.Value).ToArray();
            var variation = Variation(series);
            return new StudioEffectFigure(definition.Id, $"{definition.Code} {definition.Label}", definition.Unit,
                definition.LowerIsBetter,
                old?.Value, old?.Basis ?? 0, current?.Value, current?.Basis ?? 0, series, variation,
                Movement(definition, old?.Value, current?.Value, variation));
        }).ToArray();
    }

    /// <summary>The largest change between two consecutive weeks that both have a value; null below two values.</summary>
    internal static double? Variation(IReadOnlyList<double?> weeks)
    {
        var values = weeks.OfType<double>().ToArray();
        if (values.Length < 2) return null;
        return Math.Round(values.Zip(values.Skip(1), (first, second) => Math.Abs(second - first)).Max(), 4);
    }

    internal static string Movement(TeamFigureDefinition definition, double? before, double? after, double? variation)
    {
        if (before is not { } old || after is not { } current || variation is not { } spread) return StudioEffectMovements.Unknown;
        // A figure that never moved week to week still needs more than rounding noise to count.
        var threshold = Math.Max(spread, Math.Max(Math.Abs(old), 1e-9) * 0.005);
        if (Math.Abs(current - old) <= threshold) return StudioEffectMovements.WithinVariation;
        return current < old == definition.LowerIsBetter ? StudioEffectMovements.Better : StudioEffectMovements.Worse;
    }

    private static (string Outcome, string Reason) Outcome(IReadOnlyList<StudioEffectFigure> figures)
    {
        var better = figures.Where(figure => figure.Movement == StudioEffectMovements.Better).ToArray();
        var worse = figures.Where(figure => figure.Movement == StudioEffectMovements.Worse).ToArray();
        if (better.Length > 0 && worse.Length == 0)
            return (StudioChangeOutcomes.Better, $"Better beyond its weekly variation: {Names(better)}. No figure got worse by that much.");
        if (worse.Length > 0 && better.Length == 0)
            return (StudioChangeOutcomes.Worse, $"Worse beyond its weekly variation: {Names(worse)}. No figure got better by that much.");
        if (better.Length > 0)
            return (StudioChangeOutcomes.NoVisibleEffect,
                $"Figures moved both ways beyond their weekly variation: better {Names(better)}; worse {Names(worse)}.");
        return (StudioChangeOutcomes.NoVisibleEffect, "No figure moved by more than its week-to-week variation before the change.");
    }

    private static string Waiting(int runs, DateTime daysReached, DateTime now)
    {
        var missing = new List<string>();
        if (daysReached > now) missing.Add($"14 days on {daysReached:yyyy-MM-dd}");
        if (runs < MinimumRuns) missing.Add($"{MinimumRuns} affected runs ({runs} so far)");
        return "Measuring until " + string.Join(" and ", missing) + ".";
    }

    private static string Names(IEnumerable<StudioEffectFigure> figures) => string.Join(", ", figures.Select(figure => figure.Label));

    private static string Count(int count, string noun) => count == 1 ? $"One {noun}" : $"{count} {noun}s";

    private static DateTime Max(DateTime first, DateTime second) => first > second ? first : second;

    private static TimeSpan Max(TimeSpan first, TimeSpan second) => first > second ? first : second;
}
