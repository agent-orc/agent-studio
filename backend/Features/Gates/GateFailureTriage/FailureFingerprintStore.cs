using System.Globalization;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.Gates;

/// <summary>
/// The failure ledger of an installation without a standalone Task Server
/// (AGT-5420): one SQLite file under <c>.metadata/failure-fingerprints/</c> of
/// the task repository. Table, checks and results equal those of the Task
/// Server store, so both authorities answer a runner the same way.
/// </summary>
public sealed class FailureFingerprintStore(IConfiguration configuration, TimeProvider time)
{
    /// <summary>Events older than this are deleted when a new event is written.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private readonly string? _path = configuration["TaskRepository"] is { Length: > 0 } root
        ? Path.Combine(root, ".metadata", "failure-fingerprints", "events.sqlite") : null;

    public bool Available => _path is not null;

    /// <summary>
    /// Stores one event per report key. A repeated key with the same evidence
    /// changes nothing; the same key with other evidence is refused.
    /// </summary>
    /// <exception cref="ArgumentException">A field is empty or too long.</exception>
    /// <exception cref="FailureFingerprintConflictException">The report key names other evidence.</exception>
    public void Record(RecordFailureFingerprintRequest request)
    {
        Validate(request);
        var evidence = new[] { request.Fingerprint, request.CardKey, request.Executor, request.Source }
            .Select(value => value.Trim()).ToArray();
        var report = request.ReportKey.Trim();
        var now = time.GetUtcNow().UtcDateTime;
        using var connection = Open();
        // The transaction takes the write lock first, so two writers of one report key cannot both miss it.
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var existing = Command(connection, """
            SELECT fingerprint, card_key, executor, source
              FROM failure_fingerprint_events WHERE report_key = $report
            """, ("$report", report)))
        using (var reader = existing.ExecuteReader())
        {
            if (reader.Read())
            {
                if (evidence.Where((value, index) => !string.Equals(reader.GetString(index), value, StringComparison.Ordinal)).Any())
                    throw new FailureFingerprintConflictException();
                return;
            }
        }
        using (var insert = Command(connection, """
            INSERT INTO failure_fingerprint_events(report_key, fingerprint, seen_at, executor, card_key, source)
            VALUES ($report, $fingerprint, $seen, $executor, $card, $source)
            """, ("$report", report), ("$fingerprint", evidence[0]), ("$seen", Iso(now)),
            ("$executor", evidence[2]), ("$card", evidence[1]), ("$source", evidence[3])))
            insert.ExecuteNonQuery();
        PruneOncePerDay(connection, now);
        transaction.Commit();
    }

    /// <summary>
    /// The history per fingerprint. <paramref name="cardName"/> gives the name
    /// a stored card has for this reader; null leaves out the card and its events.
    /// </summary>
    public IReadOnlyList<FailureFingerprintHistoryDto> Read(
        string? fingerprint = null, DateTime? sinceUtc = null, Func<string, string?>? cardName = null)
    {
        if (_path is null) throw Unavailable();
        if (!File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection, """
            SELECT fingerprint, seen_at, executor, card_key
              FROM failure_fingerprint_events
             WHERE ($fingerprint IS NULL OR fingerprint = $fingerprint)
               AND ($since IS NULL OR seen_at >= $since)
             ORDER BY fingerprint, seen_at
            """,
            ("$fingerprint", string.IsNullOrWhiteSpace(fingerprint) ? DBNull.Value : fingerprint.Trim()),
            ("$since", sinceUtc is { } since ? Iso(since.ToUniversalTime()) : DBNull.Value));
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        var events = new List<(string Fingerprint, DateTime Seen, string Executor, string Card)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var stored = reader.GetString(3);
            if (!names.TryGetValue(stored, out var name))
                names[stored] = name = cardName is null ? stored : cardName(stored);
            if (name is null) continue;
            events.Add((reader.GetString(0),
                DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(2), name));
        }
        return events.GroupBy(item => item.Fingerprint, StringComparer.Ordinal)
            .Select(group => new FailureFingerprintHistoryDto(
                group.Key, group.First().Seen, group.Last().Seen, group.Count(),
                group.Select(item => item.Executor).Distinct(StringComparer.Ordinal).ToArray(),
                group.Select(item => item.Card).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
    }

    internal static void Validate(RecordFailureFingerprintRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Fingerprint) || request.Fingerprint.Length > 256
            || string.IsNullOrWhiteSpace(request.CardKey) || request.CardKey.Length > 128
            || string.IsNullOrWhiteSpace(request.Executor) || request.Executor.Length > 128
            || string.IsNullOrWhiteSpace(request.Source) || request.Source.Length > 64
            || string.IsNullOrWhiteSpace(request.ReportKey) || request.ReportKey.Length > 256)
            throw new ArgumentException("Failure fingerprint event fields must be nonempty and bounded.");
    }

    /// <summary>The day of the last clean-up is the file's <c>user_version</c>, so a restart does not repeat it.</summary>
    private static void PruneOncePerDay(SqliteConnection connection, DateTime now)
    {
        var today = DateOnly.FromDateTime(now).DayNumber;
        using var last = Command(connection, "PRAGMA user_version");
        if (Convert.ToInt32(last.ExecuteScalar(), CultureInfo.InvariantCulture) == today) return;
        using var prune = Command(connection,
            "DELETE FROM failure_fingerprint_events WHERE seen_at < $cutoff", ("$cutoff", Iso(now - Retention)));
        prune.ExecuteNonQuery();
        using var mark = Command(connection,
            "PRAGMA user_version = " + today.ToString(CultureInfo.InvariantCulture));
        mark.ExecuteNonQuery();
    }

    private static string Iso(DateTime utc) => utc.ToString("O", CultureInfo.InvariantCulture);

    private static InvalidOperationException Unavailable()
        => new("The failure fingerprint store requires the installation task repository.");

    private SqliteConnection Open()
    {
        if (_path is null) throw Unavailable();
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
                CREATE TABLE IF NOT EXISTS failure_fingerprint_events(
                    report_key TEXT PRIMARY KEY,
                    fingerprint TEXT NOT NULL,
                    seen_at TEXT NOT NULL,
                    executor TEXT NOT NULL,
                    card_key TEXT NOT NULL,
                    source TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_failure_fingerprint_events_lookup
                    ON failure_fingerprint_events(fingerprint, seen_at);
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

/// <summary>A report key was sent again with other evidence.</summary>
public sealed class FailureFingerprintConflictException()
    : InvalidOperationException("Failure fingerprint report key is bound to different evidence.");
