using System.Globalization;
using System.Text.Json;

namespace AgentStudio.DecisionRecords;

internal sealed record TeamChangeIntent(StudioTeamChange Change, string Actor, string ActorKind,
    string Question, string Reason);

internal sealed record TeamDecisionEntry(string Id, string Question, string Kind, DateTime AtUtc, bool Pinned,
    decimal WeeklyCostChangeUsd, StudioTeamHireApproval? Approval);

public sealed record TeamChangeStory(string Id, string Title, DateTime AtUtc, decimal WeeklyCostChangeUsd,
    string? ProjectId)
{
    /// <summary><c>team-change</c> for one team change, <c>change</c> for the changes of one object on one day (AGT-4976).</summary>
    public string Kind { get; init; } = StudioChanges.TeamChangeKind;
    public int Changes { get; init; } = 1;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ObjectKind { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ObjectId { get; init; }

    /// <summary>The line under the entry: the weekly cost change of a team change, the version count otherwise.</summary>
    internal string Summary() => Kind == StudioChanges.Kind
        ? Changes == 1 ? "One new version." : FormattableString.Invariant($"{Changes} new versions on this day.")
        : FormattableString.Invariant($"USD {WeeklyCostChangeUsd:0.######} per week.");
}

public sealed partial class StudioDecisionStore
{
    internal TeamChangeIntent? TeamIntent(string source)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var command = Command(connection, null, "SELECT body FROM team_change_intents WHERE source = $key", ("$key", source));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<TeamChangeIntent>(json, Json) : null;
    }

    /// <summary>
    /// A retirement of the member that prepared its record and has not finished it yet (AGT-4984):
    /// its handover may already have taken the member out of its team.
    /// </summary>
    internal (string Source, TeamChangeIntent Intent)? PendingTeamRetirement(string workspace, string memberId)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT i.source, i.body FROM team_change_intents i
            WHERE NOT EXISTS (SELECT 1 FROM decisions d WHERE d.source = i.source)
            AND json_extract(i.body, '$.change.workspaceId') = $workspace
            AND json_extract(i.body, '$.change.memberId') = $member
            AND json_extract(i.body, '$.change.action') = 'retire'
            LIMIT 1
            """, ("$workspace", workspace), ("$member", memberId));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (reader.GetString(0), JsonSerializer.Deserialize<TeamChangeIntent>(reader.GetString(1), Json)!)
            : null;
    }

    internal TeamChangeIntent PrepareTeamChange(string source, TeamChangeIntent intent)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            INSERT INTO team_change_intents (source, body) VALUES ($key, $body)
            ON CONFLICT(source) DO UPDATE SET body = team_change_intents.body RETURNING body
            """, ("$key", source), ("$body", Serialize(intent)));
        return JsonSerializer.Deserialize<TeamChangeIntent>((string)command.ExecuteScalar()!, Json)!;
    }

    internal IReadOnlyList<StudioDecisionRecord> TeamDecisions(bool approvals = false) =>
        ReadWhere(approvals
            ? "d.source LIKE $key OR d.source LIKE 'team-hire-approval:%'"
            : "d.source LIKE $key", "team-change:%");

    internal HashSet<string> SeenTeamChanges()
    {
        if (_path is null || !File.Exists(_path)) return new(StringComparer.OrdinalIgnoreCase);
        using var connection = Open();
        using var query = Command(connection, null, "SELECT id FROM team_changes_seen");
        using var reader = query.ExecuteReader();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) seen.Add(reader.GetString(0));
        return seen;
    }

    internal void SeeTeamChange(string id)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            INSERT INTO team_changes_seen (id) VALUES ($id) ON CONFLICT DO NOTHING
            """, ("$id", id));
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The magazine section "Changes and effects" (AGT-4976): every team change keeps its own
    /// entry; other change records are grouped per object and UTC day. A workspace issue lists
    /// installation objects (prompts, skills, agent roles, rules) and its own team, goals and
    /// members; <paramref name="member"/> tells which team member instances belong to it.
    /// </summary>
    internal IReadOnlyList<TeamChangeStory> TeamChangeStories(string? workspace, DateTime after, DateTime through,
        Func<string, bool>? member = null)
    {
        var team = TeamDecisions().Where(record => record.Timeline[0] is { TeamChange: { } change, AtUtc: var at }
                && (workspace is null || change.WorkspaceId == workspace) && at >= after && at < through)
            .Select(record => new TeamChangeStory(record.Id, record.Question, record.Timeline[0].AtUtc,
                record.Timeline[0].TeamChange!.WeeklyCostChangeUsd, record.Project));
        var changes = ReadWhere("d.source LIKE $key", StudioChanges.Kind + ":%").Select(Entry)
            .OfType<StudioChangeEntry>()
            .Where(entry => entry.Change is not null && entry.AtUtc >= after && entry.AtUtc < through
                && InWorkspace(entry.Change, workspace, member))
            .GroupBy(entry => (entry.Change!.ObjectKind, entry.Change.ObjectId, entry.AtUtc.Date))
            .Select(group =>
            {
                var newest = group.MaxBy(entry => entry.AtUtc)!;
                var count = group.Count();
                return new TeamChangeStory(newest.DecisionId, count == 1 ? newest.Question
                    : $"{newest.Question} ({count.ToString(CultureInfo.InvariantCulture)} versions)", newest.AtUtc, 0, newest.ProjectId)
                {
                    Kind = StudioChanges.Kind, Changes = count, ObjectKind = group.Key.ObjectKind, ObjectId = group.Key.ObjectId,
                };
            });
        return team.Concat(changes).OrderByDescending(entry => entry.AtUtc).ToArray();
    }

    private bool InWorkspace(StudioChange change, string? workspace, Func<string, bool>? member)
    {
        if (workspace is null) return true;
        return change.ObjectKind switch
        {
            StudioVersionKinds.Team => StudioVersionIdentity.TeamScopeOf(change.ObjectId)?.WorkspaceId == workspace,
            StudioVersionKinds.Goal => ChangeProject(change.ObjectKind, change.ObjectId) is { } project
                && ResolveProject(project)?.WorkspaceId == workspace,
            // AGT-4983: a project rule in the data repository belongs to its project's workspace.
            StudioVersionKinds.Rule => ChangeProject(change.ObjectKind, change.ObjectId) is not { } ruleProject
                || ResolveProject(ruleProject)?.WorkspaceId == workspace,
            StudioVersionKinds.OwnerPreference => change.ObjectId.StartsWith(workspace + ":", StringComparison.Ordinal),
            StudioVersionKinds.TeamMember => member?.Invoke(change.ObjectId) == true,
            _ => true,
        };
    }
}
