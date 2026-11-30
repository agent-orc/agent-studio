using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Pipeline;

internal sealed record RemoteGateRunRecord(
    string RunId, string Host, string Root, DateTimeOffset StartedAtUtc,
    string OwnerProcessInstance, string InstallationId,
    int OwnerProcessId = 0, long OwnerProcessStartTicks = 0,
    string? Project = null, string? WatchPath = null, DateTimeOffset? RetainUntil = null);

/// <summary>Durable ownership ledger for SSH workers that can outlive Studio.</summary>
internal sealed class RemoteGateRunRegistry
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Locks = new();
    private static readonly string CurrentProcessInstance = Guid.NewGuid().ToString("N");
    private readonly string _root;
    private readonly TimeProvider _time;
    private readonly bool _disabled;
    internal string InstallationId { get; }
    internal string ProcessInstance { get; }
    internal int ProcessId { get; }
    internal long ProcessStartTicks { get; }

    internal RemoteGateRunRegistry(string root, TimeProvider time, string? installationId = null,
        string? processInstance = null, int? processId = null, long? processStartTicks = null)
    {
        _root = root;
        _time = time;
        Directory.CreateDirectory(root);
        InstallationId = installationId ?? LoadOrCreateInstallationId(root);
        ProcessInstance = processInstance ?? CurrentProcessInstance;
        using var process = Process.GetCurrentProcess();
        ProcessId = processId ?? process.Id;
        ProcessStartTicks = processStartTicks ?? process.StartTime.ToUniversalTime().Ticks;
    }

    private RemoteGateRunRegistry(TimeProvider time)
    {
        _root = string.Empty;
        _time = time;
        _disabled = true;
        InstallationId = Guid.NewGuid().ToString("N");
        ProcessInstance = CurrentProcessInstance;
    }

    internal static RemoteGateRunRegistry Disabled(TimeProvider time) => new(time);

    internal RemoteGateRunRecord Record(string runId, string host, string remoteRoot,
        string? project = null, string? watchPath = null, DateTimeOffset? retainUntil = null)
    {
        var record = new RemoteGateRunRecord(runId, host, remoteRoot, _time.GetUtcNow(),
            ProcessInstance, InstallationId, ProcessId, ProcessStartTicks, project, watchPath, retainUntil);
        if (!_disabled) Write(record);
        return record;
    }

    internal IReadOnlyList<RemoteGateRunRecord> ReadAll()
    {
        if (_disabled) return [];
        lock (Locks.GetOrAdd(_root, _ => new object()))
        {
            if (!Directory.Exists(_root)) return [];
            var records = new List<RemoteGateRunRecord>();
            foreach (var path in Directory.EnumerateFiles(_root, "*.json"))
            {
                try
                {
                    var record = JsonSerializer.Deserialize<RemoteGateRunRecord>(File.ReadAllText(path));
                    if (record is not null && RemoteGateTransport.IsRunFolderName(record.RunId))
                        records.Add(record);
                }
                catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
                {
                    AgentStudio.Diagnostics.SilentCatch.Note(exception, "remote gate run registry read");
                }
            }
            return records;
        }
    }

    internal void ReleaseHandoff(string runId)
    {
        if (_disabled) return;
        lock (Locks.GetOrAdd(_root, _ => new object()))
        {
            var path = Path.Combine(_root, runId + ".json");
            if (!File.Exists(path)) return;
            var record = JsonSerializer.Deserialize<RemoteGateRunRecord>(File.ReadAllText(path));
            if (record is { RetainUntil: not null } && record.InstallationId == InstallationId)
                Write(record with { RetainUntil = null });
        }
    }

    internal void Remove(string runId)
    {
        if (_disabled) return;
        lock (Locks.GetOrAdd(_root, _ => new object()))
        {
            var path = Path.Combine(_root, runId + ".json");
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private void Write(RemoteGateRunRecord record)
    {
        lock (Locks.GetOrAdd(_root, _ => new object()))
        {
            var path = Path.Combine(_root, record.RunId + ".json");
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(record));
            File.Move(temporary, path, overwrite: true);
        }
    }

    private static string LoadOrCreateInstallationId(string root)
    {
        var path = Path.Combine(root, "installation-id");
        lock (Locks.GetOrAdd(path, _ => new object()))
        {
            // File.Move does not provide a cross-process compare-and-publish
            // operation on every platform. Serialize publishers by location.
            var mutexName = "AgentStudio.RemoteGate." + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));
            using var mutex = new Mutex(false, mutexName);
            try { mutex.WaitOne(); }
            catch (AbandonedMutexException exception)
            {
                AgentStudio.Diagnostics.SilentCatch.Note(exception, "remote gate installation id publisher exited");
            }
            try
            {
                return LoadOrCreateInstallationIdUnderLock(path);
            }
            finally { mutex.ReleaseMutex(); }
        }
    }

    private static string LoadOrCreateInstallationIdUnderLock(string path)
    {
        if (File.Exists(path))
            return ReadInstallationId(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(Guid.NewGuid().ToString("N"));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, path); }
            catch (IOException exception) when (File.Exists(path))
            {
                // Another process published first. Never replace its id.
                AgentStudio.Diagnostics.SilentCatch.Note(exception, "remote gate installation id published by another process");
            }
            return ReadInstallationId(path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string ReadInstallationId(string path)
    {
        var id = File.ReadAllText(path).Trim();
        if (id.Length is >= 16 and <= 64 && id.All(Uri.IsHexDigit)) return id;
        throw new InvalidDataException("Remote gate installation id is invalid: " + path);
    }
}

internal sealed class RemoteGateOrphanSweepService(RemoteGateTransport transport,
    ShardedRemoteGateTransport sharded,
    ILogger<RemoteGateOrphanSweepService> logger, TimeProvider time) : BackgroundService
{
    internal async Task SweepAsync(CancellationToken ct)
    {
        try { await transport.CancelOrphanedRunsAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) { logger.LogWarning(exception, "remote_gate_orphan_sweep_failed host=primary"); }
        try { await sharded.CancelOrphanedRunsAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception) { logger.LogWarning(exception, "remote_gate_orphan_sweep_failed host=shard"); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await SweepAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await SweepAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { logger.LogWarning(exception, "remote_gate_orphan_sweep_failed"); }
        }
    }
}
