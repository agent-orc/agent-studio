namespace AgentStudio.MorningRound;

/// <summary>What a role's board is computed from: the facts of now, and what was stored on earlier days.</summary>
internal sealed record RoundBoardInput(string ProjectId, RoundClock Clock, RoundBoardFacts Facts,
    RoundFigureDay? Yesterday, RoundFigureDay? LastWeek, IReadOnlyList<ExpiredQuota> ExpiredQuotas)
{
    /// <summary>A comparison row with its stored values of yesterday and last week.</summary>
    internal RoundComparisonRow Stored(string label, string key, double? today, Func<double, string> words, Func<double, double>? cost)
        => RoundRoleBoard.Row(label, [today, Value(Yesterday, key), Value(LastWeek, key)], words, cost);

    private static double? Value(RoundFigureDay? day, string key)
        => day is not null && day.Values.TryGetValue(key, out var value) ? value : null;
}

/// <summary>The computed part of a role: everything but the member and the choice.</summary>
internal sealed record RoundRoleBoard(IReadOnlyList<RoundHeadline> Key, RoundComparison Comparison, IReadOnlyList<RoundWidget> Widgets)
{
    private static readonly string[] Days = ["Today", "Yesterday", "Last week"];
    internal const string NotMeasuredWords = "Not measured";

    /// <summary>For a comparison row of which less is better.</summary>
    internal static double Less(double value) => value;
    /// <summary>For a comparison row of which more is better.</summary>
    internal static double More(double value) => -value;

    internal static RoundComparison ByDay(params RoundComparisonRow[] rows) => new(Days, rows);

    /// <summary>
    /// A row with the newest value first. <paramref name="cost"/> turns a value into one of which less is better;
    /// without it no change of the row is good or bad. Values that read the same count as the same.
    /// </summary>
    internal static RoundComparisonRow Row(string label, double?[] values, Func<double, string> words, Func<double, double>? cost)
    {
        var written = values.Select(value => value is { } known ? words(known) : RoundWords.Missing).ToArray();
        var before = Array.FindIndex(values, 1, value => value is not null);
        var judgement = cost is null || values[0] is not { } now || before < 0 || written[0] == written[before]
            ? RoundJudgements.Same : Change(cost(now), cost(values[before]!.Value));
        return new(label, written, judgement);
    }

    /// <summary>The judgement of a change of a value of which less is better.</summary>
    internal static string Change(double now, double before)
        => now < before ? RoundJudgements.Good : now > before ? RoundJudgements.Worse : RoundJudgements.Same;

    /// <summary>A key figure, or the dash with the reason when its source has no facts.</summary>
    internal static RoundHeadline Figure<T>(RoundReading<T> reading, string words, Func<T, RoundHeadline> figure) where T : class
        => reading.Facts is { } facts ? figure(facts) : NoFigure(words, reading.Problem);

    internal static RoundHeadline NoFigure(string words, string? reason)
        => new(RoundWords.Missing, words, reason ?? NotMeasuredWords, RoundJudgements.Same);

    /// <summary>A widget of the catalogue, filled by <paramref name="find"/> or not measured with its reason.</summary>
    internal static RoundWidget Widget<T>(RoundBoardInput input, string id, RoundReading<T> reading, Func<T, RoundFinding> find) where T : class
    {
        var finding = reading.Facts is { } facts ? find(facts) : RoundFinding.NotMeasured(reading.Problem ?? NotMeasuredWords);
        var definition = RoundWidgetCatalog.Widget(id);
        return new(id, definition.Name, definition.Sentence,
            new(definition.SourceLabel, definition.Route.Replace("{project}", Uri.EscapeDataString(input.ProjectId), StringComparison.Ordinal)),
            finding.Headline ?? new(RoundWords.Missing, NotMeasuredWords, "", RoundJudgements.Same), finding.Chart, reading.AtUtc,
            finding.Reason is null ? RoundWidgetStates.Ready : RoundWidgetStates.NotMeasured)
        {
            Caption = finding.Caption, Reason = finding.Reason,
        };
    }
}

/// <summary>The content of one widget; one with a reason has neither headline nor chart.</summary>
internal sealed record RoundFinding(RoundHeadline? Headline, RoundChart? Chart, string? Caption = null, string? Reason = null)
{
    internal static RoundFinding NotMeasured(string reason) => new(null, null, Reason: reason);
}
