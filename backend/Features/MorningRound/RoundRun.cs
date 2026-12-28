using System.Text.Json.Serialization;

namespace AgentStudio.MorningRound;

/// <summary>The settings of a project's round as the route answers them.</summary>
public sealed record RoundSettings(bool Enabled, string Days, string Start, long TokenLimit, long TokensUsedToday, DateTime? NextRunUtc);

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
}

public sealed record RoundRunRequest(string? Scope, IReadOnlyList<string>? InstanceIds = null, bool? AllowOverLimit = null);

public sealed record RoundRunPlan(IReadOnlyList<string> InstanceIds, long EstimatedTokens, long TokensLeft);

/// <summary>Who started a run: <c>schedule</c> or <c>person</c>.</summary>
public sealed record RoundStartedBy(string Kind, string Name)
{
    internal static readonly RoundStartedBy Schedule = new("schedule", "schedule");
    internal static RoundStartedBy Person(string name) => new("person", name);
}

public sealed record RoundRun(string Id, DateTime StartedAtUtc, DateTime? FinishedAtUtc, RoundStartedBy StartedBy, long Tokens,
    IReadOnlyList<RoundRunMember> Members);

public sealed record RoundRunMember(string InstanceId, string RoleId, string State, DateTime? StartedAtUtc, DateTime? FinishedAtUtc,
    long Tokens, IReadOnlyList<string> Skills)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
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

    internal RoundRun View() => new(Id, StartedAtUtc, FinishedAtUtc, StartedBy, Members.Sum(member => member.Tokens),
        Members.Select(member => new RoundRunMember(member.InstanceId, member.RoleId, member.State, member.StartedAtUtc, member.FinishedAtUtc,
            member.Tokens, member.Skills) { Reason = member.Reason }).ToArray());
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

    internal bool IsOpen => State is RoundRunMemberStates.Waiting or RoundRunMemberStates.Running;

    internal StoredRoundMember Fail(string reason, DateTime at) => this with { State = RoundRunMemberStates.Failed, Reason = reason, FinishedAtUtc = at };
}
