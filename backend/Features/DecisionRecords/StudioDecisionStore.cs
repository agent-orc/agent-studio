using System.Globalization;
using System.Text.Json;
using AgentStudio.Registry;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>Installation-owned decision identities and immutable timeline entries.</summary>
public sealed partial class StudioDecisionStore(IConfiguration configuration, ProjectRegistry projects,
    StudioVersionCapture? capture = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _path = string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
        : Path.Combine(configuration["TaskRepository"]!, ".metadata", "decision-records.sqlite");

    // An immediate transaction serializes allocation and source deduplication
    // across service instances and processes sharing the installation.
    internal string? Create(string source, string? project, string question, IReadOnlyList<StudioDecisionOption> options,
        StudioDecisionPlaces places, StudioDecisionStep step, Func<string, bool>? link = null,
        IReadOnlyList<StudioDecisionVersion>? versions = null, string? operation = null)
    {
        var owner = OwnerVersions(step, project);
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var id = Write(connection, transaction, new(source, project, question, options, places, step, operation), versions, owner)!;
        if (link is not null && !link(id)) return null;
        transaction.Commit();
        return id;
    }

    internal bool WriteAll(IReadOnlyList<StudioDecisionWrite> writes, Func<bool> link)
    {
        if (writes.Count == 0) return link();
        var owners = writes.Select(write => OwnerVersions(write.Step, write.Project)).ToArray();
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        for (var index = 0; index < writes.Count; index++) Write(connection, transaction, writes[index], owner: owners[index]);
        if (!link()) return false;
        transaction.Commit();
        return true;
    }

    internal string? FindId(string source)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        return FindId(connection, null, source);
    }

    private static string? FindId(SqliteConnection connection, SqliteTransaction? transaction, string source)
    {
        using var existing = Command(connection, transaction, "SELECT id FROM decisions WHERE source = $source",
            ("$source", source));
        return existing.ExecuteScalar() as string;
    }

    private string? Write(SqliteConnection connection, SqliteTransaction transaction, StudioDecisionWrite write,
        IReadOnlyList<StudioDecisionVersion>? versions = null, IReadOnlyList<StudioDecisionVersion>? owner = null)
    {
        var (source, project, question, options, places, step, operation, existingOnly) = write;
        var id = FindId(connection, transaction, source);
        if (id is null && existingOnly) return null;
        if (id is null)
        {
            var registered = ResolveProject(project);
            var scope = registered?.ShortCode ?? (string.IsNullOrWhiteSpace(project) ? "INST" : ProjectPrefix(project));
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
            AddStep(connection, transaction, id, operation ?? "created", step, owner);
            Claim(connection, transaction, id, step);
            if (step.Kind is StudioChanges.Kind or StudioChanges.TeamChangeKind)
                QueueWatch(connection, transaction, id, StudioChangeWatch.ChangeEvent, step.AtUtc);
        }
        else if (operation is not null)
        {
            AddGoalPlaces(connection, transaction, id, places.GoalKeys);
            AddStep(connection, transaction, id, operation, step, owner);
        }
        return id;
    }

    internal bool Append(string id, string operation, StudioDecisionStep step, Func<string, bool>? link = null,
        string? linkedCard = null, IReadOnlyList<string>? teamMembers = null, BriefHoldReview? hold = null,
        IReadOnlyList<string>? goalKeys = null)
    {
        var owner = capture is null ? [] : OwnerVersions(step, StoredProject(id));
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (step.TeamDecision is { } team && TeamFlowFinished(connection, transaction, id, team.Flow)) return false;
        if (linkedCard is not null)
        {
            using var card = Command(connection, transaction, """
                UPDATE decisions SET places = json_insert(places, '$.cardKeys[#]', $card)
                WHERE id = $id AND NOT EXISTS (
                    SELECT 1 FROM json_each(places, '$.cardKeys') WHERE value = $card COLLATE NOCASE)
                """, ("$id", id), ("$card", linkedCard));
            card.ExecuteNonQuery();
        }
        AddMemberPlaces(connection, transaction, id, teamMembers ?? []);
        AddGoalPlaces(connection, transaction, id, goalKeys ?? []);
        AddStep(connection, transaction, id, operation, step, owner);
        if (hold is not null) QueueBriefHold(connection, transaction, id, hold);
        if (link is not null && !link(id)) return false;
        transaction.Commit();
        return true;
    }

    private static void AddGoalPlaces(SqliteConnection connection, SqliteTransaction transaction, string id,
        IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            using var command = Command(connection, transaction, """
                UPDATE decisions SET places = json_set(places, '$.goalKeys',
                    json_insert(COALESCE(json_extract(places, '$.goalKeys'), '[]'), '$[#]', $goal))
                WHERE id = $id AND NOT EXISTS (
                    SELECT 1 FROM json_each(places, '$.goalKeys') WHERE value = $goal)
                """, ("$id", id), ("$goal", key));
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<StudioDecisionRecord> ListGoal(string project, string key) =>
        ReadWhere("""
            (d.project = $project OR d.project IS NULL)
            AND EXISTS (SELECT 1 FROM json_each(d.places, '$.goalKeys') WHERE value = $key)
            """, key, project: ProjectKey(project))
            .OrderByDescending(record => record.EffectiveStep.AtUtc).ToArray();

    internal void ResolveOpen(string id, StudioDecisionStep step)
    {
        var owner = capture is null ? [] : OwnerVersions(step, StoredProject(id));
        using var writing = Writing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var open = Command(connection, transaction, """
            SELECT id, sequence FROM (
                SELECT id, sequence, body FROM decision_steps
                WHERE id = (SELECT id FROM decisions WHERE id = $id)
                ORDER BY sequence DESC LIMIT 1
            ) WHERE json_extract(body, '$.status') = 'open'
            """, ("$id", id));
        long sequence;
        using (var reader = open.ExecuteReader())
        {
            if (!reader.Read()) return;
            id = reader.GetString(0);
            sequence = reader.GetInt64(1);
        }
        AddStep(connection, transaction, id, "resolve:" + sequence.ToString(CultureInfo.InvariantCulture), step, owner);
        transaction.Commit();
    }

    public StudioDecisionRecord? Read(string id) =>
        ReadWhere("d.id = $key COLLATE NOCASE", id).SingleOrDefault();

    internal string? ProjectForStorage(string path) => projects.FindByStorageLocation(path)?.Id;

    internal string? ProjectKey(string? project) => ResolveProject(project)?.Id ?? project;

    private ProjectRecord? ResolveProject(string? project) =>
        projects.FindByIdOrDisplayName(project) ?? projects.FindByShortCode(project);

    public IReadOnlyList<StudioDecisionRecord> List(string kind, string key, string? entryId = null, string? project = null)
    {
        if (kind == "dossier")
            return ReadWhere("""
                ($project IS NULL OR d.project = $project) AND EXISTS (
                    SELECT 1 FROM json_each(d.places, '$.dossierEntries')
                    WHERE json_extract(value, '$.path') = $key
                    AND ($entry IS NULL OR json_extract(value, '$.entryId') = $entry))
                """, key, entryId: entryId, project: ProjectKey(project));
        return kind switch
        {
            "card" => ReadWhere("EXISTS (SELECT 1 FROM json_each(d.places, '$.cardKeys') WHERE value = $key COLLATE NOCASE)", key),
            "document" => ReadWhere("EXISTS (SELECT 1 FROM json_each(d.places, '$.documentPaths') WHERE value = $key)", key),
            "team-member" => ReadWhere("""
                EXISTS (SELECT 1 FROM json_each(d.places, '$.teamMemberIds') WHERE value = $key)
                OR EXISTS (SELECT 1 FROM decision_lessons l
                    JOIN decision_steps s ON s.sequence = l.sequence WHERE s.id = d.id AND l.member = $key)
                """, key),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    internal IReadOnlyList<StudioDecisionRecord> ListCardExceptSourcePrefix(string key, string excludedSourcePrefix)
        => ReadWhere("""
            EXISTS (SELECT 1 FROM json_each(d.places, '$.cardKeys') WHERE value = $key COLLATE NOCASE)
            AND substr(d.source, 1, length($excludedSourcePrefix)) != $excludedSourcePrefix
            """, key, excludedSourcePrefix: excludedSourcePrefix);

    internal IReadOnlyList<StudioDecisionRecord> OpenDesignDecisions() =>
        ReadWhere("""
            d.source LIKE $key AND (SELECT json_extract(s.body, '$.status') FROM decision_steps s
                WHERE s.id = d.id ORDER BY sequence DESC LIMIT 1) = 'open'
            """, "design.%");

    internal IReadOnlyList<StudioDecisionRecord> PendingCardAcceptances() =>
        ReadWhere("""
            $key = '' AND EXISTS (SELECT 1 FROM decision_steps s WHERE s.id = d.id
                AND json_type(s.body, '$.acceptanceGrounds') = 'object')
            AND NOT EXISTS (SELECT 1 FROM decision_steps s WHERE s.id = d.id
                AND json_extract(s.body, '$.kind') IN ('acceptance-applied', 'acceptance-human-outcome', 'acceptance-superseded'))
            """, "");

    internal IReadOnlyList<StudioDecisionRecord> ListCiting(string kind, string key, string? project) =>
        ReadWhere("""
            EXISTS (SELECT 1 FROM decision_citations c WHERE c.id = d.id
                AND c.kind = $kind AND c.source = $key AND c.project = $project)
            """, key, project: ProjectKey(project) ?? "", sourceKind: kind);

    private IReadOnlyList<StudioDecisionRecord> ReadWhere(string filter, string key,
        string? entryId = null, string? project = null, string? sourceKind = null, string? excludedSourcePrefix = null)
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
        if (filter.Contains("$entry", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue("$entry", (object?)entryId ?? DBNull.Value);
        }
        if (filter.Contains("$project", StringComparison.Ordinal))
            command.Parameters.AddWithValue("$project", (object?)project ?? DBNull.Value);
        if (sourceKind is not null)
        {
            command.Parameters.AddWithValue("$kind", sourceKind);
        }
        if (excludedSourcePrefix is not null)
            command.Parameters.AddWithValue("$excludedSourcePrefix", excludedSourcePrefix);
        using var reader = command.ExecuteReader();
        var rows = new List<StudioDecisionRecord>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
                Read<StudioDecisionOption[]>(3), Read<StudioDecisionPlaces>(4), Read<StudioDecisionVersion[]>(5),
                Read<StudioDecisionStep[]>(6)));
        return rows;

        T Read<T>(int column) => JsonSerializer.Deserialize<T>(reader.GetString(column), Json)!;
    }

    internal DateTimeOffset DesignReviewDeployment(DateTimeOffset now)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var insert = Command(connection, transaction,
            "INSERT OR IGNORE INTO design_review_rollout (id, started_at) VALUES (1, $at)",
            ("$at", now.ToString("O", CultureInfo.InvariantCulture)));
        insert.ExecuteNonQuery();
        using var read = Command(connection, transaction, "SELECT started_at FROM design_review_rollout WHERE id = 1");
        var started = DateTimeOffset.Parse((string)read.ExecuteScalar()!, CultureInfo.InvariantCulture);
        transaction.Commit();
        return started;
    }

    private SqliteConnection Open()
    {
        if (_path is null) throw new InvalidOperationException("Decision records require the installation task repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var connection = PooledSqliteConnection.Open(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            ForeignKeys = true,
        }.ToString());
        try
        {
            using var schema = Command(connection, null, """
                CREATE TABLE IF NOT EXISTS skill_packages (
                    skill TEXT NOT NULL, version TEXT NOT NULL,
                    package TEXT NOT NULL, initial TEXT NOT NULL,
                    PRIMARY KEY(skill, version)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS skill_releases (
                    workspace TEXT NOT NULL, skill TEXT NOT NULL, version TEXT NOT NULL,
                    status TEXT NOT NULL, role TEXT NOT NULL, reason TEXT NOT NULL,
                    PRIMARY KEY(workspace, skill, version)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS skill_delivery_events (
                    attempt_id TEXT NOT NULL, task_key TEXT NOT NULL, project_id TEXT NOT NULL,
                    mode TEXT NOT NULL, role_id TEXT NOT NULL, skill_id TEXT NOT NULL,
                    version TEXT, digest TEXT NOT NULL, estimated_tokens INTEGER,
                    event TEXT NOT NULL, reason TEXT NOT NULL, source TEXT NOT NULL, at_utc TEXT NOT NULL,
                    PRIMARY KEY(attempt_id, skill_id, digest, event)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS skill_receipt_imports (
                    project_id TEXT NOT NULL, attempt_id TEXT NOT NULL, revision INTEGER NOT NULL,
                    PRIMARY KEY(project_id, attempt_id, revision)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS skill_delivery_lookup
                    ON skill_delivery_events(skill_id, project_id, at_utc);
                CREATE TABLE IF NOT EXISTS skill_review_findings (
                    project_id TEXT NOT NULL, task_key TEXT NOT NULL, review_attempt TEXT NOT NULL,
                    aspect TEXT NOT NULL, skill_id TEXT NOT NULL, version TEXT, digest TEXT NOT NULL,
                    section TEXT, subject TEXT NOT NULL, contract TEXT NOT NULL, violation TEXT NOT NULL,
                    evidence TEXT NOT NULL, at_utc TEXT NOT NULL,
                    PRIMARY KEY(review_attempt, aspect, skill_id, subject, contract, violation)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS skill_review_findings_lookup
                    ON skill_review_findings(skill_id, project_id, at_utc);
                CREATE TABLE IF NOT EXISTS design_review_rollout (
                    id INTEGER PRIMARY KEY CHECK(id = 1), started_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS decisions (
                    id TEXT PRIMARY KEY COLLATE NOCASE, scope TEXT NOT NULL, number INTEGER NOT NULL,
                    source TEXT NOT NULL UNIQUE, project TEXT, question TEXT NOT NULL,
                    options TEXT NOT NULL, places TEXT NOT NULL, versions TEXT NOT NULL, UNIQUE(scope, number)
                );
                CREATE TABLE IF NOT EXISTS decision_steps (
                    sequence INTEGER PRIMARY KEY, id TEXT NOT NULL REFERENCES decisions(id),
                    operation TEXT NOT NULL, body TEXT NOT NULL, UNIQUE(id, operation)
                );
                CREATE TABLE IF NOT EXISTS brief_hold_reviews (
                    id TEXT PRIMARY KEY REFERENCES decisions(id), body TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS decision_lessons (
                    member TEXT NOT NULL, sequence INTEGER NOT NULL REFERENCES decision_steps(sequence),
                    PRIMARY KEY(member, sequence)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS decision_citations (
                    kind TEXT NOT NULL, project TEXT NOT NULL, source TEXT NOT NULL,
                    id TEXT NOT NULL REFERENCES decisions(id), PRIMARY KEY(kind, project, source, id)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS team_change_intents (
                    source TEXT PRIMARY KEY, body TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS team_changes_seen (
                    id TEXT PRIMARY KEY REFERENCES decisions(id)
                );
                CREATE TABLE IF NOT EXISTS change_watch_events (
                    decision TEXT NOT NULL REFERENCES decisions(id), kind TEXT NOT NULL, queued_at TEXT NOT NULL,
                    PRIMARY KEY(decision, kind)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS change_watch_done (
                    decision TEXT NOT NULL, kind TEXT NOT NULL, team TEXT NOT NULL, outcome TEXT NOT NULL,
                    PRIMARY KEY(decision, kind, team)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS sub_app_reviews (
                    occurrence TEXT PRIMARY KEY, app TEXT NOT NULL, day TEXT NOT NULL, body TEXT NOT NULL
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS change_claims (
                    kind TEXT NOT NULL, id TEXT NOT NULL, version TEXT NOT NULL,
                    decision TEXT NOT NULL REFERENCES decisions(id), PRIMARY KEY(kind, id, version, decision)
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

    private void AddStep(SqliteConnection connection, SqliteTransaction transaction, string id,
        string operation, StudioDecisionStep step, IReadOnlyList<StudioDecisionVersion>? owner = null)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO decision_steps (id, operation, body) VALUES ($id, $operation, $body)
            ON CONFLICT(id, operation) DO NOTHING
            """, ("$id", id), ("$operation", operation), ("$body", Serialize(step)));
        if (command.ExecuteNonQuery() == 0) return;
        MergeStepVersions(connection, transaction, id, step, owner ?? []);
        foreach (var decider in step.Deciders)
        {
            var references = (decider.Citations ?? []).Where(citation => !citation.MissingFromReadList)
                .Select(citation => citation.Ref).ToHashSet(StringComparer.Ordinal);
            foreach (var source in (decider.ReadSources ?? []).Where(source => references.Contains(source.Ref)))
            {
                using var citation = Command(connection, transaction, """
                    INSERT INTO decision_citations (kind, project, source, id)
                    VALUES ($kind, $project, $source, $id) ON CONFLICT DO NOTHING
                    """, ("$kind", source.Kind), ("$project", ProjectKey(source.Project) ?? ""),
                    ("$source", source.Key ?? source.Ref), ("$id", id));
                citation.ExecuteNonQuery();
            }
        }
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
