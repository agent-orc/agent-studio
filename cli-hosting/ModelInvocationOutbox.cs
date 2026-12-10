using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.CliHosting;

internal sealed class ModelInvocationDeliveryRejected(int status) : IOException("Model-call delivery was rejected.")
{
    internal int Status { get; } = status;
}

internal sealed class ModelInvocationOutbox(string stateRoot, string owner, Action<string> log)
{
    private static readonly int Pid = Environment.ProcessId;
    private static readonly long ProcessStart = GetProcessStart(Pid);
    private readonly Dictionary<string, DateTimeOffset> deferred = new(StringComparer.Ordinal);
    private int capacityBand;
    private readonly ModelCallOutboxDatabase database = new(stateRoot, """
        CREATE TABLE IF NOT EXISTS pending_invocation (
            owner TEXT NOT NULL, id TEXT NOT NULL, payload TEXT NOT NULL, ready INTEGER NOT NULL,
            pid INTEGER NOT NULL, process_start INTEGER NOT NULL, observed_ms INTEGER NOT NULL,
            PRIMARY KEY(owner, id)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS invocation_prompt_key (
            workspace TEXT PRIMARY KEY, secret BLOB NOT NULL
        ) WITHOUT ROWID;
        """);

    internal byte[] WorkspaceKey(string workspace)
    {
        using var db = database.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO invocation_prompt_key(workspace, secret) VALUES ($workspace, $secret)
            ON CONFLICT DO NOTHING;
            SELECT secret FROM invocation_prompt_key WHERE workspace = $workspace;
            """;
        command.Parameters.AddWithValue("$workspace", workspace);
        command.Parameters.AddWithValue("$secret", RandomNumberGenerator.GetBytes(32));
        return (byte[])command.ExecuteScalar()!;
    }

    internal void Save<T>(string id, ModelInvocationUsage usage, bool ready, Func<ModelInvocationUsage, T> envelope)
    {
        try
        {
            using var db = database.Open();
            using var tx = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            var bytes = ModelCallOutboxDatabase.UsedBytes(db, tx);
            var band = bytes >= ModelCallOutboxDatabase.VolumeLimit * 9 / 10 ? 90 : bytes >= ModelCallOutboxDatabase.VolumeLimit * 7 / 10 ? 70 : 0;
            if (band > capacityBand) log($"Model-call outbox reached {band}% capacity.");
            capacityBand = band;
            if (bytes >= ModelCallOutboxDatabase.VolumeLimit) throw new IOException("Model-call outbox capacity exhausted.");
            if (bytes >= ModelCallOutboxDatabase.VolumeLimit - ModelCallOutboxDatabase.GapReserve)
            {
                log("Model-call outbox is using its coverage gap reserve.");
                usage = usage with { Receipt = null, Responses = [] };
            }

            command.CommandText = """
                INSERT INTO pending_invocation(owner, id, payload, ready, pid, process_start, observed_ms)
                VALUES ($owner, $id, $payload, $ready, $pid, $started, $observed)
                ON CONFLICT(owner, id) DO UPDATE SET payload = excluded.payload, ready = excluded.ready,
                    observed_ms = excluded.observed_ms WHERE pending_invocation.ready = 0;
                """;
            command.Parameters.AddWithValue("$owner", owner);
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(envelope(usage)));
            command.Parameters.AddWithValue("$ready", ready);
            command.Parameters.AddWithValue("$pid", Pid);
            command.Parameters.AddWithValue("$started", ProcessStart);
            command.Parameters.AddWithValue("$observed", usage.FinishedAtMs);
            command.ExecuteNonQuery();
            tx.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            log($"Model-call coverage gap for invocation {id} ({ex.GetType().Name}).");
        }
    }

    internal async Task FlushAsync<T>(Func<T, CancellationToken, Task<OneShotLedgerAck>> send, CancellationToken ct)
    {
        if (!database.Exists) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var id in deferred.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
            deferred.Remove(id);

        var pending = new List<(string Id, string Payload)>();
        using (var db = database.Open())
        using (var query = db.CreateCommand())
        {
            query.CommandText = """
                SELECT id, payload, ready, pid, process_start FROM pending_invocation
                 WHERE owner = $owner AND id NOT IN (SELECT value FROM json_each($deferred))
                 ORDER BY observed_ms, id;
                """;
            query.Parameters.AddWithValue("$owner", owner);
            query.Parameters.AddWithValue("$deferred", JsonSerializer.Serialize(deferred.Keys));
            using var rows = query.ExecuteReader();
            while (pending.Count < 16 && rows.Read())
            {
                if (rows.GetBoolean(2) || GetProcessStart(rows.GetInt32(3)) != rows.GetInt64(4))
                    pending.Add((rows.GetString(0), rows.GetString(1)));
            }
        }
        foreach (var (id, payload) in pending)
        {
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            OneShotLedgerAck ack;
            try { ack = await send(JsonSerializer.Deserialize<T>(payload)!, deadline.Token); }
            catch (ModelInvocationDeliveryRejected ex)
            {
                deferred[id] = now.AddMinutes(5);
                log($"Model-call invocation {id} rejected with status {ex.Status}. Retained for retry.");
                continue;
            }
            if (ack.Disposition is not ("committed" or "replayed" or "quarantined"))
                throw new InvalidDataException("Unknown model-call acknowledgement.");
            if (ack.Disposition == "quarantined") log($"Model-call invocation {id} was quarantined.");
            using var db = database.Open();
            using var delete = db.CreateCommand();
            delete.CommandText = "DELETE FROM pending_invocation WHERE owner = $owner AND id = $id AND payload = $payload;";
            delete.Parameters.AddWithValue("$owner", owner);
            delete.Parameters.AddWithValue("$id", id);
            delete.Parameters.AddWithValue("$payload", payload);
            delete.ExecuteNonQuery();
        }
    }

    private static long GetProcessStart(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return -1;
        }
    }
}


internal sealed class ModelCallOutboxDatabase(string stateRoot, string schemaSql)
{
    internal const long VolumeLimit = 2_000_000_000;
    internal const long GapReserve = 8_000_000;
    private readonly string directory = Path.Combine(stateRoot, "model-call-outbox");
    private readonly string path = Path.Combine(stateRoot, "model-call-outbox", "codex.sqlite");
    private volatile bool initialized;

    internal bool Exists => File.Exists(path);

    internal SqliteConnection Open()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            DefaultTimeout = 2,
        }.ToString());
        try
        {
            db.Open();
            using var command = db.CreateCommand();
            if (!initialized)
            {
                command.CommandText = "PRAGMA journal_mode = WAL; " + schemaSql;
                command.ExecuteNonQuery();
                initialized = true;
            }
            command.CommandText = "PRAGMA synchronous = FULL;";
            command.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    internal static long UsedBytes(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT (page_count - freelist_count) * page_size
              FROM pragma_page_count(), pragma_freelist_count(), pragma_page_size();
            """;
        return (long)command.ExecuteScalar()!;
    }
}
