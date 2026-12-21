using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AgentStudio.DecisionRecords;

/// <summary>A version whose content the Studio database keeps, with its sequential number per object.</summary>
public sealed record StudioKeptVersion(string Kind, string Id, string Version, int Number, DateTime AtUtc, string? Content);

internal sealed record StudioVersionMaterial(StudioDecisionVersion Entry, string? Content);

/// <summary>
/// AGT-4975: the version set of every run and the versions of database objects. Both live
/// in the Studio API's own database beside the decision records; only the Studio API reads
/// them. A separate file lets a team member settings save record its revision while a
/// decision transaction (for example an undo) holds the decision database.
/// </summary>
public sealed partial class StudioDecisionStore
{
    private readonly string? _versionsPath = string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
        : Path.Combine(configuration["TaskRepository"]!, ".metadata", "decision-versions.sqlite");

    private const string VersionSchema = """
        CREATE TABLE IF NOT EXISTS run_versions (
            run TEXT PRIMARY KEY, started_at TEXT NOT NULL, body TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS coding_inputs (
            run TEXT PRIMARY KEY, body TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS object_versions (
            kind TEXT NOT NULL, id TEXT NOT NULL, version TEXT NOT NULL, number INTEGER NOT NULL,
            digest TEXT, at TEXT NOT NULL, content TEXT, PRIMARY KEY(kind, id, version)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS object_changes (
            seq INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, id TEXT NOT NULL, version TEXT NOT NULL,
            before TEXT, at TEXT NOT NULL, actor TEXT NOT NULL, revert INTEGER NOT NULL DEFAULT 0,
            recorded INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS object_changes_pending ON object_changes (recorded, seq);
        CREATE TABLE IF NOT EXISTS object_heads (
            kind TEXT NOT NULL, id TEXT NOT NULL, version TEXT NOT NULL, PRIMARY KEY(kind, id)
        ) WITHOUT ROWID;
        """;

    internal StudioVersionCapture? Capture => capture;

    /// <summary>
    /// Stores the versions a run knows when it starts. A repeated start after a restart keeps
    /// the first capture, so a team version published later never enters this run (E33).
    /// </summary>
    internal void StartRun(string run, IEnumerable<StudioDecisionVersion> versions, DateTime at,
        IReadOnlyList<StudioVersionMaterial>? materials = null, StudioCodingInput? codingInput = null)
    {
        if (_versionsPath is null) return;
        using var connection = OpenVersions();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var insert = Command(connection, transaction, """
            INSERT INTO run_versions (run, started_at, body) VALUES ($run, $at, $body)
            ON CONFLICT(run) DO NOTHING
            """, ("$run", run), ("$at", at.ToString("O", CultureInfo.InvariantCulture)),
            ("$body", Serialize(StudioVersionIdentity.Union(versions))));
        if (insert.ExecuteNonQuery() == 0) return;
        // A selected bundle and its run receipt commit together. A failed
        // content write rolls back the receipt and every kept bundle entry.
        foreach (var material in materials ?? [])
            if (material.Content is { } content)
                InsertVersion(connection, transaction, material.Entry.Kind, material.Entry.Id,
                    material.Entry.Version, null, at, content);
        if (codingInput is not null)
        {
            var body = Serialize(codingInput);
            if (System.Text.Encoding.UTF8.GetByteCount(body) >= 16 * 1024)
                throw new InvalidOperationException("Coding input references exceed the 16 KB limit.");
            using var input = Command(connection, transaction,
                "INSERT INTO coding_inputs (run, body) VALUES ($run, $body)", ("$run", run), ("$body", body));
            input.ExecuteNonQuery();
        }
        KeepRules(connection, transaction, versions, at);
        IndexReads(connection, transaction, run, versions, at);
        transaction.Commit();
        DrainChanges();
    }

    /// <summary>
    /// AGT-4976: rules for agents are watched, and a run's set is where their revisions are
    /// first read. A new revision is kept (without content) so it writes one change record.
    /// </summary>
    private void KeepRules(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<StudioDecisionVersion> versions, DateTime at)
    {
        foreach (var rule in versions.Where(entry => entry.Kind == StudioVersionKinds.Rule).Distinct())
        {
            using var known = Command(connection, transaction,
                "SELECT 1 FROM object_versions WHERE kind = $kind AND id = $id AND version = $version",
                ("$kind", rule.Kind), ("$id", rule.Id), ("$version", rule.Version));
            if (known.ExecuteScalar() is null)
                InsertVersion(connection, transaction, rule.Kind, rule.Id, rule.Version, null, at, null);
        }
    }

    /// <summary>Adds the revisions of sources a run read and the model settings it used as it proceeds.</summary>
    internal void AddRunVersions(string run, IEnumerable<StudioDecisionVersion> versions)
    {
        if (_versionsPath is null) return;
        using var connection = OpenVersions();
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            AddRunVersions(connection, transaction, run, versions.ToArray());
            transaction.Commit();
        }
        DrainChanges();
    }

    public IReadOnlyList<StudioDecisionVersion> RunVersions(string run)
    {
        if (_versionsPath is null || !File.Exists(_versionsPath)) return [];
        using var connection = OpenVersions();
        return RunVersions(connection, null, run) ?? [];
    }

    public StudioCodingInput? CodingInput(string run)
    {
        if (_versionsPath is null || !File.Exists(_versionsPath)) return null;
        using var connection = OpenVersions();
        using var query = Command(connection, null, "SELECT body FROM coding_inputs WHERE run = $run", ("$run", run));
        return query.ExecuteScalar() is string body ? JsonSerializer.Deserialize<StudioCodingInput>(body, Json) : null;
    }

    // Remote preparation resolves the checkout after the claim. Fill its base once, under the launch lease.
    internal void SetCodingBase(string run, string baseCommit)
    {
        if (_versionsPath is null || !File.Exists(_versionsPath)) return;
        using var connection = OpenVersions();
        using var update = Command(connection, null, """
            UPDATE coding_inputs SET body = json_set(body, '$.baseCommit', $base)
            WHERE run = $run AND json_extract(body, '$.baseCommit') IS NULL
                AND length(CAST(json_set(body, '$.baseCommit', $base) AS BLOB)) < 16384
            """, ("$run", run), ("$base", baseCommit));
        update.ExecuteNonQuery();
    }

    private static IReadOnlyList<StudioDecisionVersion>? RunVersions(SqliteConnection connection,
        SqliteTransaction? transaction, string run)
    {
        using var query = Command(connection, transaction, "SELECT body FROM run_versions WHERE run = $run", ("$run", run));
        return query.ExecuteScalar() is string body
            ? JsonSerializer.Deserialize<StudioDecisionVersion[]>(body, Json) : null;
    }

    private IReadOnlyList<StudioDecisionVersion> AddRunVersions(SqliteConnection connection,
        SqliteTransaction transaction, string run, IReadOnlyList<StudioDecisionVersion> added)
    {
        KeepRules(connection, transaction, added, DateTime.UtcNow);
        IndexReads(connection, transaction, run, added, DateTime.UtcNow);
        var current = RunVersions(connection, transaction, run);
        var merged = StudioVersionIdentity.Union(current, added);
        if (current is not null && merged.Count == current.Count) return current;
        using var upsert = Command(connection, transaction, """
            INSERT INTO run_versions (run, started_at, body) VALUES ($run, $at, $body)
            ON CONFLICT(run) DO UPDATE SET body = excluded.body
            """, ("$run", run), ("$at", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            ("$body", Serialize(merged)));
        upsert.ExecuteNonQuery();
        return merged;
    }

    /// <summary>
    /// Keeps the content of one version of a database object. The first capture wins and
    /// gets the next sequential number of that object.
    /// </summary>
    /// <param name="current">The caller read this version as the object's current one (AGT-4976),
    /// so an already kept version becoming current again is a change, for example a revert.</param>
    internal void KeepVersion(string kind, string id, string version, DateTime at, string? content, int? number = null,
        StudioChangeActor? actor = null, bool current = false)
    {
        if (_versionsPath is null) return;
        using (var connection = OpenVersions())
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            InsertVersion(connection, transaction, kind, id, version, null, at, content, number, actor, current);
            transaction.Commit();
        }
        DrainChanges();
    }

    /// <summary>
    /// The revision of database-only settings: it increases whenever the digest changes and
    /// keeps every earlier revision readable.
    /// </summary>
    internal int Revision(string kind, string id, string digest, DateTime at, string content, StudioChangeActor? actor = null)
    {
        if (_versionsPath is null) return 0;
        int number;
        using (var connection = OpenVersions())
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            using var latest = Command(connection, transaction, """
                SELECT number, digest FROM object_versions WHERE kind = $kind AND id = $id ORDER BY number DESC LIMIT 1
                """, ("$kind", kind), ("$id", id));
            using (var reader = latest.ExecuteReader())
            {
                if (reader.Read() && !reader.IsDBNull(1) && reader.GetString(1) == digest)
                    return reader.GetInt32(0);
            }
            number = InsertVersion(connection, transaction, kind, id, null, digest, at, content, actor: actor);
            transaction.Commit();
        }
        DrainChanges();
        return number;
    }

    /// <summary>
    /// A repository file passes its number in the file's commit history; a database object
    /// takes the next number of that object.
    /// </summary>
    private int InsertVersion(SqliteConnection connection, SqliteTransaction transaction, string kind, string id,
        string? version, string? digest, DateTime at, string? content, int? known = null, StudioChangeActor? actor = null,
        bool current = false)
    {
        using var next = Command(connection, transaction,
            "SELECT COALESCE(MAX(number), 0) + 1 FROM object_versions WHERE kind = $kind AND id = $id",
            ("$kind", kind), ("$id", id));
        var number = known ?? Convert.ToInt32(next.ExecuteScalar(), CultureInfo.InvariantCulture);
        using var insert = Command(connection, transaction, """
            INSERT INTO object_versions (kind, id, version, number, digest, at, content)
            VALUES ($kind, $id, $version, $number, $digest, $at, $content)
            ON CONFLICT(kind, id, version) DO NOTHING
            """, ("$kind", kind), ("$id", id), ("$version", version ?? number.ToString(CultureInfo.InvariantCulture)),
            ("$number", number), ("$digest", digest), ("$at", at.ToString("O", CultureInfo.InvariantCulture)),
            ("$content", content));
        var inserted = insert.ExecuteNonQuery() == 1;
        if (!inserted && content is not null)
        {
            // Earlier captures could retain an identity before its text was
            // available. Fill that gap without rewriting retained content or
            // manufacturing another change record.
            using var backfill = Command(connection, transaction, """
                UPDATE object_versions SET content = $content
                WHERE kind = $kind AND id = $id AND version = $version AND content IS NULL
                """, ("$kind", kind), ("$id", id),
                ("$version", version ?? number.ToString(CultureInfo.InvariantCulture)), ("$content", content));
            backfill.ExecuteNonQuery();
        }
        QueueChange(connection, transaction, kind, id, version ?? number.ToString(CultureInfo.InvariantCulture), number,
            at, inserted, actor, current);
        return number;
    }

    public StudioKeptVersion? KeptVersion(string kind, string id, string version) =>
        KeptVersions(kind, id, version).SingleOrDefault();

    public IReadOnlyList<StudioKeptVersion> KeptVersions(string kind, string id) => KeptVersions(kind, id, null);

    /// <summary>The numbers of every kept version of one kind, by object id and version, read without content in one query.</summary>
    public IReadOnlyDictionary<(string Id, string Version), int> KeptVersionNumbers(string kind)
    {
        var numbers = new Dictionary<(string Id, string Version), int>();
        if (_versionsPath is null || !File.Exists(_versionsPath)) return numbers;
        using var connection = OpenVersions();
        using var query = Command(connection, null, "SELECT id, version, number FROM object_versions WHERE kind = $kind",
            ("$kind", kind));
        using var reader = query.ExecuteReader();
        while (reader.Read())
            numbers[(reader.GetString(0), reader.GetString(1))] = reader.GetInt32(2);
        return numbers;
    }

    private IReadOnlyList<StudioKeptVersion> KeptVersions(string kind, string id, string? version)
    {
        if (_versionsPath is null || !File.Exists(_versionsPath)) return [];
        using var connection = OpenVersions();
        using var query = Command(connection, null, """
            SELECT version, number, at, content FROM object_versions
            WHERE kind = $kind AND id = $id AND ($version IS NULL OR version = $version) ORDER BY number
            """, ("$kind", kind), ("$id", id), ("$version", version));
        using var reader = query.ExecuteReader();
        var rows = new List<StudioKeptVersion>();
        while (reader.Read())
            rows.Add(new(kind, id, reader.GetString(0), reader.GetInt32(1),
                DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    /// <summary>
    /// Owner decisions carry no run: they get the team version current at the owner's action
    /// and the platform. Read before the write transaction so no data repository lock is
    /// taken while the decision database is locked.
    /// </summary>
    private IReadOnlyList<StudioDecisionVersion> OwnerVersions(StudioDecisionStep step, string? project) =>
        capture is not null && step.Deciders.Any(decider => decider.Kind == "owner" && decider.RunId is null)
            ? capture.Owner(ProjectKey(project)) : [];

    private SqliteConnection OpenVersions()
    {
        if (_versionsPath is null) throw new InvalidOperationException("Version sets require the installation task repository.");
        Directory.CreateDirectory(Path.GetDirectoryName(_versionsPath)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _versionsPath }.ToString());
        try
        {
            connection.Open();
            using var schema = Command(connection, null, VersionSchema + ImpactSchema);
            schema.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private string? StoredProject(string id)
    {
        if (_path is null || !File.Exists(_path)) return null;
        using var connection = Open();
        using var query = Command(connection, null, "SELECT project FROM decisions WHERE id = $id", ("$id", id));
        return query.ExecuteScalar() as string;
    }

    /// <summary>
    /// Fills the decision's versions with the union of the sets of the runs whose decider
    /// entries this step records. Each run first stores the sources it read and the model it
    /// used, so the set is complete before the decision consumes it. The team version is
    /// never looked up again here.
    /// </summary>
    private void MergeStepVersions(SqliteConnection connection, SqliteTransaction transaction, string id,
        StudioDecisionStep step, IReadOnlyList<StudioDecisionVersion> extra)
    {
        var contributed = new List<StudioDecisionVersion>(extra);
        var runs = step.Deciders.Where(decider => decider.RunId is { Length: > 0 }).ToArray();
        if (runs.Length > 0 && _versionsPath is not null)
        {
            // The run sets commit first: what a run read and used belongs to the run either way.
            using var versions = OpenVersions();
            using var write = versions.BeginTransaction(deferred: false);
            foreach (var decider in runs)
            {
                var current = RunVersions(versions, write, decider.RunId!) ?? [];
                var used = (decider.ReadSources ?? []).Select(StudioVersionIdentity.FromSource).OfType<StudioDecisionVersion>().ToList();
                if (StudioVersionIdentity.FromDecider(decider) is { } model
                    && !current.Any(entry => entry.Kind == StudioVersionKinds.Model && entry.Id == model.Id))
                    used.Add(model);
                contributed.AddRange(AddRunVersions(versions, write, decider.RunId!, used));
            }
            write.Commit();
        }
        if (contributed.Count == 0) return;
        using var read = Command(connection, transaction, "SELECT versions FROM decisions WHERE id = $id", ("$id", id));
        var existing = read.ExecuteScalar() is string body
            ? JsonSerializer.Deserialize<StudioDecisionVersion[]>(body, Json) ?? [] : [];
        var merged = StudioVersionIdentity.Union(existing, contributed);
        if (merged.Count == existing.Length) return;
        using var update = Command(connection, transaction, "UPDATE decisions SET versions = $versions WHERE id = $id",
            ("$id", id), ("$versions", Serialize(merged)));
        update.ExecuteNonQuery();
    }
}
