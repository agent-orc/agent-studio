using System.Text.Json;
using AgentStudio.Tasks;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

public sealed partial class StudioDecisionStore
{
    private static void QueueBriefHold(SqliteConnection connection, SqliteTransaction transaction,
        string id, BriefHoldReview hold)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO brief_hold_reviews (id, body) VALUES ($id, $body)
            ON CONFLICT(id) DO NOTHING
            """, ("$id", id), ("$body", Serialize(hold)));
        command.ExecuteNonQuery();
    }

    internal IReadOnlyList<BriefHoldReview> PendingBriefHolds()
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection, null, "SELECT body FROM brief_hold_reviews ORDER BY rowid");
        using var reader = command.ExecuteReader();
        var rows = new List<BriefHoldReview>();
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<BriefHoldReview>(reader.GetString(0), Json)!);
        return rows;
    }

    /// <summary>
    /// Removes the pending hold input. With a step, the advisory entry is written in the same
    /// transaction; without one, the team decision flow already recorded its steps.
    /// </summary>
    internal void CompleteBriefHold(string id, StudioDecisionStep? step)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var pending = Command(connection, transaction, "DELETE FROM brief_hold_reviews WHERE id = $id", ("$id", id));
        if (pending.ExecuteNonQuery() != 0 && step is not null)
            AddStep(connection, transaction, id, "brief-check-shadow", step);
        transaction.Commit();
    }
}
