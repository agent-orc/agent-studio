using System.Collections.Immutable;
using AgentStudio.Search;
using AgentStudio.Shared;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Tests;

/// <summary>A disposable, single-reader evaluation database for one ordered card snapshot.</summary>
internal sealed class TaskSearchProjectionPrototype : IDisposable
{
    private readonly SqliteConnection _database;
    private readonly HashSet<int> _unindexed = [];
    private ImmutableList<TaskInfo> _cards;

    public TaskSearchProjectionPrototype(string path, ImmutableList<TaskInfo> cards, GlobalSearchIndexes indexes)
    {
        _cards = cards;
        _database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
        }.ToString());
        try
        {
            _database.Open();
            using var transaction = _database.BeginTransaction();
            using var schema = _database.CreateCommand();
            schema.Transaction = transaction;
            schema.CommandText = """
                CREATE VIRTUAL TABLE task_terms USING fts5(
                    terms, content='', contentless_delete=1, tokenize='trigram case_sensitive 1'
                )
                """;
            schema.ExecuteNonQuery();
            using var insert = CreateInsert(transaction);
            var ordinal = 0;
            foreach (var card in cards)
            {
                if (!Index(ordinal, card, indexes, insert)) _unindexed.Add(ordinal);
                ordinal++;
            }
            transaction.Commit();
        }
        catch
        {
            _database.Dispose();
            throw;
        }
    }

    /// <summary>Updates one known slot. The caller supplies the changed card from the file reader.</summary>
    public ImmutableList<TaskInfo> Replace(int ordinal, TaskInfo card, GlobalSearchIndexes indexes)
    {
        var next = _cards.SetItem(ordinal, card);
        using var transaction = _database.BeginTransaction();
        using var delete = _database.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM task_terms WHERE rowid = $row";
        delete.Parameters.AddWithValue("$row", ordinal);
        delete.ExecuteNonQuery();
        using var insert = CreateInsert(transaction);
        var indexed = Index(ordinal, card, indexes, insert);
        transaction.Commit();

        if (indexed) _unindexed.Remove(ordinal);
        else _unindexed.Add(ordinal);
        return _cards = next;
    }

    /// <summary>Returns null when the complete candidate set is unavailable or too broad.</summary>
    public List<TaskInfo>? Candidates(ImmutableList<TaskInfo> current, string query)
    {
        // An older generation can contain rows that fail verification and omit
        // new rows entirely. A stale snapshot requires the full reader.
        if (!ReferenceEquals(current, _cards) || query.Length < 3 || !CanIndex(query)) return null;
        var normalized = GlobalSearchService.NormalizeKey(query);
        if (normalized.Length is > 0 and < 3) return null;

        var budget = Math.Clamp(current.Count / 8, 8, 256);
        if (_unindexed.Count > budget) return null;
        using var command = _database.CreateCommand();
        command.CommandText = "SELECT rowid FROM task_terms WHERE task_terms MATCH $query LIMIT $limit";
        var phrase = Phrase(query.ToUpperInvariant());
        if (normalized.Length >= 3 && normalized != query.ToUpperInvariant()) phrase += " OR " + Phrase(normalized);
        command.Parameters.AddWithValue("$query", phrase);
        command.Parameters.AddWithValue("$limit", budget - _unindexed.Count + 1);
        using var reader = command.ExecuteReader();
        var rows = new List<int>(_unindexed);
        while (reader.Read()) rows.Add(reader.GetInt32(0));
        if (rows.Count > budget) return null;
        // The baseline sort is stable for rows tied on activity and key rank.
        rows.Sort();
        return rows.ConvertAll(ordinal => current[ordinal]);
    }

    private SqliteCommand CreateInsert(SqliteTransaction transaction)
    {
        var insert = _database.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO task_terms(rowid, terms) VALUES ($row, $terms)";
        insert.Parameters.Add("$row", SqliteType.Integer);
        insert.Parameters.Add("$terms", SqliteType.Text);
        return insert;
    }

    private static bool Index(int ordinal, TaskInfo card, GlobalSearchIndexes indexes, SqliteCommand insert)
    {
        // The separator can introduce false positives across fields. The
        // production matcher independently verifies each field.
        var terms = string.Join('\n', GlobalSearchService.NormalizeKey(card.Key),
            card.Title, card.State, indexes.TaskText(card));
        if (!CanIndex(terms)) return false;
        insert.Parameters[0].Value = ordinal;
        insert.Parameters[1].Value = terms.ToUpperInvariant();
        insert.ExecuteNonQuery();
        return true;
    }

    // ASCII folding is a safe subset of the ordinal matcher. Keep every row
    // with Unicode or an embedded NUL eligible for explicit verification.
    private static bool CanIndex(string text)
    {
        foreach (var character in text)
            if (character is '\0' or > '\x7f') return false;
        return true;
    }

    private static string Phrase(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";

    public void Dispose() => _database.Dispose();
}
