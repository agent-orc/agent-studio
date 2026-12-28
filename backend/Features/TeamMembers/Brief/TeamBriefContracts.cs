using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Goals;

namespace AgentStudio.TeamMembers;

internal static class TeamBriefTargets
{
    internal const string Card = "card";
    internal const string Document = "document";
    internal const string Goal = "goal";
}

internal static class TeamBriefGoalKinds
{
    internal const string Goal = "goal";
    internal const string Limit = "limit";
}

/// <summary>
/// The team's state (<see cref="TeamStandingPolicy"/>). <see cref="CanRenew"/> says whether this person may
/// renew the permission; it does not say that a renewal is due.
/// </summary>
internal sealed record TeamBriefTeam(string State, DateTime? Since, string? Reason, DateTime? PermissionEndsAt,
    string? Permission, bool CanRenew, int Members, int WorkingMembers);

/// <summary>
/// One goal, or one limit the goals keep to. A goal has steps; a limit has what is checked, its threshold
/// and the trend of its last report.
/// </summary>
internal sealed record TeamBriefGoal(string Project, string ProjectName, string Key, string Title, string Kind, string State)
{
    public int? Steps { get; init; }
    public int? StepsDone { get; init; }
    /// <summary>Title of the next open step.</summary>
    public string? Next { get; init; }
    /// <summary>The question or card in review the goal waits for.</summary>
    public string? WaitsFor { get; init; }
    public DateTime? Since { get; init; }
    public string? Check { get; init; }
    public string? Threshold { get; init; }
    public string? Trend { get; init; }
}

internal sealed record TeamBriefRun(DateTime At, string Text);

/// <summary>One member. <see cref="State"/> is <c>working</c> or a code of <see cref="TeamStopReasons"/>.</summary>
internal sealed record TeamBriefMember(string Id, string Name, string Role, string Department, string State)
{
    public TeamBriefRun? LastRun { get; init; }
    /// <summary>A time in the past means that the run waits for a free place.</summary>
    public DateTime? NextRunAt { get; init; }
}

internal sealed record TeamBriefTarget(string Kind, string Title, string Project, string Key);

/// <summary>One result. <see cref="Member"/> is the instance id of a member in the list.</summary>
internal sealed record TeamBriefResult(DateTime At, string Member, string Text)
{
    public TeamBriefTarget? Target { get; init; }
}

internal sealed record TeamBriefResponse(TeamBriefTeam Team, IReadOnlyList<TeamBriefGoal> Goals,
    IReadOnlyList<TeamBriefMember> Members, IReadOnlyList<TeamBriefResult> Activity);

internal sealed record TeamBriefStep(string Title, string Due, string State)
{
    public DateTime? ReachedAt { get; init; }
}

internal sealed record TeamBriefJournalEntry(DateTime At, string By, string Text);

/// <summary>A document of the goal; <see cref="Key"/> opens it in Read.</summary>
internal sealed record TeamBriefDocument(string Project, string Key, string Title);

/// <summary>One goal. <see cref="Responsible"/> is the member that answers for it, as the goal read names it.</summary>
internal sealed record TeamBriefGoalResponse(TeamBriefGoal Goal, GoalResponsible Responsible, string? Who, IReadOnlyList<TeamBriefStep> Steps,
    IReadOnlyList<TeamBriefJournalEntry> Journal, IReadOnlyList<TeamBriefDocument> Documents);

/// <summary>The member's allowance of the current week, in tokens.</summary>
internal sealed record TeamBriefBudget(long Used, long Allowance);

/// <summary>The chat that reaches the member: its handle, and the project whose chat it answers in.</summary>
internal sealed record TeamBriefChat(string Handle, string ProjectName);

internal sealed record TeamBriefMemberResponse(TeamBriefMember Member, string Purpose,
    IReadOnlyList<TeamBriefResult> Results, TeamBriefBudget Budget)
{
    /// <summary>Absent while the member cannot answer.</summary>
    public TeamBriefChat? Chat { get; init; }
}

internal sealed record TeamBriefErrorResponse(string Error, string Message);

internal static class TeamBriefWire
{
    internal const int MaxBytes = 39_000;

    /// <summary>The list shortens its texts together until it fits. It never drops a row.</summary>
    private static readonly (int Text, int Title)[] Limits =
        [(TeamBriefText.SentenceLimit, TeamBriefText.TitleLimit), (160, 100), (120, 80), (90, 60), (60, 45), (40, 30)];

    // The body is JSON for a script, never markup, so quotes and accents stay one character.
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static byte[] Write(TeamBriefResponse answer)
    {
        byte[] bytes = [];
        foreach (var (text, title) in Limits)
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(Shorten(answer, text, title), Json);
            if (bytes.Length <= MaxBytes) break;
        }
        return bytes;
    }

    private static TeamBriefResponse Shorten(TeamBriefResponse answer, int text, int title)
    {
        string Text(string value) => Operator.DecisionShortText.Cut(value, text);
        string Title(string value) => Operator.DecisionShortText.Cut(value, title);
        string? Optional(string? value) => value is null ? null : Title(value);
        return answer with
        {
            Team = answer.Team with { Since = Second(answer.Team.Since), PermissionEndsAt = Second(answer.Team.PermissionEndsAt) },
            Goals = answer.Goals.Select(goal => goal with
            {
                Title = Title(goal.Title), Next = Optional(goal.Next), WaitsFor = Optional(goal.WaitsFor),
                Check = Optional(goal.Check), Threshold = Optional(goal.Threshold), Since = Second(goal.Since),
            }).ToArray(),
            Members = answer.Members.Select(member => member with
            {
                LastRun = member.LastRun is { } run ? new(Second(run.At)!.Value, Text(run.Text)) : null,
                NextRunAt = Second(member.NextRunAt),
            }).ToArray(),
            Activity = answer.Activity.Select(result => result with
            {
                At = Second(result.At)!.Value, Text = Text(result.Text),
                Target = result.Target is { } target ? target with { Title = Title(target.Title) } : null,
            }).ToArray(),
        };
    }

    private static DateTime? Second(DateTime? at) => at?.AddTicks(-(at.Value.Ticks % TimeSpan.TicksPerSecond));
}
