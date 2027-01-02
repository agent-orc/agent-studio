using System.Text.Json.Serialization;

namespace AgentStudio.MorningRound;

/// <summary>The settings of a project's round as the route answers them.</summary>
public sealed record RoundSettings(bool Enabled, string Days, string Start, IReadOnlyList<RoundMemberBudget> MemberBudgets, DateTime? NextRunUtc);

/// <summary>The part of the settings a person sets.</summary>
public sealed record RoundSettingsInput(bool? Enabled, string? Days, string? Start);

public static class RoundDays
{
    /// <summary>Monday to Friday.</summary>
    public const string Working = "working";
    public const string All = "all";
}

public static class RoundScopes
{
    /// <summary>The members with a fact that has another value than in their last text.</summary>
    public const string Changed = "changed";
    public const string All = "all";
    public const string Members = "members";
}

public static class RoundRunMemberStates
{
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Written = "written";
    public const string Failed = "failed";
    /// <summary>The member was asked for an objection and has one.</summary>
    public const string Objected = "objected";
    /// <summary>The member was asked for an objection and has none.</summary>
    public const string None = "none";
}

public sealed record RoundRunRequest(string? Scope, IReadOnlyList<string>? InstanceIds = null, bool? AllowOverLimit = null);

public record RoundMemberBudget(string InstanceId, string RoleId, long TokensLeft);
public sealed record RoundMemberEstimate(string InstanceId, string RoleId, long TokensLeft, long EstimatedTokens)
    : RoundMemberBudget(InstanceId, RoleId, TokensLeft);
public sealed record RoundRunPlan(IReadOnlyList<string> InstanceIds, long EstimatedTokens, long TokensLeft,
    IReadOnlyList<RoundMemberEstimate> MemberBudgets, bool RequiresConfirmation);

/// <summary>Who started a run: <c>schedule</c> or <c>person</c>.</summary>
public sealed record RoundStartedBy(string Kind, string Name)
{
    internal static readonly RoundStartedBy Schedule = new("schedule", "schedule");
    internal static RoundStartedBy Person(string name) => new("person", name);
}

public sealed record RoundRun(string Id, DateTime StartedAtUtc, DateTime? FinishedAtUtc, RoundStartedBy StartedBy, long Tokens,
    IReadOnlyList<RoundRunMember> Members)
{
    /// <summary>The sessions that asked for an objection; null in a run that asked nobody.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RoundRunMember>? ObjectionSessions { get; init; }
    /// <summary>What they led to; null while they run and in a run that asked nobody.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundObjections? Objections { get; init; }
}

public sealed record RoundRunMember(string InstanceId, string RoleId, string State, DateTime? StartedAtUtc, DateTime? FinishedAtUtc,
    long Tokens, IReadOnlyList<string> Skills)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
    /// <summary><c>objection</c> or <c>proof</c> for a session after the texts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Step { get; init; }
}

/// <summary>The stored settings. <see cref="ChangedAtUtc"/> keeps a round that is switched on after its start from running late the same day.</summary>
internal sealed record StoredRoundSettings(bool Enabled, string Days, string Start, DateTime ChangedAtUtc)
{
    internal static readonly StoredRoundSettings Default = new(false, RoundDays.Working, "07:00", DateTime.UnixEpoch);
}

/// <summary>One run as stored; <see cref="Date"/> is its local day.</summary>
internal sealed record StoredRoundRun(string Id, DateOnly Date, DateTime StartedAtUtc, DateTime? FinishedAtUtc, RoundStartedBy StartedBy,
    bool OverLimit, IReadOnlyList<StoredRoundMember> Members)
{
    internal bool IsOpen => FinishedAtUtc is null;

    /// <summary>The sessions after the texts (AGT-5547); null until they are planned and in a run without them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StoredRoundMember>? ObjectionSessions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundObjections? Objections { get; init; }

    /// <summary>The sessions of all steps.</summary>
    internal IEnumerable<StoredRoundMember> Sessions => Members.Concat(ObjectionSessions ?? []);

    internal RoundRun View() => new(Id, StartedAtUtc, FinishedAtUtc, StartedBy, Sessions.Sum(session => session.Tokens),
        Members.Select(member => member.View()).ToArray())
    {
        ObjectionSessions = ObjectionSessions?.Select(session => session.View()).ToArray(), Objections = Objections,
    };
}

/// <summary>
/// One member of a run. <see cref="DueAtUtc"/> is its start time, null while the chief of staff waits for the
/// others; <see cref="Values"/> are its own facts by id, for the comparison of the next rounds.
/// </summary>
internal sealed record StoredRoundMember(string InstanceId, string RoleId, DateTime? DueAtUtc, string State = RoundRunMemberStates.Waiting,
    DateTime? StartedAtUtc = null, DateTime? FinishedAtUtc = null, long Tokens = 0, string? Reason = null)
{
    public IReadOnlyList<string> Skills { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Values { get; init; }
    /// <summary>Null for the session of a text, else one of <see cref="AgentStudio.TeamMembers.RoundSteps"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Step { get; init; }

    internal RoundRunMember View() => new(InstanceId, RoleId, State, StartedAtUtc, FinishedAtUtc, Tokens, Skills) { Reason = Reason, Step = Step };

    internal bool IsOpen => State is RoundRunMemberStates.Waiting or RoundRunMemberStates.Running;

    internal StoredRoundMember Fail(string reason, DateTime at) => this with { State = RoundRunMemberStates.Failed, Reason = reason, FinishedAtUtc = at };
}
