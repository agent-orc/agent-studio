using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// AGT-4979: the comparison run of each prompt or skill change, one row per change record in the
/// decision database. Only the Studio API reads it. A new start replaces a finished comparison; a
/// running one is replaced only when its process is gone.
/// </summary>
public sealed partial class StudioDecisionStore
{
    private const string ComparisonSchema = """
        CREATE TABLE IF NOT EXISTS change_comparisons (
            id TEXT PRIMARY KEY REFERENCES decisions(id), state TEXT NOT NULL, started TEXT NOT NULL, body TEXT NOT NULL
        );
        """;

    private SqliteConnection OpenWithComparisons()
    {
        var connection = Open();
        try
        {
            using var schema = connection.CreateCommand();
            schema.CommandText = ComparisonSchema;
            schema.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes a new running comparison unless one is already running for the record; true when it was
    /// written. <paramref name="replaceRunning"/> lets a start replace a running row whose process is gone.
    /// </summary>
    internal bool ClaimComparison(StudioChangeComparison comparison, bool replaceRunning)
    {
        using var connection = OpenWithComparisons();
        using var insert = Command(connection, null, """
            INSERT INTO change_comparisons (id, state, started, body)
            SELECT $id, $state, $started, $body WHERE EXISTS (SELECT 1 FROM decisions WHERE id = $id)
            ON CONFLICT(id) DO UPDATE SET state = excluded.state, started = excluded.started, body = excluded.body
            WHERE change_comparisons.state <> $running OR $replace = 1
            """, ("$id", comparison.DecisionId), ("$state", comparison.State), ("$started", Started(comparison)),
            ("$body", Serialize(comparison)), ("$running", StudioComparisonStates.Running), ("$replace", replaceRunning ? 1 : 0));
        return insert.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Keeps progress or the end of a comparison. Each comparison owns the row of its start time, so a
    /// run replaced by a later start never writes over it.
    /// </summary>
    internal void KeepComparison(StudioChangeComparison comparison)
    {
        using var connection = OpenWithComparisons();
        using var update = Command(connection, null, """
            UPDATE change_comparisons SET state = $state, body = $body WHERE id = $id AND started = $started
            """, ("$id", comparison.DecisionId), ("$state", comparison.State), ("$started", Started(comparison)),
            ("$body", Serialize(comparison)));
        update.ExecuteNonQuery();
    }

    public StudioChangeComparison? Comparison(string id)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = OpenWithComparisons();
        using var query = Command(connection, null, "SELECT body FROM change_comparisons WHERE id = $id COLLATE NOCASE",
            ("$id", id));
        return query.ExecuteScalar() is string body ? JsonSerializer.Deserialize<StudioChangeComparison>(body, Json) : null;
    }

    private static string Started(StudioChangeComparison comparison) =>
        comparison.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture);
}
