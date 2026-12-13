using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TeamMembers;

internal sealed class HiringStore(IConfiguration configuration)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _file = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".metadata", "hiring", "hiring.sqlite") : null;

    internal bool Available => _file is not null;

    internal void Save(TeamScope scope, HiringShortlist shortlist) =>
        Write("INSERT INTO shortlist VALUES ($id, $scope, $body)", ("$id", shortlist.Id),
            ("$scope", scope.Path), ("$body", JsonSerializer.Serialize(shortlist, Json)));

    internal HiringShortlist? Read(TeamScope scope, string id) =>
        Read<HiringShortlist>("SELECT body FROM shortlist WHERE id = $id AND scope = $scope",
            ("$id", id), ("$scope", scope.Path));

    internal bool StartTrial(string id, HiringCandidate candidate) =>
        Write("INSERT OR IGNORE INTO trial VALUES ($id, $candidate, $body)", ("$id", id),
            ("$candidate", candidate.Id), ("$body", JsonSerializer.Serialize(new HiringTrial("running", candidate.TrialUsd!.Value), Json))) == 1;

    internal HiringTrial? Trial(string id, string candidate) =>
        Read<HiringTrial>("SELECT body FROM trial WHERE id = $id AND candidate = $candidate",
            ("$id", id), ("$candidate", candidate));

    internal void FinishTrial(string id, string candidate, HiringTrial trial) =>
        Write("UPDATE trial SET body = $body WHERE id = $id AND candidate = $candidate",
            ("$body", JsonSerializer.Serialize(trial, Json)), ("$id", id), ("$candidate", candidate));

    internal void SaveGaps(TeamScope scope, IReadOnlyList<HiringGap> gaps, DateTime at) =>
        Write("""
            INSERT INTO gap_scan VALUES ($scope, $body, $at)
            ON CONFLICT(scope) DO UPDATE SET body = excluded.body, scanned_at = excluded.scanned_at;
            """, ("$scope", scope.Path), ("$body", JsonSerializer.Serialize(gaps, Json)), ("$at", at.ToString("O")));

    internal bool ScanDue(TeamScope scope, DateTime cutoff) =>
        Read<List<HiringGap>>("SELECT body FROM gap_scan WHERE scope = $scope AND scanned_at > $at",
            ("$scope", scope.Path), ("$at", cutoff.ToString("O"))) is null;

    internal void InterruptTrials() => Write("""
        UPDATE trial SET body = json_set(body, '$.state', 'interrupted') WHERE json_extract(body, '$.state') = 'running'
        """);

    private T? Read<T>(string sql, params (string Name, string Value)[] parameters) where T : class
    {
        if (!File.Exists(_file)) return null;
        using var connection = Open();
        using var command = Command(connection, sql, parameters);
        return command.ExecuteScalar() is string content ? JsonSerializer.Deserialize<T>(content, Json) : null;
    }

    private int Write(string sql, params (string Name, string Value)[] parameters)
    {
        if (_file is null) throw new IOException("Hiring storage is unavailable.");
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        using var connection = Open();
        using var command = Command(connection, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _file }.ToString());
        try
        {
            connection.Open();
            using var command = Command(connection, """
                CREATE TABLE IF NOT EXISTS shortlist (id TEXT PRIMARY KEY, scope TEXT NOT NULL, body TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS trial (id TEXT NOT NULL, candidate TEXT NOT NULL, body TEXT NOT NULL,
                    PRIMARY KEY (id, candidate));
                CREATE TABLE IF NOT EXISTS gap_scan (scope TEXT PRIMARY KEY, body TEXT NOT NULL, scanned_at TEXT NOT NULL);
                """);
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, string Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
