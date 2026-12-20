using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Git;

internal sealed class GitMaintenanceService : BackgroundService
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    internal const int LooseObjectThreshold = 6_700;
    internal const int PackThreshold = 50;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ConcurrentDictionary<string, RepositoryState> _repositories = new(PathComparer);
    private readonly Func<IEnumerable<string?>> _repositoryPaths;
    private readonly Func<GitMaintenanceWarning, CancellationToken, Task<bool>> _notify;
    private readonly Func<string, bool, CancellationToken, Task<GitProcessResult>> _run;
    private readonly ILogger<GitMaintenanceService> _logger;
    private readonly IAtomicJsonFileWriter _writer;
    private readonly TimeProvider _time;
    private readonly string _stateDirectory;

    public GitMaintenanceService(TaskScannerService scanner, IConfiguration configuration, AgentMessageBusBridge bus,
        ILogger<GitMaintenanceService> logger, IAtomicJsonFileWriter writer, TimeProvider time)
        : this(() => scanner.GetWatchPaths().Select(project =>
                    string.IsNullOrWhiteSpace(project.RepositoryPath) ? project.RootPath : project.RepositoryPath)
                .Prepend(configuration["TaskRepository"]),
            bus.EmitGitMaintenanceWarningAsync, logger, writer, time,
            LocalStateRoot.Combine("agentstudio", "git-maintenance"))
    {
    }

    internal GitMaintenanceService(Func<IEnumerable<string?>> repositoryPaths,
        Func<GitMaintenanceWarning, CancellationToken, Task<bool>> notify,
        ILogger<GitMaintenanceService> logger, IAtomicJsonFileWriter writer, TimeProvider time, string stateDirectory,
        Func<string, bool, CancellationToken, Task<GitProcessResult>>? run = null)
    {
        _repositoryPaths = repositoryPaths;
        _notify = notify;
        _logger = logger;
        _writer = writer;
        _time = time;
        _stateDirectory = stateDirectory;
        _run = run ?? RunGitAsync;
    }

    internal IReadOnlyList<GitMaintenanceRepositoryStatus> Snapshot()
        => _repositories.Values.Select(state => state.Status)
            .OrderBy(state => state.RepositoryPath, PathComparer).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, _time);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "git-maintenance repository discovery failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var discovered = new HashSet<string>(PathComparer);
        foreach (var path in _repositoryPaths().Distinct(PathComparer))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) continue;
            string? gitDirectory = null;
            try
            {
                var repositoryPath = Path.GetFullPath(path);
                gitDirectory = FindCommonDirectory(repositoryPath);
                if (gitDirectory is null || !discovered.Add(gitDirectory)) continue;

                var state = _repositories.GetOrAdd(gitDirectory, _ => Restore(repositoryPath, gitDirectory));
                await CheckAsync(state, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Reload on the next pass if a state write may have become visible before it failed.
                if (gitDirectory is not null) _repositories.TryRemove(gitDirectory, out _);
                _logger.LogWarning(ex, "git-maintenance check failed repository={Repository}", path);
            }
        }

        foreach (var path in _repositories.Keys.Where(path => !discovered.Contains(path)))
            _repositories.TryRemove(path, out _);
    }

    private async Task CheckAsync(RepositoryState state, CancellationToken ct)
    {
        state = await DeliverWarningAsync(state, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        if (now - state.Status.LastCheckedAtUtc < CheckInterval
            || now - state.Status.LastMaintenanceStartedAtUtc < CheckInterval)
            return;

        var status = state.Status with { LastCheckedAtUtc = now, LastCheckResult = "checking" };
        Save(state with { Status = status });
        var gitDirectory = status.GitDirectory;
        // A killed packed-refs rewrite can block fetch even in a small repository.
        GitMaintenanceLocks.RemoveStalePackedRefsTemporaryFile(gitDirectory, now, _logger, ct);
        var before = await ReadCountsAsync(gitDirectory, ct).ConfigureAwait(false);
        var locks = GitMaintenanceLocks.Read(gitDirectory, now, _logger, ct);
        foreach (var path in locks.Refs)
            _logger.LogWarning("git-maintenance stale ref lock retained path={Path}", path);

        status = status with
        {
            Counts = before ?? status.Counts,
            StaleReflogLocks = locks.Reflogs,
            StaleRefLocks = locks.Refs,
            LastCheckResult = before is null ? "inventory-failed" : "skipped",
        };
        if (before is null || before.LooseObjects <= LooseObjectThreshold && before.Packs <= PackThreshold)
        {
            Save(state with { Status = status });
            return;
        }

        var started = _time.GetUtcNow();
        status = status with
        {
            LastCheckResult = "gc",
            LastMaintenanceStartedAtUtc = started,
            LastMaintenanceDurationMs = null,
            LastMaintenanceResult = "running",
            LastMaintenanceExitCode = null,
        };
        Save(state with { Status = status });

        GitMaintenanceLocks.RemoveStaleReflogs(locks.Reflogs, now, _logger, ct);
        var startTimestamp = _time.GetTimestamp();
        var gc = await _run(gitDirectory, true, ct).ConfigureAwait(false);
        var elapsed = (long)_time.GetElapsedTime(startTimestamp).TotalMilliseconds;
        ct.ThrowIfCancellationRequested();
        var after = await ReadCountsAsync(gitDirectory, ct).ConfigureAwait(false);
        var remaining = GitMaintenanceLocks.Read(gitDirectory, _time.GetUtcNow(), _logger, ct);
        _logger.Log(gc.Success ? LogLevel.Information : LogLevel.Warning,
            "git-maintenance gc repository={Repository} durationMs={DurationMs} exitCode={ExitCode} failureKind={FailureKind} "
            + "looseBefore={LooseBefore} sizeKiBBefore={SizeKiBBefore} packsBefore={PacksBefore} "
            + "looseAfter={LooseAfter} sizeKiBAfter={SizeKiBAfter} packsAfter={PacksAfter} stderr={Error}",
            gitDirectory, elapsed, gc.ExitCode, gc.FailureKind, before.LooseObjects, before.LooseSizeKiB, before.Packs,
            after?.LooseObjects, after?.LooseSizeKiB, after?.Packs, gc.StandardError.Trim());

        status = status with
        {
            Counts = after ?? before,
            StaleReflogLocks = remaining.Reflogs,
            StaleRefLocks = remaining.Refs,
            LastMaintenanceDurationMs = elapsed,
            LastMaintenanceExitCode = gc.ExitCode,
            LastMaintenanceResult = gc.Success ? "succeeded"
                : gc.FailureKind == GitProcessFailureKind.TimedOut ? "timed-out" : "failed",
            ConsecutiveFailures = gc.Success ? 0 : status.ConsecutiveFailures + 1,
        };
        var warning = status.ConsecutiveFailures == 2 && state.PendingWarning is null
            ? new GitMaintenanceWarning(Guid.CreateVersion7(started).ToString("N"), started, gitDirectory, gc.ExitCode)
            : state.PendingWarning;
        state = new(status, warning);
        Save(state);
        await DeliverWarningAsync(state, ct).ConfigureAwait(false);
    }

    private async Task<RepositoryState> DeliverWarningAsync(RepositoryState state, CancellationToken ct)
    {
        if (state.PendingWarning is not { } warning || !await _notify(warning, ct).ConfigureAwait(false))
            return state;
        state = state with { PendingWarning = null };
        Save(state);
        return state;
    }

    private async Task<GitMaintenanceCounts?> ReadCountsAsync(string gitDirectory, CancellationToken ct)
    {
        var result = await _run(gitDirectory, false, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.Success && GitMaintenanceCounts.Parse(result.StandardOutput) is { } counts)
            return counts;

        _logger.LogWarning("git-maintenance inventory failed repository={Repository} exitCode={ExitCode} failureKind={FailureKind} stderr={Error}",
            gitDirectory, result.ExitCode, result.FailureKind, result.StandardError.Trim());
        return null;
    }

    private static Task<GitProcessResult> RunGitAsync(string gitDirectory, bool collect, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = gitDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["LC_ALL"] = "C";
        // Select the shared object store explicitly. The boundary's killed-command
        // cleanup also leaves locks alone for commands with an explicit --git-dir.
        start.ArgumentList.Add("--git-dir=" + gitDirectory);
        string[] args = collect
            ? ["-c", "pack.threads=2", "-c", "pack.windowMemory=256m", "-c", "gc.worktreePruneExpire=never", "gc"]
            : ["count-objects", "-v"];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return GitProcessBoundary.RunAsync(start, stdin: null,
            collect ? GitProcessBoundary.LongOperationTimeout : GitNetworkProcessRunner.DefaultTimeout, ct,
            lowPriority: collect);
    }

    private static string? FindCommonDirectory(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is { Exists: true }; directory = directory.Parent)
        {
            var root = Path.TrimEndingDirectorySeparator(directory.FullName);
            if (HostGitProcessHardening.IsBareRepository(root)) return root;
            if (GitRefSignature.ResolveGitDirectory(root) is not { } gitDirectory) continue;
            var common = GitRefSignature.ResolveCommonGitDirectory(gitDirectory);
            return File.Exists(Path.Combine(common, "HEAD")) && Directory.Exists(Path.Combine(common, "objects"))
                ? Path.TrimEndingDirectorySeparator(common) : null;
        }
        return null;
    }

    private RepositoryState Restore(string repositoryPath, string gitDirectory)
    {
        var path = StatePath(gitDirectory);
        try
        {
            var state = JsonSerializer.Deserialize<RepositoryState>(File.ReadAllText(path));
            if (state?.Status is { } stored && PathComparer.Equals(stored.GitDirectory, gitDirectory))
            {
                var status = stored with { RepositoryPath = repositoryPath };
                if (status.LastCheckResult == "checking") status = status with { LastCheckResult = "interrupted" };
                if (status.LastMaintenanceResult == "running") status = status with { LastMaintenanceResult = "interrupted" };
                return state with { Status = status };
            }
            throw new JsonException("Maintenance state does not identify this repository.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(new GitMaintenanceRepositoryStatus(repositoryPath, gitDirectory), null);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "git-maintenance could not read previous state gitDirectory={GitDirectory}", gitDirectory);
            return new(new GitMaintenanceRepositoryStatus(repositoryPath, gitDirectory)
            {
                LastCheckedAtUtc = File.GetLastWriteTimeUtc(path),
                LastCheckResult = "state-unreadable",
            }, null);
        }
    }

    private string StatePath(string gitDirectory)
    {
        var key = OperatingSystem.IsWindows() ? gitDirectory.ToUpperInvariant() : gitDirectory;
        return Path.Combine(_stateDirectory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }

    private void Save(RepositoryState state)
    {
        _writer.WriteJson(StatePath(state.Status.GitDirectory), state);
        _repositories[state.Status.GitDirectory] = state;
    }

    private sealed record RepositoryState(GitMaintenanceRepositoryStatus Status, GitMaintenanceWarning? PendingWarning);
}

internal sealed record GitMaintenanceCounts(long LooseObjects, long LooseSizeKiB, long Packs)
{
    internal static GitMaintenanceCounts? Parse(string output)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var separator = line.IndexOf(':');
            if (separator > 0 && long.TryParse(line.AsSpan(separator + 1), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var value) && value >= 0)
                values[line[..separator]] = value;
        }
        return values.TryGetValue("count", out var count) && values.TryGetValue("size", out var size)
            && values.TryGetValue("packs", out var packs) ? new(count, size, packs) : null;
    }
}

internal sealed record GitMaintenanceRepositoryStatus(string RepositoryPath, string GitDirectory)
{
    public GitMaintenanceCounts? Counts { get; init; }
    public IReadOnlyList<string> StaleReflogLocks { get; init; } = [];
    public IReadOnlyList<string> StaleRefLocks { get; init; } = [];
    public DateTimeOffset? LastCheckedAtUtc { get; init; }
    public string? LastCheckResult { get; init; }
    public DateTimeOffset? LastMaintenanceStartedAtUtc { get; init; }
    public long? LastMaintenanceDurationMs { get; init; }
    public string? LastMaintenanceResult { get; init; }
    public int? LastMaintenanceExitCode { get; init; }
    public int ConsecutiveFailures { get; init; }
}

internal sealed record GitMaintenanceWarning(string Id, DateTimeOffset StartedAtUtc, string GitDirectory, int ExitCode);
