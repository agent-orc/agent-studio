namespace AgentStudio.MorningRound;

/// <summary>Cost controller: how the week quota of the most used subscription goes.</summary>
internal static class CostControllerBoard
{
    private const double Limit = 100;
    /// <summary>The warning step of the usage page.</summary>
    private const double Warning = 80;
    private const int ShownWeeks = 7;
    private const string TooEarly = "The week is too young to calculate it.";
    private const string NoReset = "No reset of the week quota is stored yet.";

    internal static RoundRoleBoard Build(RoundBoardInput input)
    {
        var (quota, clock) = (input.Facts.Quota, input.Clock);
        var top = quota.Facts?.Subscriptions[0];
        var expired = top is null ? [] : input.ExpiredQuotas
            .Where(week => week.Subscription == top.Id && week.ResetUtc > clock.NowUtc.AddDays(-7 * ShownWeeks))
            .OrderBy(week => week.ResetUtc).TakeLast(ShownWeeks).ToArray();
        double? On(int days) => top is null ? null : LastOf(top, clock.Today.AddDays(days), clock)?.Used;
        return new(
        [
            RoundRoleBoard.Figure(quota, "of the week quota used", facts => WeekQuotaUsed(facts, clock)),
            RoundRoleBoard.Figure(quota, "expected at the reset", _ => top!.Expected is { } expected
                ? new(RoundWords.Percent(expected), "expected at the reset", $"limit {RoundWords.Percent(Limit)}",
                    expected > Limit ? RoundJudgements.Worse : RoundJudgements.Good)
                : RoundRoleBoard.NoFigure("expected at the reset", TooEarly)),
            RoundRoleBoard.Figure(quota, "expired at the last reset", _ => expired.Length == 0
                ? RoundRoleBoard.NoFigure("expired at the last reset", NoReset) : ExpiredHeadline(expired)),
        ],
        RoundRoleBoard.ByDay(
            RoundRoleBoard.Row("Week quota used", [top?.Used, On(-1), On(-7)], RoundWords.Percent, null),
            RoundRoleBoard.Row("Used that day", [UsedOn(top, clock.Today, clock), UsedOn(top, clock.Today.AddDays(-1), clock),
                UsedOn(top, clock.Today.AddDays(-7), clock)], RoundWords.Percent, null),
            // Both sides cost: over the limit the work stops, and what is left over expires.
            input.Stored("Expected at the reset", RoundFigureKeys.QuotaExpected, top?.Expected, RoundWords.Percent, value => Math.Abs(Limit - value))),
        [
            RoundRoleBoard.Widget(input, "week-quota", quota, facts => WeekQuota(facts, clock)),
            RoundRoleBoard.Widget(input, "quota-split", input.Facts.QuotaSplit, QuotaSplit),
            RoundRoleBoard.Widget(input, "unused-quota", quota, _ => expired.Length == 0 ? RoundFinding.NotMeasured(NoReset)
                : new(ExpiredHeadline(expired), new RoundColumnsChart("%", [.. expired.Select((week, index) =>
                    new RoundPoint(RoundWords.DayMonth(clock.Day(week.ResetUtc)), RoundWords.OneDecimal(week.UnusedPercent))
                        { Highlighted = index == expired.Length - 1 ? true : null })]),
                    $"{top!.Name}, by the last reading before each reset.")),
        ]);
    }

    /// <summary>The figure of the round page, <c>quotaFigure</c>.</summary>
    internal static RoundHeadline WeekQuotaUsed(QuotaFacts facts, RoundClock clock)
    {
        var top = facts.Subscriptions[0];
        var when = top is { FetchedAtUtc: { } read, Outdated: true } ? $"as of {RoundWords.Moment(read, clock)}"
            : top.ResetUtc is { } reset ? $"resets {RoundWords.WeekdayTime(clock.Local(reset))}" : "";
        string[] note = [facts.Subscriptions.Count > 1 ? top.Name : "", when];
        return new(RoundWords.Percent(top.Used), "of the week quota used", string.Join(", ", note.Where(part => part.Length > 0)),
            RoundWords.Whole(top.Used) > Warning ? RoundJudgements.Watch : RoundJudgements.Same);
    }

    internal static void Collect(RoundBoardFacts facts, IDictionary<string, double> values)
    {
        if (facts.Quota.Facts?.Subscriptions[0].Expected is { } expected) values[RoundFigureKeys.QuotaExpected] = expected;
    }

    /// <summary>
    /// The share left at every reset the readings cover. A week counts only when it was read within its last day,
    /// because later use would be missing. A week ends at its reset or with the first reading of the next one.
    /// </summary>
    internal static IReadOnlyList<ExpiredQuota> Expired(WeekQuota quota, DateTime nowUtc)
    {
        var ended = new List<ExpiredQuota>();
        QuotaReading? last = null;
        foreach (var reading in quota.Readings.Where(reading => reading.ResetUtc is not null))
        {
            if (last is not null && reading.ResetUtc - last.ResetUtc > TimeSpan.FromDays(1))
                End(last, reading.AtUtc < last.ResetUtc ? reading.AtUtc : last.ResetUtc!.Value);
            last = reading;
        }
        if (last is not null && last.ResetUtc <= nowUtc) End(last, last.ResetUtc!.Value);
        return ended;

        void End(QuotaReading final, DateTime at)
        {
            if (at - final.AtUtc <= TimeSpan.FromDays(1)) ended.Add(new(quota.Id, at, Math.Max(0, Limit - final.Used)));
        }
    }

    private static RoundHeadline ExpiredHeadline(IReadOnlyList<ExpiredQuota> weeks) => new(RoundWords.Percent(weeks[^1].UnusedPercent),
        "expired at the last reset", weeks.Count == 1 ? "the only reset stored" : $"{RoundWords.Percent(weeks[^2].UnusedPercent)} the week before",
        weeks.Count == 1 ? RoundJudgements.Same : RoundRoleBoard.Change(RoundWords.Whole(weeks[^1].UnusedPercent), RoundWords.Whole(weeks[^2].UnusedPercent)));

    /// <summary>The last reading of a local day; null on a day without one.</summary>
    private static QuotaReading? LastOf(WeekQuota quota, DateOnly day, RoundClock clock)
    {
        var (from, to) = (clock.Utc(day), clock.Utc(day.AddDays(1)));
        return quota.Readings.LastOrDefault(reading => reading.AtUtc >= from && reading.AtUtc < to);
    }

    /// <summary>What the day added; null without a reading of the day before or across a reset.</summary>
    private static double? UsedOn(WeekQuota? quota, DateOnly day, RoundClock clock)
        => quota is not null && LastOf(quota, day, clock) is { } end && LastOf(quota, day.AddDays(-1), clock) is { } start
            && end.Used >= start.Used && !(end.ResetUtc - start.ResetUtc > TimeSpan.FromDays(1)) ? end.Used - start.Used : null;

    private static RoundFinding WeekQuota(QuotaFacts facts, RoundClock clock)
    {
        var top = facts.Subscriptions[0];
        if (top is not { StartUtc: { } start, ResetUtc: { } reset }) return RoundFinding.NotMeasured("The subscription does not report when its week ends.");
        // The current week alone: a reading before its start belongs to the week before.
        var week = top with { Readings = [.. top.Readings.Where(reading => reading.AtUtc >= start)] };
        var days = Days(clock.Day(start), clock.Today).Where(day => day == clock.Today || LastOf(week, day, clock) is not null).ToArray();
        var points = days.Select(day => new RoundPoint(RoundWords.Weekday(day),
            RoundWords.OneDecimal(day == clock.Today ? top.Used : LastOf(week, day, clock)!.Used))).ToArray();
        var earlier = top with { Readings = [.. top.Readings.Where(reading => reading.AtUtc >= start.AddDays(-7) && reading.AtUtc < start)] };
        var before = days.Select(day => LastOf(earlier, day.AddDays(-7), clock)?.Used).ToArray();
        var expected = top.Expected is { } atReset && reset > clock.NowUtc ? Expected(top.Used, atReset, reset, clock) : null;
        return new(WeekQuotaUsed(facts, clock), new RoundLineChart("%", 0, Math.Max(Limit, Math.Ceiling(expected?.Max(point => point.Value) ?? 0)), points)
        {
            Expected = expected,
            Before = before.All(value => value is not null) ? [.. before.Select(value => RoundWords.OneDecimal(value!.Value))] : null,
            Goal = new("Limit", Limit),
        }, facts.Subscriptions.Count > 1 ? $"{top.Name}, the most used of {facts.Subscriptions.Count} subscriptions." : null);
    }

    /// <summary>A straight line from now to the calculated use at the reset, one point per day.</summary>
    private static RoundPoint[] Expected(double used, double atReset, DateTime reset, RoundClock clock)
        => [new(RoundWords.Weekday(clock.Today), RoundWords.OneDecimal(used)), .. Days(clock.Today.AddDays(1), clock.Day(reset)).Select(day =>
        {
            var end = clock.Utc(day.AddDays(1));
            var share = ((end < reset ? end : reset) - clock.NowUtc) / (reset - clock.NowUtc);
            return new RoundPoint(RoundWords.Weekday(day), RoundWords.OneDecimal(used + (atReset - used) * share));
        })];

    private static IEnumerable<DateOnly> Days(DateOnly from, DateOnly to)
    {
        for (var day = from; day <= to; day = day.AddDays(1)) yield return day;
    }

    private static RoundFinding QuotaSplit(QuotaSplitFacts facts)
    {
        var all = facts.Checks + facts.Coding + facts.Reports + facts.Other;
        if (all == 0) return RoundFinding.NotMeasured("No tokens of this week are stored.");
        RoundPoint Part(string label, long tokens) => new(label, RoundWords.OneDecimal(facts.UsedPercent * tokens / all));
        var rows = new List<RoundPoint> { Part("Checks", facts.Checks), Part("Coding", facts.Coding), Part("Reports", facts.Reports) };
        if (facts.Other > 0) rows.Add(Part("Other", facts.Other));
        var largest = rows.MaxBy(row => row.Value)!;
        return new(new($"{RoundWords.Number(largest.Value)} points", $"for {largest.Label.ToLowerInvariant()}, calculated",
                $"of {RoundWords.Percent(facts.UsedPercent)} used", RoundJudgements.Same),
            new RoundBarsChart("points", rows), "Calculated: the used points are shared out by the tokens of the week.");
    }
}
