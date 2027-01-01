using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// AGT-4978: the measured effect of each change record, one row per record in the decision
/// database. Only the Studio API reads it. A closed window is final: a later computation never
/// replaces it.
/// </summary>
public sealed partial class StudioDecisionStore
{
    private const string EffectSchema = """
        CREATE TABLE IF NOT EXISTS change_effects (
            id TEXT PRIMARY KEY REFERENCES decisions(id), state TEXT NOT NULL, outcome TEXT,
            after_end TEXT NOT NULL, after_runs INTEGER NOT NULL, body TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS change_effects_state ON change_effects (state, after_end);
        """;

    /// <summary>Opens the decision database with the effect table; the shared schema stays in its own file.</summary>
    private SqliteConnection OpenWithEffects()
    {
        var connection = Open();
        try
        {
            using var schema = connection.CreateCommand();
            schema.CommandText = EffectSchema;
            schema.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Keeps the effect unless the record's window is already closed; true when it was written.</summary>
    /// A window that closes with this write queues its event for the Organisation department (AGT-4980)
    /// in the same transaction.
    internal bool KeepEffect(StudioChangeEffect effect)
    {
        using var connection = OpenWithEffects();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var upsert = Command(connection, transaction, """
            INSERT INTO change_effects (id, state, outcome, after_end, after_runs, body)
            SELECT $id, $state, $outcome, $end, $runs, $body WHERE EXISTS (SELECT 1 FROM decisions WHERE id = $id)
            ON CONFLICT(id) DO UPDATE SET state = excluded.state, outcome = excluded.outcome,
                after_end = excluded.after_end, after_runs = excluded.after_runs, body = excluded.body
            WHERE change_effects.state <> $closed
            """, ("$id", effect.DecisionId), ("$state", effect.State), ("$outcome", effect.Outcome),
            ("$end", effect.After.EndUtc.ToString("O", CultureInfo.InvariantCulture)), ("$runs", effect.After.Runs),
            ("$body", Serialize(effect)), ("$closed", StudioChangeEffectStates.Closed));
        var written = upsert.ExecuteNonQuery() == 1;
        if (written && effect.Closed)
            QueueWatch(connection, transaction, effect.DecisionId, StudioChangeWatch.WindowClosedEvent, effect.After.EndUtc);
        transaction.Commit();
        return written;
    }

    public StudioChangeEffect? Effect(string id)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = OpenWithEffects();
        using var query = Command(connection, null, "SELECT body FROM change_effects WHERE id = $id COLLATE NOCASE",
            ("$id", id));
        return query.ExecuteScalar() is string body ? JsonSerializer.Deserialize<StudioChangeEffect>(body, Json) : null;
    }

    /// <summary>Outcome and window state of every measured change record.</summary>
    internal IReadOnlyDictionary<string, StudioChangeEffectSummary> EffectSummaries()
    {
        var summaries = new Dictionary<string, StudioChangeEffectSummary>(StringComparer.OrdinalIgnoreCase);
        if (_path is null || !File.Exists(_path)) return summaries;
        using var connection = OpenWithEffects();
        using var query = Command(connection, null, "SELECT id, state, outcome, after_end, after_runs FROM change_effects");
        using var reader = query.ExecuteReader();
        while (reader.Read())
            summaries[reader.GetString(0)] = new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetInt32(4));
        return summaries;
    }

    /// <summary>Effects whose window is still open, for the monthly "still measuring" list.</summary>
    internal IReadOnlyList<StudioChangeEffect> OpenEffects() => EffectsWhere("state <> $closed", null, null);

    /// <summary>Effects whose window closed in a period, for the magazine section "Changes and effects".</summary>
    internal IReadOnlyList<StudioChangeEffect> ClosedEffects(DateTime after, DateTime through) =>
        // The stored text narrows the rows with a day of margin; the times themselves decide.
        EffectsWhere("state = $closed AND after_end >= $after AND after_end < $through", after.AddDays(-1), through.AddDays(1))
            .Where(effect => effect.After.EndUtc >= after && effect.After.EndUtc < through).ToArray();

    private IReadOnlyList<StudioChangeEffect> EffectsWhere(string filter, DateTime? after, DateTime? through)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = OpenWithEffects();
        using var query = Command(connection, null, $"SELECT body FROM change_effects WHERE {filter} ORDER BY after_end",
            ("$closed", StudioChangeEffectStates.Closed),
            ("$after", after?.ToString("O", CultureInfo.InvariantCulture)),
            ("$through", through?.ToString("O", CultureInfo.InvariantCulture)));
        using var reader = query.ExecuteReader();
        var rows = new List<StudioChangeEffect>();
        while (reader.Read())
            if (JsonSerializer.Deserialize<StudioChangeEffect>(reader.GetString(0), Json) is { } effect) rows.Add(effect);
        return rows;
    }

    /// <summary>Decisions with a team member as decider or place; callers match the member themselves.</summary>
    internal IReadOnlyList<StudioDecisionRecord> TeamMemberDecisionRecords() =>
        ReadWhere("""
            EXISTS (SELECT 1 FROM json_each(d.places, '$.teamMemberIds'))
            OR EXISTS (SELECT 1 FROM decision_steps s, json_each(s.body, '$.deciders') x
                WHERE s.id = d.id AND json_extract(x.value, '$.kind') = 'team-member')
            """, "");

    /// <summary>Decisions whose version set names this object, at any version.</summary>
    internal IReadOnlyList<StudioDecisionRecord> DecisionsUsing(string kind, string id) =>
        ReadWhere("""
            EXISTS (SELECT 1 FROM json_each(d.versions) v
                WHERE json_extract(v.value, '$.kind') || char(31) || json_extract(v.value, '$.id') = $key)
            """, kind + "\u001f" + id);
}
