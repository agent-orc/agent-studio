using System.Globalization;
using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

internal sealed record DecisionOverrideRequest(int ExpectedSteps, string? Choice, string? Reason, string? RuleId = null);

public sealed partial class StudioDecisionStore
{
    internal bool Override(StudioDecisionRecord record, int expectedSteps, StudioDecisionStep step,
        IReadOnlyCollection<string> recipients, Action? apply = null)
    {
        var owner = OwnerVersions(step, record.Project);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var operation = "owner-override:" + expectedSteps.ToString(CultureInfo.InvariantCulture);
        using var existing = Command(connection, transaction,
            "SELECT body FROM decision_steps WHERE id = $id AND operation = $operation",
            ("$id", record.Id), ("$operation", operation));
        if (existing.ExecuteScalar() is string body)
        {
            var saved = System.Text.Json.JsonSerializer.Deserialize<StudioDecisionStep>(body, Json)!;
            return saved.Choice == step.Choice && saved.Reasons == step.Reasons && saved.RuleId == step.RuleId
                && saved.Deciders[0].Identity == step.Deciders[0].Identity;
        }

        // Timeline entries are append-only. Reject a choice based on older evidence.
        using var count = Command(connection, transaction,
            "SELECT COUNT(*) FROM decision_steps WHERE id = $id", ("$id", record.Id));
        if ((long)count.ExecuteScalar()! != expectedSteps || record.Timeline.Count != expectedSteps)
            return false;

        apply?.Invoke();
        AddStep(connection, transaction, record.Id, operation, step, owner);
        foreach (var member in recipients)
        {
            using var lesson = Command(connection, transaction, """
                INSERT INTO decision_lessons (sequence, member)
                SELECT sequence, $member FROM decision_steps WHERE id = $id AND operation = $operation
                """, ("$id", record.Id), ("$operation", operation), ("$member", member));
            lesson.ExecuteNonQuery();
        }
        transaction.Commit();
        return true;
    }

    internal IReadOnlyList<TeamMemberNoteView> ReadLessons(string member, Func<string?, bool> canRead,
        string[]? areas = null)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT s.sequence, s.id, d.project, json_extract(s.body, '$.atUtc'), json_extract(s.body, '$.reasons')
            FROM decision_lessons l
            JOIN decision_steps s ON s.sequence = l.sequence
            JOIN decisions d ON d.id = s.id
            WHERE l.member = $member ORDER BY s.sequence DESC
            """, ("$member", member));
        using var reader = query.ExecuteReader();
        var rows = new List<TeamMemberNoteView>();
        while (reader.Read())
        {
            var project = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (!canRead(project)) continue;
            var id = "N-" + reader.GetInt64(0).ToString(CultureInfo.InvariantCulture);
            var note = new TeamMemberNote(id, "lesson", reader.GetString(1),
                DateOnly.FromDateTime(reader.GetDateTime(3)), null, areas ?? [], reader.GetString(4));
            rows.Add(new(note, note.Revision, 0, null)
            {
                CitationKey = TeamMemberNoteView.Key(member, id),
                CitationProject = project,
            });
        }
        return rows;
    }
}
