using System.Globalization;
using System.Text.Json;
using AgentStudio.Registry;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>Installation-owned decision identities and immutable timeline entries.</summary>
public sealed class StudioDecisionStore(IConfiguration configuration, ProjectRegistry projects)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _path = string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
        : Path.Combine(configuration["TaskRepository"]!, ".metadata", "decision-records.sqlite");

    // An immediate transaction serializes allocation and source deduplication
    // across service instances and processes sharing the installation.
    internal string? Create(string source, string? project, string question, IReadOnlyList<StudioDecisionOption> options,
        StudioDecisionPlaces places, StudioDecisionStep step, Func<string, bool>? link = null,
        IReadOnlyList<StudioDecisionVersion>? versions = null)
    {
        var registered = projects.FindByIdOrDisplayName(project) ?? projects.FindByShortCode(project);
        var scope = registered?.ShortCode ?? (string.IsNullOrWhiteSpace(project) ? "INST" : ProjectPrefix(project));
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var existing = Command(connection, transaction, "SELECT id FROM decisions WHERE source = $source",
            ("$source", source));
        var id = existing.ExecuteScalar() as string;
        if (id is null)
        {
            using var next = Command(connection, transaction,
                "SELECT COALESCE(MAX(number), 0) + 1 FROM decisions WHERE scope = $scope", ("$scope", scope));
            var number = (long)next.ExecuteScalar()!;
            id = $"DEC-{scope}-{number.ToString(CultureInfo.InvariantCulture)}";
            using var insert = Command(connection, transaction, """
                INSERT INTO decisions (id, scope, number, source, project, question, options, places, versions)
                VALUES ($id, $scope, $number, $source, $project, $question, $options, $places, $versions)
                """, ("$id", id), ("$scope", scope), ("$number", number), ("$source", source),
                ("$project", registered?.Id ?? project), ("$question", question),
                ("$options", Serialize(options)), ("$places", Serialize(places)), ("$versions", Serialize(versions ?? [])));
            insert.ExecuteNonQuery();
            AddStep(connection, transaction, id, "created", step);
        }
        if (link is not null && !link(id)) return null;
        transaction.Commit();
        return id;
    }

    internal bool Append(string id, string operation, StudioDecisionStep step, Func<string, bool>? link = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        AddStep(connection, transaction, id, operation, step);
        if (link is not null && !link(id)) return false;
        transaction.Commit();
        return true;
    }

    public StudioDecisionRecord? Read(string id) =>
        ReadWhere("d.id = $key COLLATE NOCASE", id).SingleOrDefault();

    public IReadOnlyList<StudioDecisionRecord> List(string kind, string key)
    {
        var path = kind switch
        {
            "card" => "$.cardKeys",
            "team-member" => "$.teamMemberIds",
            "document" => "$.documentPaths",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return ReadWhere("EXISTS (SELECT 1 FROM json_each(d.places, $path) WHERE value = $key"
            + (kind == "card" ? " COLLATE NOCASE)" : ")"), key, path);
    }

    private IReadOnlyList<StudioDecisionRecord> ReadWhere(string filter, string key, string? path = null)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection, null, $"""
            SELECT d.id, d.project, d.question, d.options, d.places, d.versions,
                (SELECT json_group_array(json(ordered.body))
                    FROM (SELECT body FROM decision_steps WHERE id = d.id ORDER BY sequence) ordered)
            FROM decisions d WHERE {filter}
            ORDER BY (SELECT MAX(sequence) FROM decision_steps WHERE id = d.id) DESC
            """, ("$key", key));
        if (path is not null) command.Parameters.AddWithValue("$path", path);
        using var reader = command.ExecuteReader();
        var rows = new List<StudioDecisionRecord>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
                Read<StudioDecisionOption[]>(3), Read<StudioDecisionPlaces>(4), Read<StudioDecisionVersion[]>(5),
                Read<StudioDecisionStep[]>(6)));
        return rows;

        T Read<T>(int column) => JsonSerializer.Deserialize<T>(reader.GetString(column), Json)!;
    }

    private SqliteConnection Open()
    {
        if (_path is null) throw new InvalidOperationException("Decision records require the installation task repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            ForeignKeys = true,
        }.ToString());
        try
        {
            connection.Open();
            using var schema = Command(connection, null, """
                CREATE TABLE IF NOT EXISTS decisions (
                    id TEXT PRIMARY KEY COLLATE NOCASE, scope TEXT NOT NULL, number INTEGER NOT NULL,
                    source TEXT NOT NULL UNIQUE, project TEXT, question TEXT NOT NULL,
                    options TEXT NOT NULL, places TEXT NOT NULL, versions TEXT NOT NULL, UNIQUE(scope, number)
                );
                CREATE TABLE IF NOT EXISTS decision_steps (
                    sequence INTEGER PRIMARY KEY, id TEXT NOT NULL REFERENCES decisions(id),
                    operation TEXT NOT NULL, body TEXT NOT NULL, UNIQUE(id, operation)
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

    private static void AddStep(SqliteConnection connection, SqliteTransaction transaction, string id,
        string operation, StudioDecisionStep step)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO decision_steps (id, operation, body) VALUES ($id, $operation, $body)
            ON CONFLICT(id, operation) DO NOTHING
            """, ("$id", id), ("$operation", operation), ("$body", Serialize(step)));
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string ProjectPrefix(string project)
    {
        var prefix = new string(project.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        return prefix is "" or "INST" ? "PROJECT" : prefix;
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
}
