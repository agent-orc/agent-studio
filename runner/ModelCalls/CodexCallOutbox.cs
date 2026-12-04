using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentRunner;

internal sealed record CodexCaptureRegistration(string StateRoot, string RunnerId, string HostId, string ProjectId,
    string RunId, string LeaseId, string InstanceId, long Fence, string? ReviewStepId = null,
    bool ConflictResolution = false, bool TechnicalRetry = false, string? ReviewDeliverySha = null);

internal sealed record CodexReaderState(
    string SessionsRoot, int WorkerPid, long WorkerStartMs, string? RootThread,
    Dictionary<string, CodexFileCursor> Files, CodexCaptureProgress Progress, long Sequence = 0,
    string? PendingTerminal = null);

internal sealed class CodexCallOutbox(string stateRoot)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const long VolumeLimit = 2_000_000_000;
    internal const long GapReserve = 8_000_000;
    private readonly string directory = Path.Combine(stateRoot, "model-call-outbox");
    private readonly string path = Path.Combine(stateRoot, "model-call-outbox", "codex.sqlite");
    private bool initialized;

    internal bool Exists => File.Exists(path);

    internal SqliteConnection Open()
    {
        if (!OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else
            Directory.CreateDirectory(directory);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            DefaultTimeout = 2,
        }.ToString());
        try
        {
            db.Open();
            if (!initialized)
            {
                using var schema = Command(db, null, """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE IF NOT EXISTS capture (
                        stream TEXT PRIMARY KEY, runner TEXT NOT NULL, launch_json TEXT NOT NULL,
                        reader_json TEXT NOT NULL, observed_ms INTEGER NOT NULL,
                        state TEXT NOT NULL,
                        acked_observed_ms INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE IF NOT EXISTS pending_one_shot (
                        runner TEXT NOT NULL, claim TEXT NOT NULL, payload TEXT NOT NULL, observed_ms INTEGER NOT NULL,
                        PRIMARY KEY(runner, claim)
                    ) WITHOUT ROWID;
                    CREATE TABLE IF NOT EXISTS pending_event (
                        stream TEXT NOT NULL REFERENCES capture (stream) ON DELETE CASCADE,
                        sequence INTEGER NOT NULL, event_json TEXT NOT NULL, PRIMARY KEY (stream, sequence)
                    ) WITHOUT ROWID;
                    """);
                schema.ExecuteNonQuery();
                initialized = true;
            }
            using var durability = Command(db, null, "PRAGMA synchronous = FULL;");
            durability.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal void Register(string runner, CodexCallLaunch launch, CodexReaderState reader)
    {
        using var db = Open();
        using var insert = Command(db, null, """
            INSERT INTO capture (stream, runner, launch_json, reader_json, observed_ms, state)
            VALUES ($stream, $runner, $launch, $reader, $observed, 'open');
            """, ("$stream", launch.StreamId), ("$runner", runner), ("$launch", Serialize(launch)),
            ("$reader", Serialize(reader)), ("$observed", reader.Progress.ObservedAtMs));
        insert.ExecuteNonQuery();
    }

    internal bool Save(string stream, long expectedObservation, CodexReaderState state,
        IReadOnlyList<CodexCallEvent> calls, Action<int>? capacity)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (!TryUpdateReader(db, tx, stream, expectedObservation, state)) return false;
        var bytes = UsedBytes(db, tx);
        capacity?.Invoke((int)(bytes * 100 / VolumeLimit));
        if (calls.Count > 0 && bytes >= VolumeLimit - GapReserve)
            throw new CodexOutboxFullException();

        using var insert = Command(db, tx, """
            INSERT INTO pending_event (stream, sequence, event_json) VALUES ($stream, $sequence, $json);
            """, ("$stream", stream), ("$sequence", 0), ("$json", ""));
        insert.Prepare();
        foreach (var call in calls)
        {
            insert.Parameters["$sequence"].Value = call.Sequence;
            insert.Parameters["$json"].Value = Serialize(call);
            insert.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    internal bool SaveCheckpoint(string stream, long expectedObservation, CodexReaderState state)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (!TryUpdateReader(db, tx, stream, expectedObservation, state)) return false;
        tx.Commit();
        return true;
    }

    private static bool TryUpdateReader(SqliteConnection db, SqliteTransaction tx, string stream,
        long expectedObservation, CodexReaderState state)
    {
        // The daemon can hold an open snapshot while the worker commits its final page.
        using var update = Command(db, tx, """
            UPDATE capture SET reader_json = $reader, observed_ms = $observed, state = $state
             WHERE stream = $stream AND state = 'open' AND observed_ms = $expected;
            """, ("$reader", Serialize(state)), ("$observed", state.Progress.ObservedAtMs),
            ("$state", state.Progress.State), ("$stream", stream), ("$expected", expectedObservation));
        return update.ExecuteNonQuery() == 1;
    }

    internal IReadOnlyList<(CodexCallLaunch Launch, CodexReaderState Reader)> OpenCaptures(string runner, bool review = false)
    {
        if (!Exists) return [];
        using var db = Open();
        using var read = Command(db, null, """
            SELECT launch_json, reader_json FROM capture WHERE runner = $runner AND state = 'open'
              AND (json_extract(launch_json, '$.reviewStepId') IS NOT NULL) = $review;
            """, ("$runner", runner), ("$review", review));
        using var rows = read.ExecuteReader();
        var captures = new List<(CodexCallLaunch, CodexReaderState)>();
        while (rows.Read()) captures.Add((Read<CodexCallLaunch>(rows.GetString(0)), Read<CodexReaderState>(rows.GetString(1))));
        return captures;
    }

    internal IReadOnlyList<string> PendingStreams(string runner, bool review = false)
    {
        if (!Exists) return [];
        using var db = Open();
        using var read = Command(db, null, """
            SELECT stream FROM capture
             WHERE runner = $runner AND (json_extract(launch_json, '$.reviewStepId') IS NOT NULL) = $review
               AND (observed_ms > acked_observed_ms OR EXISTS
                (SELECT 1 FROM pending_event p WHERE p.stream = capture.stream))
             ORDER BY acked_observed_ms, observed_ms, stream;
            """, ("$runner", runner), ("$review", review));
        using var rows = read.ExecuteReader();
        var streams = new List<string>();
        while (rows.Read()) streams.Add(rows.GetString(0));
        return streams;
    }

    internal CodexCallBatch? Batch(string stream)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var read = Command(db, tx, """
            SELECT launch_json, reader_json FROM capture WHERE stream = $stream;
            """, ("$stream", stream));
        using var row = read.ExecuteReader();
        if (!row.Read()) return null;
        var launch = Read<CodexCallLaunch>(row.GetString(0));
        var state = Read<CodexReaderState>(row.GetString(1));
        row.Close();
        using var events = Command(db, tx, """
            SELECT event_json FROM pending_event WHERE stream = $stream ORDER BY sequence LIMIT $limit;
            """, ("$stream", stream), ("$limit", CodexCallBatch.MaxEvents));
        using var rows = events.ExecuteReader();
        var calls = new List<CodexCallEvent>(CodexCallBatch.MaxEvents);
        while (rows.Read()) calls.Add(Read<CodexCallEvent>(rows.GetString(0)));
        // The final coverage state belongs to the final page of the stream.
        var progress = calls.Count > 0 && calls[^1].Sequence < state.Sequence
            ? state.Progress with { State = "open" } : state.Progress;
        return new(CodexCallBatch.CurrentVersion, launch, calls, progress);
    }

    internal void Acknowledge(CodexCallBatch batch, CodexCallAck ack)
    {
        var stream = batch.Launch.StreamId;
        if (ack.StreamId != stream || ack.ObservedAtMs != batch.Progress.ObservedAtMs
            || ack.ThroughSequence < (batch.Events.LastOrDefault()?.Sequence ?? 0))
            throw new IOException("The Task Server acknowledgement does not cover the sent Codex batch.");

        using var db = Open();
        using var tx = db.BeginTransaction();
        using var remove = Command(db, tx, """
            DELETE FROM pending_event WHERE stream = $stream AND sequence <= $through;
            UPDATE capture SET acked_observed_ms = MAX(acked_observed_ms, $observed)
             WHERE stream = $stream;
            DELETE FROM capture WHERE stream = $stream AND $final = 1 AND state != 'open'
                AND observed_ms <= acked_observed_ms AND NOT EXISTS
                (SELECT 1 FROM pending_event WHERE stream = $stream);
            """, ("$stream", stream), ("$through", batch.Events.LastOrDefault()?.Sequence ?? 0),
            ("$observed", ack.ObservedAtMs), ("$final", batch.Progress.State != "open" ? 1 : 0));
        remove.ExecuteNonQuery();
        tx.Commit();
    }

    internal static long UsedBytes(SqliteConnection db, SqliteTransaction tx)
    {
        using var usage = Command(db, tx, """
            SELECT (p.page_count - f.freelist_count) * s.page_size
                 FROM pragma_page_count p, pragma_freelist_count f, pragma_page_size s;
            """);
        return (long)usage.ExecuteScalar()!;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
        return command;
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new InvalidDataException("An outbox record is empty.");
}

internal sealed class CodexOutboxFullException : IOException;
