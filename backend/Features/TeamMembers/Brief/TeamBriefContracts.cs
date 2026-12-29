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
/// renew the permission; it does not say that a renewal is due. <see cref="PermissionDuration"/> is the
/// Owner's choice (<see cref="AgentStudio.Security.TeamGrantDurations"/>) that a renewal uses.
/// </summary>
internal sealed record TeamBriefTeam(string State, DateTime? Since, string? Reason, DateTime? PermissionEndsAt,
    string? Permission, string PermissionDuration, bool CanRenew, int Members, int WorkingMembers);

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
    /// <summary>Ids of <see cref="WaitsFor"/> in the list of open decisions: the decision record, then its cards. Not with view=work.</summary>
    public IReadOnlyList<string>? WaitsForKeys { get; init; }
    /// <summary>The member that answers for the goal (AGT-5593); absent for a limit and with view=work.</summary>
    public GoalResponsible? Responsible { get; init; }
    public DateTime? Since { get; init; }
    public string? Check { get; init; }
    public string? Threshold { get; init; }
    public string? Trend { get; init; }
    // The rest only with view=work.
    public TeamBriefPerson? Lead { get; init; }
    public IReadOnlyList<TeamBriefPerson>? Contributors { get; init; }
    public string? Due { get; init; }
    public IReadOnlyList<TeamBriefStep>? StepList { get; init; }
    public TeamBriefGoalReport? LastReport { get; init; }
}

/// <summary>Somebody who works on a goal: a member or a person.</summary>
internal sealed record TeamBriefPerson(string Name)
{
    /// <summary>The instance id of the lead of a goal, by which the page finds the picture (AGT-5549).</summary>
    public string? Member { get; init; }
}

/// <summary>The last report of a goal in one sentence.</summary>
internal sealed record TeamBriefGoalReport(DateTime At, string By, string Text);

internal sealed record TeamBriefRun(DateTime At, string Text);

/// <summary>The session a member works in now. <see cref="Kind"/> is a code of <see cref="TeamBriefSessionKinds"/>.</summary>
internal sealed record TeamBriefCurrentSession(DateTime At, string Kind)
{
    /// <summary>Title of the goal, or the name of the member's project.</summary>
    public string? Target { get; init; }
}

/// <summary>One member. <see cref="State"/> is <c>working</c> or a code of <see cref="TeamStopReasons"/>.</summary>
internal sealed record TeamBriefMember(string Id, string Name, string Role, string Department, string State)
{
    public TeamBriefRun? LastRun { get; init; }
    /// <summary>Absent while no session of the member runs, and with view=work, where Next names it.</summary>
    public TeamBriefCurrentSession? Session { get; init; }
    /// <summary>A time in the past means that the run waits for a free place.</summary>
    public DateTime? NextRunAt { get; init; }
    /// <summary>Absent while the member cannot answer, with view=work, and in the detail of one member, which carries it itself.</summary>
    public TeamBriefChat? Chat { get; init; }
}

internal sealed record TeamBriefTarget(string Kind, string Title, string Project, string Key)
{
    /// <summary>The id a document has in the address of its page; only with view=work.</summary>
    public string? Id { get; init; }
}

/// <summary>One result. <see cref="Member"/> is the instance id of a member in the list.</summary>
internal sealed record TeamBriefResult(DateTime At, string Member, string Text)
{
    public TeamBriefTarget? Target { get; init; }
    /// <summary>A code of <see cref="TeamBriefOutcomes"/>; only with view=work.</summary>
    public string? Result { get; init; }
    /// <summary>Why the session failed, as a sentence.</summary>
    public string? Reason { get; init; }
    /// <summary>A time in the past means that the next try waits for a free place.</summary>
    public DateTime? NextTryAt { get; init; }
}

/// <summary>What came of one entry of the activity.</summary>
internal static class TeamBriefOutcomes
{
    internal const string WaitsForYou = "waits-for-you";
    internal const string Accepted = "accepted";
    internal const string Rejected = "rejected";
    internal const string NothingToDo = "nothing-to-do";
    internal const string Failed = "failed";
}

internal static class TeamBriefSessionKinds
{
    internal const string GoalCheck = "goal-check";
    internal const string WeeklyLook = "weekly-look";
    /// <summary>A look on another rhythm than a week, at a time the member chose or after an alarm.</summary>
    internal const string RegularLook = "regular-look";
    /// <summary>The session was due and could not start, or its first answer was refused.</summary>
    internal const string SecondTry = "second-try";
    internal const string Asked = "asked";
}

/// <summary>One session that runs (<see cref="Running"/>) or is planned at <see cref="At"/>. A planned time in the past waits for a free place.</summary>
internal sealed record TeamBriefSession(string Member, DateTime At, bool Running, string Kind)
{
    /// <summary>Title of the goal, or the name of the member's project.</summary>
    public string? Target { get; init; }
}

/// <summary>Tokens of the current week for the whole team.</summary>
internal sealed record TeamBriefWeek(long Used, long Limit);

internal sealed record TeamBriefResponse(TeamBriefTeam Team, IReadOnlyList<TeamBriefGoal> Goals,
    IReadOnlyList<TeamBriefMember> Members, IReadOnlyList<TeamBriefResult> Activity)
{
    // Only with view=work.
    /// <summary>Sessions that finished since midnight in the workspace time zone.</summary>
    public int? Today { get; init; }
    /// <summary>Proposals and decision requests of members that wait for a decision.</summary>
    public int? ProposalsOpen { get; init; }
    public TeamBriefWeek? Week { get; init; }
    /// <summary>The running sessions, then the planned ones of the next seven days.</summary>
    public IReadOnlyList<TeamBriefSession>? Next { get; init; }
}

internal sealed record TeamBriefStep(string Title, string Due, string State)
{
    public DateTime? ReachedAt { get; init; }
}

internal sealed record TeamBriefJournalEntry(DateTime At, string By, string Text);

/// <summary>A document of the goal; <see cref="Key"/> opens it in Read.</summary>
internal sealed record TeamBriefDocument(string Project, string Key, string Title);

/// <summary>One goal. <see cref="Responsible"/> is the member that answers for it, as the goal read names it.</summary>
internal sealed record TeamBriefGoalResponse(TeamBriefGoal Goal, GoalResponsible Responsible, string? Who, IReadOnlyList<TeamBriefStep> Steps,
    IReadOnlyList<TeamBriefJournalEntry> Journal, IReadOnlyList<TeamBriefDocument> Documents)
{
    /// <summary>The page of the goal, its document of the kind goal (AGT-5554); absent without one.</summary>
    public TeamBriefDocument? Page { get; init; }
}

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

/// <summary>One achieved, closed or dropped goal (AGT-5558). <see cref="By"/> is the member that answers for it.</summary>
internal sealed record TeamBriefArchivedGoal(string Project, string Key, string Title, string State, string? By, DateTime? At);

/// <summary>The archive of the goals, newest first.</summary>
internal sealed record TeamBriefArchiveResponse(IReadOnlyList<TeamBriefArchivedGoal> Goals);

internal sealed record TeamBriefErrorResponse(string Error, string Message);

internal static class TeamBriefWire
{
    internal const int MaxBytes = 39_000;
    internal const int MaxWorkBytes = 59_000;

    /// <summary>The list shortens its texts together until it fits. It never drops a row.</summary>
    private static readonly (int Text, int Title)[] Limits =
        [(TeamBriefText.SentenceLimit, TeamBriefText.TitleLimit), (160, 100), (120, 80), (90, 60), (60, 45), (40, 30)];

    // Twenty goals with twenty steps each need shorter step titles than the plain list ever does.
    private static readonly (int Text, int Title)[] WorkLimits = [.. Limits, (40, 18)];

    // The body is JSON for a script, never markup, so quotes and accents stay one character.
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static byte[] Write(TeamBriefResponse answer) => Write(answer, Limits, MaxBytes);

    internal static byte[] WriteWork(TeamBriefResponse answer) => Write(answer, WorkLimits, MaxWorkBytes);

    private static byte[] Write(TeamBriefResponse answer, IReadOnlyList<(int Text, int Title)> limits, int maxBytes)
    {
        byte[] bytes = [];
        foreach (var (text, title) in limits)
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(Shorten(answer, text, title), Json);
            if (bytes.Length <= maxBytes) break;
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
                StepList = goal.StepList?.Select(step => step with { Title = Title(step.Title) }).ToArray(),
                // The report keeps its own length until the answer has to shrink.
                LastReport = goal.LastReport is { } report ? report with { At = Second(report.At)!.Value,
                    Text = text == TeamBriefText.SentenceLimit ? report.Text : Text(report.Text) } : null,
            }).ToArray(),
            Members = answer.Members.Select(member => member with
            {
                LastRun = member.LastRun is { } run ? new(Second(run.At)!.Value, Text(run.Text)) : null,
                Session = member.Session is { } session ? session with { At = Second(session.At)!.Value, Target = Optional(session.Target) } : null,
                NextRunAt = Second(member.NextRunAt),
            }).ToArray(),
            Activity = answer.Activity.Select(result => result with
            {
                At = Second(result.At)!.Value, Text = Text(result.Text),
                Target = result.Target is { } target ? target with { Title = Title(target.Title) } : null,
                NextTryAt = Second(result.NextTryAt),
            }).ToArray(),
            Next = answer.Next?.Select(session => session with { At = Second(session.At)!.Value, Target = Optional(session.Target) }).ToArray(),
        };
    }

    private static DateTime? Second(DateTime? at) => at?.AddTicks(-(at.Value.Ticks % TimeSpan.TicksPerSecond));
}
