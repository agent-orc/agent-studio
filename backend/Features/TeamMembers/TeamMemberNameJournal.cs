using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberNameEvent(DateTime At, string Actor, string Action, string OldName, string NewName,
    string OldHandle, string NewHandle, string? AddedAlias, string State, int ActivationRevision,
    string DescriptorRevision, string DescriptorDigest);

internal sealed class TeamMemberNameJournal(string? root)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _path = root is null ? null : Path.Combine(root, "name-events.sqlite");

    internal ILookup<string, TeamMemberNameEvent> Read()
    {
        return ReadRows().ToLookup(row => row.InstanceId, row => row.Event, StringComparer.Ordinal);
    }

    private IEnumerable<(string InstanceId, TeamMemberNameEvent Event)> ReadRows()
    {
        if (_path is null || !File.Exists(_path)) yield break;
        using var connection = Connect(create: false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'name_events'";
        if (command.ExecuteScalar() is null) yield break;

        command.CommandText = "SELECT instance_id, body FROM name_events ORDER BY sequence";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), JsonSerializer.Deserialize<TeamMemberNameEvent>(reader.GetString(1), Json)!);
    }

    internal void Append(string instanceId, TeamMemberNameEvent change)
    {
        if (_path is null) return;
        Directory.CreateDirectory(root!);
        using var connection = Connect(create: true);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS name_events (
                sequence INTEGER PRIMARY KEY,
                instance_id TEXT NOT NULL,
                body TEXT NOT NULL
            );
            INSERT INTO name_events (instance_id, body) VALUES ($id, $body);
            """;
        command.Parameters.AddWithValue("$id", instanceId);
        command.Parameters.AddWithValue("$body", JsonSerializer.Serialize(change, Json));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private SqliteConnection Connect(bool create)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }
}
