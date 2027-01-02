using AgentStudio.TeamMembers;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

public sealed partial class StudioDecisionStore
{
    /// <summary>
    /// Writes the final step of a team decision flow once (AGT-4982). The effect runs inside
    /// the decision transaction, so a failed effect leaves no final step and a replay of a
    /// finished flow applies nothing again. Returns false when the flow already ended or the
    /// effect refused.
    /// </summary>
    internal bool FinishTeamFlow(string id, string operation, StudioDecisionStep step, IReadOnlyList<string> members,
        Func<bool>? apply = null)
    {
        var owner = capture is null ? [] : OwnerVersions(step, StoredProject(id));
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (TeamFlowFinished(connection, transaction, id, step.TeamDecision!.Flow)) return false;
        AddMemberPlaces(connection, transaction, id, members);
        if (apply is not null && !apply()) return false;
        AddStep(connection, transaction, id, operation, step, owner);
        transaction.Commit();
        return true;
    }

    /// <summary>Writes a team flow step, or replaces it in place when the operation was recorded before (AGT-5471).</summary>
    internal void SaveTeamFlowStep(string id, string operation, StudioDecisionStep step, IReadOnlyList<string> members)
    {
        var owner = capture is null ? [] : OwnerVersions(step, StoredProject(id));
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (TeamFlowFinished(connection, transaction, id, step.TeamDecision!.Flow)) return;
        AddMemberPlaces(connection, transaction, id, members);
        AddStep(connection, transaction, id, operation, step, owner);
        using var update = Command(connection, transaction,
            "UPDATE decision_steps SET body = $body WHERE id = $id AND operation = $operation",
            ("$body", Serialize(step)), ("$id", id), ("$operation", operation));
        update.ExecuteNonQuery();
        transaction.Commit();
    }

    // Both terminal roles end the same flow. Check under the write lock before applying an effect or a late reply.
    private static bool TeamFlowFinished(SqliteConnection connection, SqliteTransaction transaction, string id, string flow)
    {
        using var existing = Command(connection, transaction, """
            SELECT 1 FROM decision_steps WHERE id = $id
                AND json_extract(body, '$.teamDecision.flow') = $flow
                AND json_extract(body, '$.teamDecision.role') IN ($outcome, $stale)
            LIMIT 1
            """, ("$id", id), ("$flow", flow), ("$outcome", TeamDecisionCoordinator.Outcome),
            ("$stale", TeamDecisionCoordinator.StaleRevision));
        return existing.ExecuteScalar() is not null;
    }

    private static void AddMemberPlaces(SqliteConnection connection, SqliteTransaction transaction, string id,
        IEnumerable<string> members)
    {
        foreach (var member in members)
        {
            using var place = Command(connection, transaction, """
                UPDATE decisions SET places = json_insert(places, '$.teamMemberIds[#]', $member)
                WHERE id = $id AND NOT EXISTS (
                    SELECT 1 FROM json_each(places, '$.teamMemberIds') WHERE value = $member)
                """, ("$id", id), ("$member", member));
            place.ExecuteNonQuery();
        }
    }
}
