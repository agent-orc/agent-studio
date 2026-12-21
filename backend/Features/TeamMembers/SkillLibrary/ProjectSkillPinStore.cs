using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5258: project skill pins in the installation's own database, beside the version store
/// whose kept texts they name. Only Studio reads it; workers receive the frozen selection.
/// </summary>
public sealed class ProjectSkillPinStore(IConfiguration configuration)
{
    private readonly string? _path = string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
        : Path.Combine(configuration["TaskRepository"]!, ".metadata", "skill-pins.sqlite");

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS skill_pins (
            project TEXT NOT NULL, skill TEXT NOT NULL, version TEXT NOT NULL, digest TEXT NOT NULL,
            set_by TEXT NOT NULL, set_at TEXT NOT NULL, PRIMARY KEY(project, skill)
        ) WITHOUT ROWID;
        """;

    internal ProjectSkillPin? Find(string projectId, string skillId) =>
        Query("project = $project AND skill = $skill", ("$project", projectId), ("$skill", skillId)).SingleOrDefault();

    internal IReadOnlyList<ProjectSkillPin> ForProject(string projectId) => Query("project = $project", ("$project", projectId));

    internal IReadOnlyList<ProjectSkillPin> ForSkill(string skillId) => Query("skill = $skill", ("$skill", skillId));

    /// <summary>Stores or replaces the project's pin of the skill.</summary>
    internal void Set(ProjectSkillPin pin)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO skill_pins (project, skill, version, digest, set_by, set_at)
            VALUES ($project, $skill, $version, $digest, $by, $at)
            ON CONFLICT(project, skill) DO UPDATE SET version = excluded.version, digest = excluded.digest,
                set_by = excluded.set_by, set_at = excluded.set_at
            """, ("$project", pin.ProjectId), ("$skill", pin.SkillId), ("$version", pin.Version),
            ("$digest", pin.Digest), ("$by", pin.SetBy), ("$at", pin.SetAtUtc.ToString("O", CultureInfo.InvariantCulture)));
        command.ExecuteNonQuery();
    }

    /// <summary>Removes the pin; false when the project had none.</summary>
    internal bool Remove(string projectId, string skillId)
    {
        if (_path is null || !File.Exists(_path)) return false;
        using var connection = Open();
        using var command = Command(connection, "DELETE FROM skill_pins WHERE project = $project AND skill = $skill",
            ("$project", projectId), ("$skill", skillId));
        return command.ExecuteNonQuery() > 0;
    }

    private IReadOnlyList<ProjectSkillPin> Query(string where, params (string Name, string Value)[] parameters)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection,
            $"SELECT project, skill, version, digest, set_by, set_at FROM skill_pins WHERE {where} ORDER BY project, skill",
            parameters);
        using var reader = command.ExecuteReader();
        var pins = new List<ProjectSkillPin>();
        while (reader.Read())
            pins.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), DateTime.Parse(reader.GetString(5), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind)));
        return pins;
    }

    private SqliteConnection Open()
    {
        if (_path is null) throw new InvalidOperationException("Skill pins require the installation task repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
        try
        {
            connection.Open();
            using var schema = Command(connection, Schema);
            schema.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, string Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
