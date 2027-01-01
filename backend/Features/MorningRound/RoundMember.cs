using System.Text.Json.Serialization;

namespace AgentStudio.MorningRound;

public static class RoundMemberStates
{
    public const string Written = "written";
    public const string Running = "running";
    public const string Failed = "failed";
    /// <summary>No member holds the role, so the entry names no instance.</summary>
    public const string NotStaffed = "not-staffed";
}

/// <summary>One member's part of a round: its state, and its text once written.</summary>
public sealed record RoundMember(string RoleId, string? InstanceId, string State, DateTime ChangedAtUtc,
    string? Reason = null, RoundTextV1? Text = null);

public static class RoundObjectionStates
{
    /// <summary>At least one text of the round has an objection.</summary>
    public const string Raised = "raised";
    /// <summary>The members were asked and nobody objects.</summary>
    public const string None = "none";
    /// <summary>Nobody was asked; the reason says why.</summary>
    public const string Skipped = "skipped";
    /// <summary>Nobody objected, but not every member could answer; the reason is the one of the last failed session.</summary>
    public const string Failed = "failed";
}

/// <summary>What asking for objections led to (AGT-5547).</summary>
public sealed record RoundObjections(string State, string? Reason = null);

/// <summary>The stored round of one project and local day.</summary>
public sealed record RoundDay(int SchemaVersion, string WorkspaceId, string ProjectId, DateOnly Date, IReadOnlyList<RoundMember> Members)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>Null while nobody was asked, and in a round from before AGT-5547.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundObjections? Objections { get; init; }
}

/// <summary>The pure rules of a round's member entries.</summary>
internal static class RoundMemberPolicy
{
    /// <summary>Why a state without a text cannot be stored; null when it can.</summary>
    internal static string? Invalid(RoundMember member) => member switch
    {
        { RoleId: null or "" } => "A round entry names a role.",
        { State: RoundMemberStates.NotStaffed, InstanceId: not null } => "A role that is not staffed names no member.",
        { State: RoundMemberStates.Running or RoundMemberStates.Failed, InstanceId: null or "" } => "The entry names a member.",
        { State: RoundMemberStates.Failed } when string.IsNullOrWhiteSpace(member.Reason) => "A failed entry has a reason.",
        { State: RoundMemberStates.Running or RoundMemberStates.Failed or RoundMemberStates.NotStaffed } => null,
        _ => "The state is running, failed or not-staffed; a written entry comes with its text.",
    };

    /// <summary>
    /// The entries after <paramref name="next"/>, or null when a written text stands: a later run, failure or
    /// vacancy never removes a text of the day. An entry replaces the one of its member, and an entry
    /// without a member shares the role with every member of it.
    /// </summary>
    internal static IReadOnlyList<RoundMember>? Apply(IReadOnlyList<RoundMember> members, RoundMember next)
    {
        var replaced = members.Where(member => member.InstanceId is null || next.InstanceId is null
            ? member.RoleId == next.RoleId : member.InstanceId == next.InstanceId).ToArray();
        if (next.State != RoundMemberStates.Written && replaced.Any(member => member.State == RoundMemberStates.Written)) return null;
        return [.. members.Except(replaced).Append(next)
            .OrderBy(member => member.RoleId, StringComparer.Ordinal).ThenBy(member => member.InstanceId, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The day after a member wrote a text. The text of another session ends the objections to the one it replaces.
    /// The member's own objection belongs to the text of a colleague and stays until the member is asked again.
    /// </summary>
    internal static RoundDay WithText(RoundDay day, RoundMember next)
    {
        var before = day.Members.FirstOrDefault(member => member.InstanceId == next.InstanceId)?.Text;
        if (before is null) return day with { Members = Apply(day.Members, next)! };
        var written = next with { Text = next.Text! with { Objection = next.Text.Objection ?? before.Objection } };
        var members = Apply(day.Members, written)!;
        if (before.OccurrenceKey == next.Text.OccurrenceKey) return day with { Members = members };
        members = members.Select(member => member.Text?.Objection?.ToInstanceId == next.InstanceId
            ? member with { Text = member.Text! with { Objection = null } } : member).ToArray();
        return day with
        {
            Members = members,
            Objections = day.Objections is { State: RoundObjectionStates.Raised } && !HasObjection(members) ? null : day.Objections,
        };
    }

    internal static bool HasObjection(IReadOnlyList<RoundMember> members) => members.Any(member => member.Text?.Objection is not null);
}
