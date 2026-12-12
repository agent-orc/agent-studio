using System.Text.Json;

namespace AgentStudio.DecisionRecords;

internal sealed record TeamChangeIntent(StudioTeamChange Change, string Actor, string ActorKind,
    string Question, string Reason);

internal sealed record TeamDecisionEntry(string Id, string Question, string Kind, DateTime AtUtc, bool Pinned,
    decimal WeeklyCostChangeUsd, StudioTeamHireApproval? Approval);

public sealed record TeamChangeStory(string Id, string Title, DateTime AtUtc, decimal WeeklyCostChangeUsd,
    string? ProjectId);

public sealed partial class StudioDecisionStore
{
    internal TeamChangeIntent? TeamIntent(string source)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var command = Command(connection, null, "SELECT body FROM team_change_intents WHERE source = $key", ("$key", source));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<TeamChangeIntent>(json, Json) : null;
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

    internal IReadOnlyList<TeamChangeStory> TeamChangeStories(string? workspace, DateTime after, DateTime through) =>
        TeamDecisions().Where(record => record.Timeline[0] is { TeamChange: { } change, AtUtc: var at }
                && (workspace is null || change.WorkspaceId == workspace) && at >= after && at < through)
            .Select(record => new TeamChangeStory(record.Id, record.Question, record.Timeline[0].AtUtc,
                record.Timeline[0].TeamChange!.WeeklyCostChangeUsd, record.Project))
            .OrderByDescending(entry => entry.AtUtc).ToArray();
}
