using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TeamMembers;

/// <summary>One stored series point: figure, team version and week (AGT-4965 Do 1).</summary>
public sealed record TeamFigurePoint(string Figure, string Team, string Version, DateOnly Week, double? Value, int Basis);

/// <summary>A figure of the monthly assessment with its trend against the previous month.</summary>
public sealed record TeamAssessmentFigure(string Figure, string Label, string Unit, double Value, double? PreviousValue, string? Direction);

/// <summary>The Organisation department's monthly assessment of one team.</summary>
public sealed record TeamAssessment(string Team, string Month, string Status, string StatusReason,
    IReadOnlyList<TeamAssessmentFigure> Figures, string Recommendation, string? Version, int? VersionNumber,
    string AuthorInstanceId, DateTime WrittenAtUtc)
{
    /// <summary>Change windows of the team's area still open 60 days after their change (AGT-4978).</summary>
    public IReadOnlyList<TeamStillMeasuring> StillMeasuring { get; init; } = [];

    /// <summary>The section "Changes this month" (AGT-4980); absent on assessments written before it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TeamMonthChanges? Changes { get; init; }
}

/// <summary>
/// The changes the Organisation department watched in the month: the count per kind, their
/// outcomes, the open revert proposals, and the notes team members wrote, looked at as a whole (E54).
/// </summary>
public sealed record TeamMonthChanges(int Total, IReadOnlyList<TeamMonthCount> Kinds, IReadOnlyList<TeamMonthCount> Outcomes,
    IReadOnlyList<TeamOpenRevert> OpenReverts, TeamMonthNotes Notes);

/// <summary>A count per change kind or per outcome; <c>Id</c> is the kind or outcome, <c>Label</c> its words.</summary>
public sealed record TeamMonthCount(string Id, string Label, int Count);

/// <summary>An open revert proposal of the team and whom it is addressed to.</summary>
public sealed record TeamOpenRevert(string DecisionId, string Question, string ChangeDecisionId, string AddresseeKind,
    string Addressee);

/// <summary>
/// Notes written by the team's members in the month, as a whole: how many, by how many members,
/// per note kind, and one line about them. <c>Available</c> is false when the notes could not be read.
/// </summary>
public sealed record TeamMonthNotes(bool Available, int Written, int Members, IReadOnlyList<TeamMonthCount> Kinds, string Summary);

/// <summary>A watched change whose effect window has not reached 14 days and 20 affected runs after 60 days.</summary>
public sealed record TeamStillMeasuring(string DecisionId, DateTime ChangedAtUtc, int AfterRuns, string Reason);

/// <summary>
/// The team archive in the installation database: weekly figure points and version totals per
/// team version, and the monthly assessments. Owner decision E37 keeps decision records and team
/// versions without limit, so nothing here expires. Event data stays in the database (E49).
/// </summary>
public sealed class TeamArchiveStore(IConfiguration configuration)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _path = string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
        : Path.Combine(configuration["TaskRepository"]!, ".metadata", "team-archive.sqlite");

    internal bool Available => _path is not null;

    /// <summary>Replaces the points and totals of one team with a fresh computation.</summary>
    internal void Replace(string team, IReadOnlyList<TeamFigurePoint> points,
        IReadOnlyDictionary<string, IReadOnlyList<TeamFigureValue>> totals, DateTime at)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        Execute(connection, transaction, "DELETE FROM figure_points WHERE team = $team", ("$team", team));
        Execute(connection, transaction, "DELETE FROM version_figures WHERE team = $team", ("$team", team));
        var stamp = at.ToString("O", CultureInfo.InvariantCulture);
        foreach (var point in points)
            Execute(connection, transaction, """
                INSERT INTO figure_points (figure, team, version, week, value, basis, computed_at)
                VALUES ($figure, $team, $version, $week, $value, $basis, $at)
                """, ("$figure", point.Figure), ("$team", team), ("$version", point.Version),
                ("$week", point.Week.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$value", point.Value),
                ("$basis", point.Basis), ("$at", stamp));
        foreach (var (version, values) in totals)
            foreach (var value in values)
                Execute(connection, transaction, """
                    INSERT INTO version_figures (figure, team, version, value, basis, computed_at)
                    VALUES ($figure, $team, $version, $value, $basis, $at)
                    """, ("$figure", value.Figure), ("$team", team), ("$version", version), ("$value", value.Value),
                    ("$basis", value.Basis), ("$at", stamp));
        transaction.Commit();
    }

    public IReadOnlyList<TeamFigurePoint> Points(string team, string? figure = null, DateOnly? from = null, DateOnly? to = null)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var query = Command(connection, null, """
            SELECT figure, version, week, value, basis FROM figure_points
            WHERE team = $team AND ($figure IS NULL OR figure = $figure)
              AND ($from IS NULL OR week >= $from) AND ($to IS NULL OR week <= $to)
            ORDER BY week, version, figure
            """, ("$team", team), ("$figure", figure),
            ("$from", from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("$to", to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        using var reader = query.ExecuteReader();
        var rows = new List<TeamFigurePoint>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), team, reader.GetString(1),
                DateOnly.ParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.GetInt32(4)));
        return rows;
    }

    /// <summary>Totals per version of one team, with the time they were computed.</summary>
    internal (IReadOnlyDictionary<string, IReadOnlyList<TeamFigureValue>> Totals, DateTime? ComputedAtUtc) Totals(string team)
    {
        var totals = new Dictionary<string, List<TeamFigureValue>>(StringComparer.Ordinal);
        if (_path is null || !File.Exists(_path)) return (new Dictionary<string, IReadOnlyList<TeamFigureValue>>(), null);
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT version, figure, value, basis, computed_at FROM version_figures WHERE team = $team", ("$team", team));
        using var reader = query.ExecuteReader();
        DateTime? computed = null;
        while (reader.Read())
        {
            if (!totals.TryGetValue(reader.GetString(0), out var values)) totals[reader.GetString(0)] = values = [];
            values.Add(new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDouble(2), reader.GetInt32(3)));
            computed ??= DateTime.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }
        return (totals.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<TeamFigureValue>)pair.Value, StringComparer.Ordinal),
            computed);
    }

    /// <summary>Writes the assessment of a month once. A repeated wake for the same month keeps the first.</summary>
    internal bool WriteAssessment(TeamAssessment assessment)
    {
        using var connection = Open();
        using var insert = Command(connection, null, """
            INSERT INTO assessments (team, month, body, written_at) VALUES ($team, $month, $body, $at)
            ON CONFLICT(team, month) DO NOTHING
            """, ("$team", assessment.Team), ("$month", assessment.Month),
            ("$body", JsonSerializer.Serialize(assessment, Json)),
            ("$at", assessment.WrittenAtUtc.ToString("O", CultureInfo.InvariantCulture)));
        return insert.ExecuteNonQuery() == 1;
    }

    internal bool HasAssessment(string team, string month)
    {
        if (_path is null || !File.Exists(_path)) return false;
        using var connection = Open();
        using var query = Command(connection, null, "SELECT 1 FROM assessments WHERE team = $team AND month = $month",
            ("$team", team), ("$month", month));
        return query.ExecuteScalar() is not null;
    }

    public IReadOnlyList<TeamAssessment> Assessments(string team)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var query = Command(connection, null,
            "SELECT body FROM assessments WHERE team = $team ORDER BY month DESC", ("$team", team));
        using var reader = query.ExecuteReader();
        var rows = new List<TeamAssessment>();
        while (reader.Read())
            rows.Add(JsonSerializer.Deserialize<TeamAssessment>(reader.GetString(0), Json)!);
        return rows;
    }

    private SqliteConnection Open()
    {
        if (_path is null) throw new InvalidOperationException("The team archive requires the installation task repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
        try
        {
            connection.Open();
            using var schema = Command(connection, null, """
                CREATE TABLE IF NOT EXISTS figure_points (
                    figure TEXT NOT NULL, team TEXT NOT NULL, version TEXT NOT NULL, week TEXT NOT NULL,
                    value REAL, basis INTEGER NOT NULL, computed_at TEXT NOT NULL,
                    PRIMARY KEY(team, version, week, figure)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS version_figures (
                    figure TEXT NOT NULL, team TEXT NOT NULL, version TEXT NOT NULL,
                    value REAL, basis INTEGER NOT NULL, computed_at TEXT NOT NULL,
                    PRIMARY KEY(team, version, figure)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS assessments (
                    team TEXT NOT NULL, month TEXT NOT NULL, body TEXT NOT NULL, written_at TEXT NOT NULL,
                    PRIMARY KEY(team, month)
                ) WITHOUT ROWID;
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

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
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
}
