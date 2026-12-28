namespace AgentStudio.MorningRound;

/// <summary>Review lead: what waits for a review and where the time of a review goes.</summary>
internal static class ReviewLeadBoard
{
    private const int ShownCards = 12;
    private const string NoChecks = "No review was finished in the last seven days.";

    internal static RoundRoleBoard Build(RoundBoardInput input)
    {
        var (queue, checks, waits, clock) = (input.Facts.Queue, input.Facts.Checks, input.Facts.ReviewWaits, input.Clock);
        var days = new[] { clock.Today, clock.Today.AddDays(-1), clock.Today.AddDays(-7) };
        double?[] Checks(Func<IReadOnlyList<ReviewCheck>, double?> value) => [.. days.Select(day => checks.Facts is { } facts
            ? value([.. facts.Checks.Where(check => clock.Day(check.FinishedAtUtc) == day)]) : null)];
        return new(
        [
            RoundRoleBoard.Figure(waits, "median wait for a review", MedianWait),
            RoundRoleBoard.Figure(queue, "cards wait now", facts => Waiting(facts, clock)),
            RoundRoleBoard.Figure(queue, "longest wait now", facts => LongestWait(facts, clock)),
        ],
        RoundRoleBoard.ByDay(
            RoundRoleBoard.Row("Cards in review at 07:00", [.. days.Select(day => Morning(queue.Facts, day))], RoundWords.Number, RoundRoleBoard.Less),
            RoundRoleBoard.Row("Reviews finished", Checks(day => day.Count), RoundWords.Number, RoundRoleBoard.More),
            RoundRoleBoard.Row("Minutes per check", Checks(day => day.Count == 0 ? null : day.Average(check => check.Checking.TotalMinutes)),
                RoundWords.Number, RoundRoleBoard.Less)),
        [
            RoundRoleBoard.Widget(input, "review-queue", queue, facts => ReviewQueue(facts, clock)),
            RoundRoleBoard.Widget(input, "time-per-card", checks, facts => TimePerCard(facts, waits, clock)),
            RoundRoleBoard.Widget(input, "queue-trend", queue, QueueTrend),
        ]);
    }

    /// <summary>The figure of the round page, <c>reviewFigure</c>.</summary>
    internal static RoundHeadline MedianWait(ReviewWaitFacts facts) => facts.Median is { } median
        ? new(RoundWords.AmountOfTime(median), "median wait for a review", $"median of {RoundWords.Counted(facts.Cards, "card", "cards")}, 7 days", RoundJudgements.Same)
        : new("None", "median wait for a review", "no card waited in 7 days", RoundJudgements.Good);

    private static double? Morning(QueueFacts? facts, DateOnly day)
        => facts is not null && facts.Mornings.Any(morning => morning.Day == day) ? facts.Mornings.First(morning => morning.Day == day).Cards : null;

    private static TimeSpan? Longest(QueueFacts facts, RoundClock clock)
        => facts.Waiting.Count == 0 ? null : clock.NowUtc - facts.Waiting.Min(card => card.SinceUtc);

    private static RoundHeadline Waiting(QueueFacts facts, RoundClock clock)
    {
        var (count, owner) = (facts.Waiting.Count, facts.Waiting.Count(card => card.NeedsOwner));
        return new(RoundWords.Number(count), count == 1 ? "card waits now" : "cards wait now",
            count == 0 ? "nothing waits" : owner == 0 ? "none needs the Owner" : $"{RoundWords.Counted(owner, "needs", "need")} the Owner",
            count == 0 ? RoundJudgements.Good : Longest(facts, clock) > TimeSpan.FromDays(1) ? RoundJudgements.Watch : RoundJudgements.Same);
    }

    private static RoundHeadline LongestWait(QueueFacts facts, RoundClock clock) => Longest(facts, clock) is { } longest
        ? new(RoundWords.AmountOfTime(longest), "longest wait now", facts.Waiting.MinBy(card => card.SinceUtc)!.Key,
            longest > TimeSpan.FromDays(1) ? RoundJudgements.Watch : RoundJudgements.Same)
        : new("None", "longest wait now", "nothing waits", RoundJudgements.Good);

    private static RoundFinding ReviewQueue(QueueFacts facts, RoundClock clock) => new(Waiting(facts, clock), new RoundColumnsChart("h",
        [.. facts.Waiting.OrderBy(card => card.SinceUtc).ThenBy(card => card.Key, StringComparer.Ordinal).Take(ShownCards).Select(card =>
            new RoundPoint(card.Key, RoundWords.OneDecimal(Math.Max(0, (clock.NowUtc - card.SinceUtc).TotalHours))) { Highlighted = card.NeedsOwner ? true : null })])
        {
            Groups = ["Needs the Owner", "Waits for a reviewer"],
        }, facts.Waiting.Count > ShownCards ? $"The {ShownCards} longest waits of {facts.Waiting.Count}." : null);

    private static RoundFinding TimePerCard(CheckFacts facts, RoundReading<ReviewWaitFacts> waits, RoundClock clock)
    {
        if (waits.Facts is not { } waited) return RoundFinding.NotMeasured(waits.Problem ?? RoundRoleBoard.NotMeasuredWords);
        var cards = facts.Checks.Where(check => check.FinishedAtUtc > clock.NowUtc.AddDays(-7) && waited.ByCard.ContainsKey(check.CardKey))
            .GroupBy(check => check.CardKey, StringComparer.OrdinalIgnoreCase).ToArray();
        if (cards.Length == 0) return RoundFinding.NotMeasured(NoChecks);
        var pause = cards.Average(card => waited.ByCard[card.Key].TotalMinutes);
        var checking = cards.Average(card => card.Sum(check => check.Checking.TotalMinutes));
        var written = cards.Select(card => card.Where(check => check.Writing is not null).Sum(check => check.Writing!.Value.TotalMinutes))
            .Where((_, index) => cards[index].Any(check => check.Writing is not null)).ToArray();
        var rows = new List<RoundPoint> { new("Pause", RoundWords.OneDecimal(pause)), new("Checking", RoundWords.OneDecimal(checking)) };
        if (written.Length > 0) rows.Add(new("Writing the result", RoundWords.OneDecimal(written.Average())));
        var largest = rows.MaxBy(row => row.Value)!;
        return new(new($"{RoundWords.Number(rows.Sum(row => row.Value))} min", "per card", $"most of it: {largest.Label.ToLowerInvariant()}",
                largest.Label == "Pause" ? RoundJudgements.Watch : RoundJudgements.Same),
            new RoundBarsChart("min", rows), $"Average of {RoundWords.Counted(cards.Length, "card", "cards")} finished in seven days."
                + (written.Length == cards.Length ? "" : written.Length == 0 ? " The time to write the result is not stored."
                    : $" The time to write the result is stored for {written.Length}."));
    }

    private static RoundFinding QueueTrend(QueueFacts facts)
    {
        var (last, first) = (facts.Mornings[^1], facts.Mornings[0]);
        var change = last.Cards - first.Cards;
        return new(new(RoundWords.Number(last.Cards), last.Cards == 1 ? "card in review at 07:00" : "cards in review at 07:00",
                change == 0 ? "as many as a week ago" : $"{Math.Abs(change)} {(change > 0 ? "more" : "fewer")} than a week ago",
                RoundRoleBoard.Change(last.Cards, first.Cards)),
            new RoundLineChart("cards", 0, Math.Max(1, facts.Mornings.Max(morning => morning.Cards)),
                [.. facts.Mornings.Select(morning => new RoundPoint(RoundWords.DayMonth(morning.Day), morning.Cards))]),
            "Counted at 07:00, with the cards a reviewer was checking then.");
    }
}
