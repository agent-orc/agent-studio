using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>A run that read an object, with the version set it stored (AGT-4975).</summary>
public sealed record StudioObjectRead(string Run, DateTime AtUtc, IReadOnlyList<StudioDecisionVersion> Versions);

/// <summary>
/// AGT-4977: the reverse index "used by" over run version sets, and the previews a save
/// showed before it wrote its change record. Both live in the version database beside the
/// version sets; only the Studio API reads them.
/// </summary>
public sealed partial class StudioDecisionStore
{
    private const string ImpactSchema = """
        CREATE TABLE IF NOT EXISTS object_reads (
            kind TEXT NOT NULL, id TEXT NOT NULL, run TEXT NOT NULL, at TEXT NOT NULL, PRIMARY KEY(kind, id, run)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS object_reads_at ON object_reads (kind, id, at);
        CREATE TABLE IF NOT EXISTS change_previews (
            id TEXT PRIMARY KEY, kind TEXT NOT NULL, object TEXT NOT NULL, actor TEXT NOT NULL, at TEXT NOT NULL,
            body TEXT NOT NULL
        );
        """;

    // Runs stored before the index existed are indexed once per process on the first read.
    private volatile bool _readsIndexed;

    /// <summary>Adds one index row per object a run read; a repeated entry keeps its first time.</summary>
    private static void IndexReads(SqliteConnection connection, SqliteTransaction transaction, string run,
        IEnumerable<StudioDecisionVersion> versions, DateTime at)
    {
        foreach (var (kind, id) in versions.Select(entry => (entry.Kind, entry.Id)).Distinct())
        {
            using var insert = Command(connection, transaction, """
                INSERT INTO object_reads (kind, id, run, at) VALUES ($kind, $id, $run, $at)
                ON CONFLICT(kind, id, run) DO NOTHING
                """, ("$kind", kind), ("$id", id), ("$run", run), ("$at", at.ToString("O", CultureInfo.InvariantCulture)));
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>Runs that read this object since <paramref name="since"/>, newest first, at most 2,000.</summary>
    internal IReadOnlyList<StudioObjectRead> Reads(string kind, string id, DateTime since)
    {
        if (_versionsPath is null || !File.Exists(_versionsPath)) return [];
        using var connection = OpenVersions();
        if (!_readsIndexed)
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            using var backfill = Command(connection, transaction, """
                INSERT INTO object_reads (kind, id, run, at)
                SELECT json_extract(e.value, '$.kind'), json_extract(e.value, '$.id'), r.run, r.started_at
                FROM run_versions r, json_each(r.body) e
                WHERE json_extract(e.value, '$.kind') IS NOT NULL AND json_extract(e.value, '$.id') IS NOT NULL
                ON CONFLICT(kind, id, run) DO NOTHING
                """);
            backfill.ExecuteNonQuery();
            transaction.Commit();
            _readsIndexed = true;
        }
        using var query = Command(connection, null, """
            SELECT o.run, o.at, r.body FROM object_reads o JOIN run_versions r ON r.run = o.run
            WHERE o.kind = $kind AND o.id = $id AND o.at >= $since ORDER BY o.at DESC LIMIT 2000
            """, ("$kind", kind), ("$id", id), ("$since", since.ToString("O", CultureInfo.InvariantCulture)));
        using var reader = query.ExecuteReader();
        var rows = new List<StudioObjectRead>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0),
                DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                JsonSerializer.Deserialize<StudioDecisionVersion[]>(reader.GetString(2), Json) ?? []));
        return rows;
    }

    /// <summary>Open decision records whose version set names this object, newest first.</summary>
    internal IReadOnlyList<StudioDecisionRecord> OpenUsing(string kind, string id) =>
        ReadWhere("""
            EXISTS (SELECT 1 FROM json_each(d.versions) v
                WHERE json_extract(v.value, '$.kind') || char(31) || json_extract(v.value, '$.id') = $key)
            """, kind + "\u001f" + id).Where(record => record.Status == StudioDecisionStatuses.Open).ToArray();

    /// <summary>Keeps a shown preview; previews older than a week are removed.</summary>
    internal void KeepPreview(StudioChangePreview preview, string actor, JsonElement? chatRequest = null)
    {
        if (_versionsPath is null) return;
        using var connection = OpenVersions();
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var prune = Command(connection, transaction, "DELETE FROM change_previews WHERE at < $before",
            ("$before", preview.AtUtc.AddDays(-7).ToString("O", CultureInfo.InvariantCulture))))
            prune.ExecuteNonQuery();
        using var insert = Command(connection, transaction, """
            INSERT INTO change_previews (id, kind, object, actor, at, body) VALUES ($id, $kind, $object, $actor, $at, json_set($body, '$._chatRequest', json($request)))
            """, ("$id", preview.Id), ("$kind", preview.Kind), ("$object", preview.ObjectId), ("$actor", actor),
            ("$at", preview.AtUtc.ToString("O", CultureInfo.InvariantCulture)), ("$body", Serialize(preview)),
            ("$request", chatRequest?.GetRawText() ?? "null"));
        insert.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>
    /// The preview this request showed, when it is about <paramref name="kind"/> and
    /// <paramref name="id"/> and shown at most an hour before the save at <paramref name="at"/>. A save of another object, a request
    /// without the header or an unknown preview attaches nothing.
    /// </summary>
    internal StudioChangePreview? ShownPreview(string kind, string id, DateTime at)
    {
        if (StudioChangePreviewScope.Current is null || _versionsPath is null || !File.Exists(_versionsPath)) return null;
        using var connection = OpenVersions();
        return ShownPreview(connection, null, kind, id, at);
    }

    /// <summary>A chat confirmation is bound to the exact preview request and the person who saw it.</summary>
    internal StudioChangePreview? ShownChatPreview(JsonElement request, string actor, DateTime at)
    {
        if (StudioChangePreviewScope.Current is not { } previewId || _versionsPath is null || !File.Exists(_versionsPath))
            return null;
        using var connection = OpenVersions();
        using var query = Command(connection, null, """
            SELECT body FROM change_previews WHERE id = $id AND actor = $actor AND at >= $after
            """, ("$id", previewId), ("$actor", actor),
            ("$after", (at - StudioChangePreviewScope.MaxAge).ToString("O", CultureInfo.InvariantCulture)));
        if (query.ExecuteScalar() is not string body) return null;
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("_chatRequest", out var shown) && JsonElement.DeepEquals(shown, request)
            ? document.RootElement.Deserialize<StudioChangePreview>(Json) : null;
    }

    private static StudioChangePreview? ShownPreview(SqliteConnection connection, SqliteTransaction? transaction,
        string kind, string id, DateTime at)
    {
        if (StudioChangePreviewScope.Current is not { } previewId) return null;
        using var query = Command(connection, transaction, """
            SELECT body FROM change_previews WHERE id = $id AND kind = $kind AND object = $object AND at >= $after
            """, ("$id", previewId), ("$kind", kind), ("$object", id),
            ("$after", (at - StudioChangePreviewScope.MaxAge).ToString("O", CultureInfo.InvariantCulture)));
        return query.ExecuteScalar() is string body ? JsonSerializer.Deserialize<StudioChangePreview>(body, Json) : null;
    }
}
