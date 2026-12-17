using System.Text.Json;
using System.Collections.Concurrent;

namespace AgentStudio.Projects;

public sealed record HostedVolumeSchedule(string Project, string Environment, string Volume, int? HourUtc,
    DateTimeOffset? LastAttemptAt, string? LastError, IReadOnlyList<HostedVolumeBackup> Backups)
{
    public bool CleanupPending { get; init; }
}
public sealed record HostedVolumeAudit(DateTimeOffset At, string Actor, string Action, string Environment,
    string Volume, string? BackupId, string Outcome)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
}
public sealed record HostedVolumeState(IReadOnlyList<HostedVolumeSchedule> Schedules,
    IReadOnlyList<HostedVolumeAudit> Audit);
public sealed record HostedVolumeScheduleRequest(int? HourUtc);

public static class HostedVolumeSchedulePolicy
{
    public const int MaxBackups = 14;

    public static bool IsDue(HostedVolumeSchedule schedule, DateTimeOffset now)
        => schedule.HourUtc is { } hour && now.UtcDateTime.Hour >= hour
            && schedule.LastAttemptAt?.UtcDateTime.Date != now.UtcDateTime.Date;
}

/// <summary>Studio coordination and durable schedule/audit state; the host adapter owns volume bytes.</summary>
public sealed class HostedVolumeBackupService(
    IConfiguration configuration, ProjectEnvironmentService environments,
    IHostedVolumeBackupEngine engine, TimeProvider clock, ILogger<HostedVolumeBackupService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<HostedVolumeKey, SemaphoreSlim> _volumeGates = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _scheduleReadFailures = new();
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<HostedVolumeState?> ReadAsync(string project, CancellationToken cancellationToken)
    {
        if (environments.DeclarationFiles(project) is null) return null;
        await _gate.WaitAsync(cancellationToken);
        try { return ReadState(project); }
        finally { _gate.Release(); }
    }

    /// <summary>Backup receipts are written only after the engine has archived and hashed the volume.</summary>
    internal IReadOnlyList<string> ReadDeployBackupIds(string project, string environment,
        IReadOnlyList<string> volumes, DateTime sinceUtc)
    {
        if (volumes.Count == 0) return [];
        // State is replaced atomically. Readers see either the old or the complete new receipt.
        var state = ReadState(project);
        var ids = new List<string>(volumes.Count);
        foreach (var volume in volumes)
        {
            var latest = state.Schedules.FirstOrDefault(item => item.Environment == environment && item.Volume == volume);
            var backup = latest is { LastError: null } ? latest.Backups.LastOrDefault() : null;
            if (backup is null || backup.CreatedAt.UtcDateTime < sinceUtc
                || backup.Sha256.Length != 64 || !backup.Sha256.All(char.IsAsciiHexDigit))
                return [];
            ids.Add(backup.Id);
        }
        return ids;
    }

    public async Task<HostedVolumeSchedule> SetScheduleAsync(string project, string environment, string volume,
        int? hourUtc, string actor, CancellationToken cancellationToken)
    {
        ValidateVolume(project, environment, volume);
        if (hourUtc is < 0 or > 23) throw new ArgumentOutOfRangeException(nameof(hourUtc));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = ReadState(project);
            var schedules = state.Schedules.Where(item => item.Environment != environment || item.Volume != volume).ToList();
            var previous = state.Schedules.FirstOrDefault(item => item.Environment == environment && item.Volume == volume);
            var schedule = previous is null
                ? new HostedVolumeSchedule(project, environment, volume, hourUtc, null, null, [])
                : previous with { HourUtc = hourUtc };
            schedules.Add(schedule);
            WriteState(project, state with { Schedules = schedules, Audit =
                Append(state.Audit, new(clock.GetUtcNow(), actor, "schedule", environment, volume, null,
                    hourUtc is null ? "disabled" : $"daily-{hourUtc:00}:00-utc")) });
            return schedule;
        }
        finally { _gate.Release(); }
    }

    public async Task<HostedVolumeBackup> BackupAsync(string project, string environment, string volume,
        string actor, CancellationToken cancellationToken)
    {
        ValidateVolume(project, environment, volume);
        var key = new HostedVolumeKey(project, environment, volume);
        var volumeGate = _volumeGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await volumeGate.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            var current = (await ReadAsync(project, cancellationToken))!;
            var scheduleBefore = FindSchedule(current, key);
            if (scheduleBefore.CleanupPending)
            {
                try
                {
                    await engine.PruneBackupsAsync(key,
                        scheduleBefore.Backups.Select(item => item.Id).ToHashSet(StringComparer.Ordinal), cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await RecordCleanupAsync(project, key, now, actor, ex);
                    throw;
                }
                await RecordCleanupAsync(project, key, now, actor, null);
            }
            HostedVolumeBackup backup;
            try
            {
                backup = await engine.BackupAsync(key, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await _gate.WaitAsync(cancellationToken);
                try
                {
                    var state = ReadState(project);
                    var schedule = FindSchedule(state, key);
                    Save(project, state, schedule with { LastAttemptAt = now, LastError = ex.Message },
                        new(now, actor, "backup", environment, volume, null, "failed"));
                }
                finally { _gate.Release(); }
                throw;
            }
            IReadOnlySet<string> retainedIds;
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                var state = ReadState(project);
                var schedule = FindSchedule(state, key);
                var updated = schedule with { LastAttemptAt = now, LastError = null,
                    Backups = schedule.Backups.Append(backup).TakeLast(HostedVolumeSchedulePolicy.MaxBackups).ToArray(),
                    CleanupPending = true };
                Save(project, state, updated, new(now, actor, "backup", environment, volume, backup.Id, "succeeded"));
                retainedIds = updated.Backups.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            }
            finally { _gate.Release(); }
            try { await engine.PruneBackupsAsync(key, retainedIds, CancellationToken.None); }
            catch (Exception ex)
            {
                await RecordCleanupAsync(project, key, now, actor, ex);
                logger.LogWarning(ex, "Could not prune hosted volume archives for {Project}/{Environment}/{Volume}",
                    project, environment, volume);
                return backup;
            }
            await RecordCleanupAsync(project, key, now, actor, null);
            return backup;
        }
        finally { volumeGate.Release(); }
    }

    private async Task RecordCleanupAsync(string project, HostedVolumeKey key, DateTimeOffset now,
        string actor, Exception? error)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            var state = ReadState(project);
            var previous = FindSchedule(state, key);
            var schedule = previous with
            {
                CleanupPending = error is not null,
                LastError = error?.Message,
                LastAttemptAt = error is null ? previous.LastAttemptAt : now,
            };
            Save(project, state, schedule, new(now, actor, "backup-cleanup", key.Environment, key.Volume,
                null, error is null ? "succeeded" : "failed"));
        }
        finally { _gate.Release(); }
    }

    public async Task RestoreAsync(string project, string environment, string volume, string backupId,
        string actor, CancellationToken cancellationToken)
    {
        ValidateVolume(project, environment, volume);
        var key = new HostedVolumeKey(project, environment, volume);
        var volumeGate = _volumeGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await volumeGate.WaitAsync(cancellationToken);
        try
        {
            HostedVolumeBackup backup;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var state = ReadState(project);
                backup = state.Schedules.SelectMany(item => item.Backups)
                    .SingleOrDefault(item => item.Volume == key && item.Id == backupId)!;
                if (backup is null)
                {
                    WriteState(project, state with { Audit = Append(state.Audit,
                        new(clock.GetUtcNow(), actor, "restore", environment, volume, backupId, "not-found")) });
                    throw new FileNotFoundException("Backup is not registered for this declared volume.");
                }
                WriteState(project, state with { Audit = Append(state.Audit,
                    new(clock.GetUtcNow(), actor, "restore", environment, volume, backupId, "started")) });
            }
            finally { _gate.Release(); }

            try
            {
                await engine.RestoreAsync(backup, cancellationToken);
            }
            catch (Exception ex)
            {
                try
                {
                    await RecordRestoreOutcomeAsync(project, environment, volume, backupId, actor,
                        ex is OperationCanceledException ? "cancelled" : "failed");
                }
                catch (Exception auditError)
                {
                    logger.LogError(auditError, "Could not record failed hosted volume restore for {Project}/{Environment}/{Volume}",
                        project, environment, volume);
                }
                throw;
            }
            try
            {
                await RecordRestoreOutcomeAsync(project, environment, volume, backupId, actor, "succeeded");
            }
            catch (Exception auditError)
            {
                // The engine has committed the replacement. An audit write cannot change its result.
                logger.LogError(auditError, "Hosted volume restored, but audit could not be recorded for {Project}/{Environment}/{Volume}",
                    project, environment, volume);
            }
        }
        finally { volumeGate.Release(); }
    }

    private async Task RecordRestoreOutcomeAsync(string project, string environment, string volume,
        string backupId, string actor, string outcome)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            var state = ReadState(project);
            WriteState(project, state with { Audit = Append(state.Audit,
                new(clock.GetUtcNow(), actor, "restore", environment, volume, backupId, outcome)) });
        }
        finally { _gate.Release(); }
    }

    public async Task RunDueAsync(CancellationToken cancellationToken)
    {
        var root = StoreRoot();
        if (!Directory.Exists(root)) return;
        var due = new List<(string Project, HostedVolumeSchedule Schedule)>();
        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            var project = Path.GetFileNameWithoutExtension(file);
            HostedVolumeState? state;
            try { state = await ReadAsync(project, cancellationToken); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                var failedAt = clock.GetUtcNow();
                var firstFailedAt = _scheduleReadFailures.GetOrAdd(project, failedAt);
                // The worker retries on its five-minute sweep; keep the original incident start.
                logger.LogWarning(ex,
                    "Hosted volume schedule read failed for {Project}; first failed at {FirstFailedAt}, retry at {RetryAt}",
                    project, firstFailedAt, failedAt.AddMinutes(5));
                continue;
            }
            if (state is null) continue;
            var now = clock.GetUtcNow();
            if (_scheduleReadFailures.TryRemove(project, out var recoveredFrom))
                logger.LogInformation(
                    "Hosted volume schedule read recovered for {Project}; first failed at {FirstFailedAt}, recovered at {RecoveredAt}",
                    project, recoveredFrom, now);
            foreach (var schedule in state.Schedules.Where(item => HostedVolumeSchedulePolicy.IsDue(item, now)))
                due.Add((project, schedule));
        }
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (item, token) =>
            {
                try { await BackupAsync(item.Project, item.Schedule.Environment, item.Schedule.Volume, "schedule", token); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // BackupAsync records the failed attempt so the sweep is bounded until the next UTC day.
                    logger.LogWarning(ex, "Hosted volume backup failed for {Project}/{Environment}/{Volume}",
                        item.Project, item.Schedule.Environment, item.Schedule.Volume);
                }
            });
    }

    private static HostedVolumeSchedule FindSchedule(HostedVolumeState state, HostedVolumeKey key)
        => state.Schedules.FirstOrDefault(item => item.Environment == key.Environment && item.Volume == key.Volume)
            ?? new HostedVolumeSchedule(key.Project, key.Environment, key.Volume, null, null, null, []);

    private void ValidateVolume(string project, string environment, string volume)
    {
        var declaration = environments.DeclarationFiles(project)?
            .FirstOrDefault(item => item.EnvironmentId == environment)?.Declaration;
        if (declaration?.Data.Volumes.Any(item => item.Name == volume) != true)
            throw new ArgumentException("The volume is not declared for this environment.");
    }

    private HostedVolumeState ReadState(string project)
    {
        var file = FilePath(project);
        return File.Exists(file)
            ? JsonSerializer.Deserialize<HostedVolumeState>(File.ReadAllText(file), _json)
                ?? new([], [])
            : new([], []);
    }

    private void Save(string project, HostedVolumeState state, HostedVolumeSchedule schedule, HostedVolumeAudit audit)
        => WriteState(project, state with
        {
            Schedules = state.Schedules.Where(item => item.Environment != schedule.Environment || item.Volume != schedule.Volume)
                .Append(schedule).ToArray(),
            Audit = Append(state.Audit, audit),
        });

    private static IReadOnlyList<HostedVolumeAudit> Append(IReadOnlyList<HostedVolumeAudit> audit, HostedVolumeAudit entry)
        => audit.Append(entry).TakeLast(500).ToArray();

    private void WriteState(string project, HostedVolumeState state)
    {
        var file = FilePath(project);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, _json));
            File.Move(temporary, file, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private string FilePath(string project)
    {
        if (string.IsNullOrWhiteSpace(project) || project.Length > 128
            || project.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ' ')) || project is "." or "..")
            throw new ArgumentException("Invalid project name.", nameof(project));
        return Path.Combine(StoreRoot(), project + ".json");
    }

    private string StoreRoot() => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), "hosted-volume-backups");
}

public sealed class HostedVolumeBackupWorker(HostedVolumeBackupService backups, TimeProvider clock,
    ILogger<HostedVolumeBackupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await backups.RunDueAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Hosted volume backup sweep failed");
            }
            if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
        }
    }
}
