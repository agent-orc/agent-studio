using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Goals;

/// <summary>
/// The authored entries of the goal journals (decision D3 of 21 December 2026,
/// AGT-5284): team-lead reports, operator entries and the card results of
/// saved Dossier answers (AGT-5556) are event data in one
/// SQLite file under <c>.metadata/goals/</c> of the installation task
/// repository, next to the milestones. State, milestone and other decision
/// entries are not stored here; <see cref="GoalJournal"/> derives them at read time.
/// </summary>
public sealed class GoalJournalStore(IConfiguration configuration)
{
    private readonly string? _path = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".metadata", "goals", "journal.sqlite") : null;

    public bool Available => _path is not null;

    /// <summary>The stored entries of one goal, newest first.</summary>
    public IReadOnlyList<GoalJournalEntry> List(string project, string goalKey)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection, """
            SELECT id, at, author, author_kind, kind, text, refs FROM entries
            WHERE project = $project AND goal_key = $goal ORDER BY at DESC, id DESC
            """, ("$project", Key(project)), ("$goal", goalKey));
        using var reader = command.ExecuteReader();
        var entries = new List<GoalJournalEntry>();
        while (reader.Read())
        {
            entries.Add(new GoalJournalEntry(
                EntryId(reader.GetInt64(0)),
                DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? []));
        }
        return entries;
    }

    /// <summary>
    /// Stores one authored entry and returns it with its id. Only the authored
    /// kinds are accepted; the derived kinds have their own records.
    /// </summary>
    public GoalJournalEntry Append(string project, string goalKey, DateTime atUtc, string author, string authorKind,
        string kind, string text, IReadOnlyList<string>? refs = null)
    {
        if (!GoalJournalKinds.Authored.Contains(kind))
            throw new ArgumentException($"A stored journal entry is {string.Join(" or ", GoalJournalKinds.Authored)}.", nameof(kind));
        if (!GoalContracts.IsKey(goalKey)) throw new ArgumentException("A journal entry names a goal key.", nameof(goalKey));
        if (string.IsNullOrWhiteSpace(author) || string.IsNullOrWhiteSpace(authorKind) || string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("A journal entry has an author, an author kind and a text.");
        var at = atUtc.ToUniversalTime();
        var stored = refs?.ToArray() ?? [];
        using var connection = Open();
        using var insert = Command(connection, """
            INSERT INTO entries (project, goal_key, at, author, author_kind, kind, text, refs)
            VALUES ($project, $goal, $at, $author, $authorKind, $kind, $text, $refs)
            RETURNING id
            """, ("$project", Key(project)), ("$goal", goalKey), ("$at", at.ToString("O", CultureInfo.InvariantCulture)),
            ("$author", author.Trim()), ("$authorKind", authorKind.Trim()), ("$kind", kind), ("$text", text.Trim()),
            ("$refs", JsonSerializer.Serialize(stored)));
        var id = (long)insert.ExecuteScalar()!;
        return new GoalJournalEntry(EntryId(id), at, author.Trim(),
            authorKind.Trim(), kind, text.Trim(), stored);
    }

    /// <summary>Padded, so entries that share a time order by id as they were stored.</summary>
    private static string EntryId(long id) => "entry:" + id.ToString("D12", CultureInfo.InvariantCulture);

    /// <summary>Project names are matched without case, as the board matches them.</summary>
    private static string Key(string project) => project.Trim().ToLowerInvariant();

    private SqliteConnection Open()
    {
        if (_path is null) throw new InvalidOperationException("The goal journal requires the installation task repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            using var schema = Command(connection, """
                CREATE TABLE IF NOT EXISTS entries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, project TEXT NOT NULL, goal_key TEXT NOT NULL,
                    at TEXT NOT NULL, author TEXT NOT NULL, author_kind TEXT NOT NULL, kind TEXT NOT NULL,
                    text TEXT NOT NULL, refs TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS entries_goal ON entries (project, goal_key, at);
                """);
            schema.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
