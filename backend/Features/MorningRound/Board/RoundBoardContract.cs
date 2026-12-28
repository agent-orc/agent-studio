using System.Text.Json.Serialization;

namespace AgentStudio.MorningRound;

/// <summary>Whether a value or its change is good for the project, not whether the number grew.</summary>
public static class RoundJudgements
{
    public const string Good = "good";
    public const string Watch = "watch";
    public const string Worse = "worse";
    public const string Same = "same";
}

public static class RoundWidgetStates
{
    public const string Ready = "ready";
    public const string NotMeasured = "not-measured";
}

/// <summary>The tones of <see cref="RoundPartsChart"/>.</summary>
public static class RoundTones
{
    public const string Good = "good";
    public const string Data = "data";
    public const string Watch = "watch";
    public const string Quiet = "quiet";
}

public sealed record RoundPoint(string Label, double Value)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Highlighted { get; init; }
}

public sealed record RoundMeterRow(string Label, double Value, double Mark);
public sealed record RoundRunsRow(string Label, IReadOnlyList<bool> Runs);
public sealed record RoundPart(string Label, double Value, string Tone);
public sealed record RoundDeadline(DateTime AtUtc, string Label, string Words);
public sealed record RoundListRow(string Label, string Words, string Tone);

/// <summary>The data of a small chart. The page draws it; <c>form</c> says how.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "form")]
[JsonDerivedType(typeof(RoundColumnsChart), "columns")]
[JsonDerivedType(typeof(RoundLineChart), "line")]
[JsonDerivedType(typeof(RoundBarsChart), "bars")]
[JsonDerivedType(typeof(RoundMeterChart), "meter")]
[JsonDerivedType(typeof(RoundGridChart), "grid")]
[JsonDerivedType(typeof(RoundRunsChart), "runs")]
[JsonDerivedType(typeof(RoundPartsChart), "parts")]
[JsonDerivedType(typeof(RoundDeadlinesChart), "deadlines")]
[JsonDerivedType(typeof(RoundListChart), "list")]
public abstract record RoundChart;

public sealed record RoundColumnsChart(string Unit, IReadOnlyList<RoundPoint> Points) : RoundChart
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundPoint? Goal { get; init; }
    /// <summary>The words for the highlighted and for the other columns.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Groups { get; init; }
}

public sealed record RoundLineChart(string Unit, double Min, double Max, IReadOnlyList<RoundPoint> Points) : RoundChart
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RoundPoint>? Expected { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<double>? Before { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundPoint? Goal { get; init; }
}

public sealed record RoundBarsChart(string Unit, IReadOnlyList<RoundPoint> Rows) : RoundChart;

/// <summary>Shares in percent.</summary>
public sealed record RoundMeterChart(double Limit, string MarkLabel, IReadOnlyList<RoundMeterRow> Rows) : RoundChart;

public sealed record RoundGridChart(int All, int Open, string GoodLabel, string OpenLabel) : RoundChart;

/// <summary>The oldest run first; true is green.</summary>
public sealed record RoundRunsChart(IReadOnlyList<RoundRunsRow> Rows) : RoundChart;

public sealed record RoundPartsChart(IReadOnlyList<RoundPart> Parts) : RoundChart;

public sealed record RoundDeadlinesChart(DateTime FromUtc, DateTime ToUtc, IReadOnlyList<RoundDeadline> Points) : RoundChart
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? After { get; init; }
}

public sealed record RoundListChart(IReadOnlyList<RoundListRow> Rows) : RoundChart;

public sealed record RoundHeadline(string Value, string Words, string Compare, string Judgement);

/// <summary>Where a widget's facts stand in Studio; <paramref name="Route"/> is an address of the Studio page.</summary>
public sealed record RoundWidgetSource(string Label, string Route);

public sealed record RoundWidget(string Id, string Name, string Sentence, RoundWidgetSource Source,
    RoundHeadline Headline, RoundChart? Chart, DateTime AsOfUtc, string State)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Caption { get; init; }
    /// <summary>Why the widget is not measured, in plain words.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
}

public sealed record RoundComparisonRow(string Label, IReadOnlyList<string> Values, string Judgement);

/// <summary>Three columns, the newest first; every row has one value per column.</summary>
public sealed record RoundComparison(IReadOnlyList<string> Columns, IReadOnlyList<RoundComparisonRow> Rows);

/// <summary>One role: three key figures, a comparison and every widget; <c>overview</c> and <c>report</c> name the chosen ones.</summary>
public sealed record RoundBoardMember(string RoleId, string? InstanceId, IReadOnlyList<RoundHeadline> Key,
    RoundComparison Comparison, IReadOnlyList<RoundWidget> Widgets, string Overview, IReadOnlyList<string> Report);

/// <summary>The answer of <c>GET /api/projects/{projectName}/morning-round/board</c>.</summary>
public sealed record RoundBoardResponse(DateOnly Date, IReadOnlyList<RoundBoardMember> Members);

/// <summary>The body of the choice route, and its answer.</summary>
public sealed record RoundWidgetChoice(string? Overview, IReadOnlyList<string>? Report);
