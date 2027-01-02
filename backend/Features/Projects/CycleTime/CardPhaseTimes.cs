namespace AgentStudio.Projects;

/// <summary>The four kinds of time a card spends between its first Ready and its acceptance.</summary>
public static class CardPhases
{
    public const string Building = "building";
    public const string Review = "review";
    public const string Waiting = "waiting";
    /// <summary>The card waits for a person: a decision, an acceptance, or a release out of Backlog.</summary>
    public const string WaitsForYou = "waits-for-you";

    public static readonly IReadOnlyList<string> All = [Building, Review, Waiting, WaitsForYou];
}

public sealed record CardPhaseSpan(string Phase, DateTime From, DateTime To);

public sealed record CardPhaseTotal(string Phase, double Seconds);

/// <summary>
/// Where the time of one card went (AGT-5866). <see cref="Spans"/> cover
/// <see cref="From"/> to <see cref="To"/> without gaps and overlaps, so the
/// four <see cref="Totals"/> add up to <see cref="Seconds"/>.
/// </summary>
public sealed record CardPhaseTimes(
    DateTime From,
    DateTime To,
    /// <summary>True while the card is not accepted; <see cref="To"/> is then the time of the read.</summary>
    bool Open,
    double Seconds,
    IReadOnlyList<CardPhaseTotal> Totals,
    IReadOnlyList<CardPhaseSpan> Spans);

/// <summary>A recorded run or review; a null <see cref="To"/> has no recorded end.</summary>
public sealed record CardActivity(DateTime From, DateTime? To);

/// <summary>
/// Pure division of a card's life into <see cref="CardPhases"/>. A running
/// coding run is Building and a running review is Review in every lane; the
/// rest of a stay takes the meaning of its lane. Building wins over Review
/// where both are recorded for the same moment.
/// </summary>
public static class CardPhaseTimesBuilder
{
    /// <param name="end">The acceptance, or null while the card is open.</param>
    /// <returns>Null when the card was never in Ready.</returns>
    public static CardPhaseTimes? Build(
        IReadOnlyList<TimelineEvent> events,
        IReadOnlyList<CardActivity> runs,
        IReadOnlyList<CardActivity> reviews,
        DateTime createdAt,
        DateTime? end,
        DateTime nowUtc)
    {
        var ledger = events.Where(e => e.Ts != default).Select(e => e with { Ts = Utc(e.Ts) }).OrderBy(e => e.Ts).ToList();
        var changes = ledger.Where(e => e.Kind == TimelineEventKinds.LaneChanged).ToList();
        var created = ledger.FirstOrDefault(e => e.Kind == TimelineEventKinds.PromptCreated);
        var firstLane = Detail(created, "targetState") ?? Detail(changes.FirstOrDefault(), "from");
        var birth = created?.Ts ?? (createdAt == default ? null : Utc(createdAt));
        var from = firstLane == TaskStates.Ready && birth is not null
            ? birth
            : changes.FirstOrDefault(e => Detail(e, "to") == TaskStates.Ready)?.Ts;
        if (from is not { } start) return null;
        var stop = end is { } accepted ? Utc(accepted) : Utc(nowUtc);
        if (stop < start) return null;

        var stays = Stays(changes, firstLane, start, stop);
        var building = Clip(runs, stays, start, stop, lane => lane == TaskStates.Progress);
        var reviewing = Clip(reviews, stays, start, stop, lane => lane == TaskStates.AutoReview);
        var cuts = stays.SelectMany(stay => new[] { stay.From, stay.To })
            .Concat(building.Concat(reviewing).SelectMany(span => new[] { span.From, span.To }))
            .Append(start).Append(stop).Where(at => at >= start && at <= stop).Distinct().Order().ToList();

        var spans = new List<CardPhaseSpan>();
        for (var i = 0; i + 1 < cuts.Count; i++)
        {
            var at = cuts[i];
            var phase = Covers(building, at) ? CardPhases.Building
                : Covers(reviewing, at) ? CardPhases.Review
                : LanePhase(stays.First(stay => stay.From <= at && at < stay.To), building.Count > 0, reviewing.Count > 0);
            if (spans.Count > 0 && spans[^1].Phase == phase) spans[^1] = spans[^1] with { To = cuts[i + 1] };
            else spans.Add(new CardPhaseSpan(phase, at, cuts[i + 1]));
        }
        var totals = CardPhases.All.Select(phase => new CardPhaseTotal(phase,
            TimeSpan.FromTicks(spans.Where(span => span.Phase == phase).Sum(span => (span.To - span.From).Ticks)).TotalSeconds)).ToList();
        return new CardPhaseTimes(start, stop, end is null, (stop - start).TotalSeconds, totals, spans);
    }

    /// <summary>
    /// Review attempts of the ledger. An attempt ends with its recorded end, when
    /// it was replaced, or with its last finished step; otherwise it has no end.
    /// Steps without an attempt (the local pipeline) count with their own duration.
    /// </summary>
    public static IReadOnlyList<CardActivity> Reviews(
        IReadOnlyList<TimelineEvent> events, IReadOnlyDictionary<string, DateTime?> recordedEnds)
    {
        var reviews = new List<CardActivity>();
        var attempts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in events.Where(e => e.Kind == TimelineEventKinds.ReviewAttemptClaimed))
        {
            if ((Detail(claim, "attemptId") ?? claim.RunId) is not { } id) continue;
            attempts.Add(id);
            DateTime? ended;
            if (recordedEnds.TryGetValue(id, out var recorded)) ended = recorded;
            else
                ended = events.Where(e => e.Ts >= claim.Ts && (Detail(e, "attemptId") == id || e.RunId == id)
                        && e.Kind is TimelineEventKinds.PostStepFinished or TimelineEventKinds.ReviewAttemptSuperseded)
                    .Select(e => (DateTime?)e.Ts).Max();
            reviews.Add(new CardActivity(claim.Ts, ended));
        }
        foreach (var step in events.Where(e => e.Kind == TimelineEventKinds.PostStepFinished))
        {
            if ((Detail(step, "attemptId") ?? step.RunId) is { } id && attempts.Contains(id)) continue;
            if (double.TryParse(Detail(step, "durationMs"), System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0)
                reviews.Add(new CardActivity(step.Ts.AddMilliseconds(-ms), step.Ts));
        }
        return reviews;
    }

    private sealed record Stay(string? Lane, DateTime From, DateTime To);

    private static List<Stay> Stays(IReadOnlyList<TimelineEvent> changes, string? firstLane, DateTime start, DateTime stop)
    {
        var stays = new List<Stay>();
        var lane = firstLane;
        var cursor = start;
        foreach (var change in changes)
        {
            if (change.Ts >= stop) break;
            if (change.Ts > cursor) { stays.Add(new Stay(lane, cursor, change.Ts)); cursor = change.Ts; }
            lane = Detail(change, "to") ?? lane;
        }
        if (cursor < stop) stays.Add(new Stay(lane, cursor, stop));
        return stays;
    }

    /// <summary>
    /// Activities inside the span. One without an end is over when the next one
    /// starts or when the card leaves the lane the work belongs to.
    /// </summary>
    private static List<(DateTime From, DateTime To)> Clip(IReadOnlyList<CardActivity> activities,
        IReadOnlyList<Stay> stays, DateTime start, DateTime stop, Func<string?, bool> worksIn)
    {
        var ordered = activities.Select(item => (From: Utc(item.From), To: item.To is { } to ? Utc(to) : (DateTime?)null))
            .OrderBy(item => item.From).ToList();
        var result = new List<(DateTime, DateTime)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var (from, to) = ordered[i];
            if (to is null)
            {
                var stay = stays.FirstOrDefault(candidate => candidate.To > from && worksIn(candidate.Lane));
                to = stay?.To ?? from;
                if (i + 1 < ordered.Count && ordered[i + 1].From < to) to = ordered[i + 1].From;
            }
            var left = from < start ? start : from;
            var right = to.Value > stop ? stop : to.Value;
            if (right > left) result.Add((left, right));
        }
        return result;
    }

    private static bool Covers(IReadOnlyList<(DateTime From, DateTime To)> spans, DateTime at)
        => spans.Any(span => span.From <= at && at < span.To);

    private static string LanePhase(Stay stay, bool runsRecorded, bool reviewsRecorded) => stay.Lane switch
    {
        // Without any recorded run the lane is the only evidence of the work.
        TaskStates.Progress => runsRecorded ? CardPhases.Waiting : CardPhases.Building,
        TaskStates.AutoReview => reviewsRecorded ? CardPhases.Waiting : CardPhases.Review,
        TaskStates.HumanReview or TaskStates.Escalated or TaskStates.Backlog or TaskStates.Preparation => CardPhases.WaitsForYou,
        _ => CardPhases.Waiting,
    };

    private static string? Detail(TimelineEvent? e, string key)
        => e?.Details is not null && e.Details.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Unspecified
        ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
}
