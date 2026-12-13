using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Milestones;

/// <summary>
/// Milestones are event data (owner decision of 10 December 2026): they live
/// in the installation database beside the decision records, one SQLite file
/// under <c>.metadata/milestones/</c> of the installation task repository.
/// Rows hold the milestone as JSON; id, state and the source columns serve
/// the queries.
/// </summary>
public sealed class MilestoneStore(IConfiguration configuration)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _path = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".metadata", "milestones", "milestones.sqlite") : null;

    public bool Available => _path is not null;

    /// <summary>The milestones of a project, newest first.</summary>
    public IReadOnlyList<Milestone> List(string project)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT body FROM milestones WHERE project = $project ORDER BY number DESC", ("$project", Key(project)));
        return ReadAll(command);
    }

    public Milestone? Read(string project, string id)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        return Read(connection, null, project, id);
    }

    /// <summary>
    /// Stores a new proposal under the next id of the project. The proposal
    /// callback sees the milestones stored so far inside the write lock, so
    /// the previous confirmed milestone cannot change while it compares, and
    /// returns null to refuse. The id it is given is the one stored.
    /// </summary>
    public Milestone? Add(string project, Func<string, IReadOnlyList<Milestone>, Milestone?> propose)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var next = Command(connection, transaction,
            "SELECT COALESCE(MAX(number), 0) + 1 FROM milestones WHERE project = $project", ("$project", Key(project)));
        var number = (long)next.ExecuteScalar()!;
        using var existing = Command(connection, transaction,
            "SELECT body FROM milestones WHERE project = $project ORDER BY number DESC", ("$project", Key(project)));
        var id = "MS-" + number.ToString(CultureInfo.InvariantCulture);
        if (propose(id, ReadAll(existing)) is not { } milestone) return null;
        if (milestone.Id != id || !string.Equals(Key(milestone.Project), Key(project), StringComparison.Ordinal))
            throw new InvalidOperationException("A proposed milestone keeps the id and project it was given.");
        using var insert = Command(connection, transaction, """
            INSERT INTO milestones (project, number, id, state, source_kind, source_ref, body)
            VALUES ($project, $number, $id, $state, $kind, $ref, $body)
            """, ("$project", Key(project)), ("$number", number), ("$id", id), ("$state", milestone.State),
            ("$kind", milestone.SourceKind), ("$ref", milestone.SourceRef), ("$body", JsonSerializer.Serialize(milestone, Json)));
        insert.ExecuteNonQuery();
        transaction.Commit();
        return milestone;
    }

    /// <summary>
    /// Decides a proposed milestone. <paramref name="decide"/> runs while the
    /// milestone row is locked and still <c>proposed</c>, writes the decision
    /// record and returns the decided milestone; the row commits only after it
    /// returned. Null when the milestone is unknown or no longer proposed.
    /// </summary>
    public Milestone? Decide(string project, string id, Func<Milestone, Milestone> decide)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (Read(connection, transaction, project, id) is not { State: MilestoneStates.Proposed } proposed) return null;
        var decided = decide(proposed);
        if (decided.State is not (MilestoneStates.Confirmed or MilestoneStates.Rejected) || decided.Id != proposed.Id)
            throw new InvalidOperationException("A decision confirms or rejects the milestone it was given.");
        using var update = Command(connection, transaction, """
            UPDATE milestones SET state = $state, body = $body
            WHERE project = $project AND id = $id AND state = $proposed
            """, ("$state", decided.State), ("$body", JsonSerializer.Serialize(decided, Json)),
            ("$project", Key(project)), ("$id", proposed.Id), ("$proposed", MilestoneStates.Proposed));
        if (update.ExecuteNonQuery() != 1) return null;
        transaction.Commit();
        return decided;
    }

    /// <summary>
    /// Changes a milestone in any state without changing its state: the
    /// seen marks and course corrections. <paramref name="change"/> runs while
    /// the row is locked and may write elsewhere first; the row commits only
    /// after it returned. It returns null to keep the milestone as it is.
    /// Null when the milestone is unknown.
    /// </summary>
    public Milestone? Update(string project, string id, Func<Milestone, Milestone?> change)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (Read(connection, transaction, project, id) is not { } current) return null;
        if (change(current) is not { } changed) return current;
        if (changed.Id != current.Id || changed.State != current.State
            || !string.Equals(Key(changed.Project), Key(current.Project), StringComparison.Ordinal))
            throw new InvalidOperationException("An update keeps the milestone's id, project and state.");
        using var update = Command(connection, transaction,
            "UPDATE milestones SET body = $body WHERE project = $project AND id = $id",
            ("$body", JsonSerializer.Serialize(changed, Json)), ("$project", Key(project)), ("$id", current.Id));
        update.ExecuteNonQuery();
        transaction.Commit();
        return changed;
    }

    private static Milestone? Read(SqliteConnection connection, SqliteTransaction? transaction, string project, string id)
    {
        using var command = Command(connection, transaction,
            "SELECT body FROM milestones WHERE project = $project AND id = $id COLLATE NOCASE",
            ("$project", Key(project)), ("$id", id));
        return command.ExecuteScalar() is string body ? JsonSerializer.Deserialize<Milestone>(body, Json) : null;
    }

    private static IReadOnlyList<Milestone> ReadAll(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var milestones = new List<Milestone>();
        while (reader.Read()) milestones.Add(JsonSerializer.Deserialize<Milestone>(reader.GetString(0), Json)!);
        return milestones;
    }

    /// <summary>Project names are matched without case, as the board matches them.</summary>
    private static string Key(string project) => project.Trim().ToLowerInvariant();

    private SqliteConnection Open()
    {
        if (_path is null) throw new InvalidOperationException("Milestones require the installation task repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            using var schema = Command(connection, null, """
                CREATE TABLE IF NOT EXISTS milestones (
                    project TEXT NOT NULL, number INTEGER NOT NULL, id TEXT NOT NULL COLLATE NOCASE,
                    state TEXT NOT NULL, source_kind TEXT NOT NULL, source_ref TEXT NOT NULL, body TEXT NOT NULL,
                    PRIMARY KEY(project, number), UNIQUE(project, id)
                );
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

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
