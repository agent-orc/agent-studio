using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Keeps each shared project repository (<c>&lt;workdir&gt;/&lt;project&gt;/repo</c>) free of
/// interrupted transfers and repeated packs (AGT-5445). Refs, remotes, and
/// linked worktrees stay as they are.
/// </summary>
internal sealed class SharedRepositoryMaintenance(
    RunnerOptions options,
    Action<string> log,
    Func<DateTime>? utcNow = null,
    IHostFilesystemProbe? disks = null,
    SharedRepositoryMaintenance.ProcessLauncher? launchGc = null,
    RunnerGitDeadlines? gitDeadlines = null)
{
    /// <summary>Runs a command and calls <paramref name="started"/> once its process exists.</summary>
    internal delegate Task<ProcessResult> ProcessLauncher(string fileName, IReadOnlyList<string> arguments,
        string workingDirectory, Action<int> started, CancellationToken ct);

    internal const string StateFileName = "shared-repository-maintenance.json";
    internal const int PackThreshold = 10;
    internal const int LooseObjectThreshold = 3000;
    internal static readonly TimeSpan TemporaryFileAge = TimeSpan.FromHours(1);
    internal static readonly TimeSpan GcInterval = TimeSpan.FromHours(24);
    internal static readonly TimeSpan GcTimeout = TimeSpan.FromMinutes(30);

    private static readonly string[] TemporaryFilePatterns = ["tmp_pack_*", "tmp_idx_*", "tmp_rev_*"];

    private readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);
    private readonly IHostFilesystemProbe _disks = disks ?? HostFilesystemProbes.Default;
    private readonly ProcessLauncher _launchGc = launchGc ?? LaunchAsync;
    private readonly RunnerGitDeadlines _gitDeadlines = gitDeadlines ?? RunnerGitDeadlines.FromEnvironment();

    public async Task SweepOnceAsync(CancellationToken ct)
    {
        foreach (var (repository, projectId) in GitSalvageRefStore.ProjectClones(options.WorkDir))
        {
            ct.ThrowIfCancellationRequested();
            var project = projectId ?? "-";
            try
            {
                await MaintainAsync(repository, project, ct);
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One damaged repository must not keep the others from being cleaned.
                Report(project, "skipped", "failed", null, null, TimeSpan.Zero, error.Message);
            }
        }
    }

    private async Task MaintainAsync(string repository, string project, CancellationToken ct)
    {
        var inventory = await ReadInventoryAsync(repository, ct);
        if (inventory is null)
        {
            Report(project, "skipped", "inventory-failed", null, null, TimeSpan.Zero);
            return;
        }

        try
        {
            inventory = await RemoveTemporaryFilesAsync(repository, project, inventory, ct);
            await CollectGarbageAsync(repository, project, inventory, ct);
        }
        catch (RunnerGitTimeoutException)
        {
            // A card holds the repository. The next sweep tries again.
            Report(project, "skipped", "repository-busy", inventory, inventory, TimeSpan.Zero);
        }
    }

    private async Task<Inventory> RemoveTemporaryFilesAsync(
        string repository, string project, Inventory before, CancellationToken ct)
    {
        var packs = new DirectoryInfo(Path.Combine(GitWorkspace.SharedGitDirectory(repository), "objects", "pack"));
        if (StaleTemporaryFiles(packs).Length == 0) return before;

        var started = Stopwatch.GetTimestamp();
        var failures = new List<string>();
        var gate = await GitWorkspace.EnterRepositoryAsync(repository, _gitDeadlines, ct);
        try
        {
            // Read again: a transfer may have written to its file during the wait.
            foreach (var file in StaleTemporaryFiles(packs))
            {
                try
                {
                    if (OperatingSystem.IsWindows()) file.IsReadOnly = false;
                    file.Delete();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    failures.Add($"{file.Name}: {error.Message}");
                }
            }
        }
        finally
        {
            gate.Release();
        }

        var after = await ReadInventoryAsync(repository, ct);
        Report(project, "remove-temp", failures.Count == 0 ? "interrupted-transfer" : "delete-failed",
            before, after, Stopwatch.GetElapsedTime(started), failures.Count == 0 ? null : string.Join("; ", failures));
        return after ?? before;
    }

    private FileInfo[] StaleTemporaryFiles(DirectoryInfo packs)
    {
        if (!packs.Exists) return [];
        var newest = _utcNow() - TemporaryFileAge;
        return TemporaryFilePatterns.SelectMany(pattern => packs.EnumerateFiles(pattern))
            .Where(file => file.LastWriteTimeUtc < newest).ToArray();
    }

    private async Task CollectGarbageAsync(
        string repository, string project, Inventory before, CancellationToken ct)
    {
        var lastRuns = LoadLastRuns();
        var skip = SkipReason(repository, before, lastRuns);
        if (skip is not null)
        {
            Report(project, "skipped", skip, before, before, TimeSpan.Zero);
            return;
        }

        string[] git = ["-c", "pack.threads=2", "-c", "pack.windowMemory=256m",
            "-c", "gc.worktreePruneExpire=never", "gc", "--prune=2.weeks.ago"];
        var (fileName, arguments) = OperatingSystem.IsLinux()
            ? ("nice", (string[])["-n", "15", "git", .. git])
            : ("git", git);

        // The gate covers only the start. git gc is safe next to other Git
        // commands, and a card must never wait for it.
        var gate = await GitWorkspace.EnterRepositoryAsync(repository, _gitDeadlines, ct);
        var held = 1;
        void ReleaseGate()
        {
            if (Interlocked.Exchange(ref held, 0) == 1) gate.Release();
        }

        var started = Stopwatch.GetTimestamp();
        string reason;
        string? detail = null;
        try
        {
            // Recorded before the start, so a restart during the run does not repeat it.
            lastRuns[repository] = _utcNow();
            if (!TrySaveLastRuns(lastRuns, out var saveError))
            {
                Report(project, "skipped", "state-write-failed", before, before, TimeSpan.Zero, saveError);
                return;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(GcTimeout);
            try
            {
                var result = await _launchGc(fileName, arguments, repository, _ => ReleaseGate(), deadline.Token);
                reason = result.Success ? "completed" : $"exit-{result.ExitCode}";
                if (!result.Success) detail = result.StdErr;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                reason = "timed-out";
            }
        }
        finally
        {
            ReleaseGate();
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        Report(project, "gc", reason, before, await ReadInventoryAsync(repository, ct), elapsed, detail);
    }

    private string? SkipReason(string repository, Inventory inventory, Dictionary<string, DateTime> lastRuns)
    {
        if (inventory.Packs <= PackThreshold && inventory.LooseObjects <= LooseObjectThreshold)
            return "below-threshold";
        // A time in the future comes from a corrected clock and must not block the repository.
        if (lastRuns.TryGetValue(repository, out var last)
            && _utcNow() - last is var age && age >= TimeSpan.Zero && age < GcInterval)
            return "ran-recently";
        // git gc writes the new pack before it deletes the old ones.
        if (_disks.Measure([("shared repository", repository)]).FirstOrDefault() is not { } disk)
            return "disk-space-unknown";
        return disk.FreeBytes < inventory.PackBytes ? "low-disk-space" : null;
    }

    private static Task<ProcessResult> LaunchAsync(string fileName, IReadOnlyList<string> arguments,
        string workingDirectory, Action<int> started, CancellationToken ct)
        => ProcessRunner.RunAsync(fileName, arguments, workingDirectory,
            isolateProcessGroup: true, onStarted: started, ct: ct);

    private async Task<Inventory?> ReadInventoryAsync(string repository, CancellationToken ct)
    {
        try
        {
            var result = await _gitDeadlines.RunAsync(["count-objects", "-v"], repository, ct);
            return result.Success ? Inventory.Parse(result.StdOut) : null;
        }
        catch (RunnerGitTimeoutException)
        {
            return null;
        }
    }

    private string? StatePath => string.IsNullOrWhiteSpace(options.StateDir)
        ? null : Path.Combine(options.StateDir, StateFileName);

    private Dictionary<string, DateTime> LoadLastRuns()
    {
        if (StatePath is not { } path || !File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log($"shared-repository-maintenance state unreadable path={path} error={OneLine(error.Message)}");
            return [];
        }
    }

    private bool TrySaveLastRuns(Dictionary<string, DateTime> lastRuns, out string? error)
    {
        error = null;
        if (StatePath is not { } path)
        {
            error = "no state directory is configured";
            return false;
        }
        try
        {
            Directory.CreateDirectory(options.StateDir);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(lastRuns));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return false;
        }
    }

    private void Report(string project, string action, string reason, Inventory? before, Inventory? after,
        TimeSpan elapsed, string? error = null)
        => log($"shared-repository-maintenance project={project} action={action} reason={reason} " +
            $"packsBefore={Text(before?.Packs)} packsAfter={Text(after?.Packs)} " +
            $"bytesBefore={Text(before?.TotalBytes)} bytesAfter={Text(after?.TotalBytes)} " +
            $"seconds={elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}" +
            (string.IsNullOrWhiteSpace(error) ? string.Empty : $" error={OneLine(error)}"));

    private static string Text(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    private static string OneLine(string value)
    {
        var line = value.ReplaceLineEndings(" ").Trim();
        return line.Length <= 300 ? line : line[..300];
    }

    /// <summary>
    /// Counts from <c>git count-objects -v</c>. The total includes
    /// <c>size-garbage</c>, where Git counts interrupted transfers.
    /// </summary>
    private sealed record Inventory(long LooseObjects, long Packs, long PackBytes, long TotalBytes)
    {
        internal static Inventory? Parse(string output)
        {
            var values = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var line in output.Split('\n'))
            {
                var parts = line.Split(": ", 2);
                if (parts.Length == 2 && long.TryParse(parts[1], NumberStyles.None,
                        CultureInfo.InvariantCulture, out var value))
                    values[parts[0]] = value;
            }
            return values.TryGetValue("count", out var loose) && values.TryGetValue("packs", out var packs)
                && values.TryGetValue("size", out var looseKiB) && values.TryGetValue("size-pack", out var packKiB)
                && values.TryGetValue("size-garbage", out var garbageKiB)
                ? new(loose, packs, packKiB * 1024, (looseKiB + packKiB + garbageKiB) * 1024) : null;
        }
    }
}
