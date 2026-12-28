using System.Text.Json.Serialization;

namespace AgentStudio.Operator;

internal sealed record BriefNumber(string Id, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Value,
    string Unit, double? Target, string Better, string State, string? Means, string? How, IReadOnlyList<double?>? Series);

internal sealed record BriefStage(string Id, string State, IReadOnlyList<BriefNumber> Numbers);

internal sealed record BriefSuccess(string Stage, string Id, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Value,
    string Unit, string Better, double Target, string Verdict);

/// <summary>
/// <see cref="Unread"/> names the stages whose data could not be read; absent when all could.
/// <see cref="CanSetMeasure"/> is true when the person may choose the measure of success, else absent.
/// </summary>
internal sealed record ProjectBrief(string Id, string Name, string Workspace,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] BriefSuccess? Success,
    IReadOnlyList<BriefStage> Stages, IReadOnlyList<string>? Unread, bool? CanSetMeasure = null);

internal sealed record BriefTotal(string Stage, string? Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? Value, string? Unit);

internal sealed record BriefWorkspace(string Id, string Name);

/// <summary><see cref="Shortened"/> says what was left out to keep the answer small; absent when nothing was.</summary>
internal sealed record ProjectBriefResponse(DateTimeOffset? MeasuredAt, IReadOnlyList<BriefWorkspace> Workspaces,
    IReadOnlyList<BriefTotal> Totals, IReadOnlyList<ProjectBrief> Projects, string? Shortened = null);
