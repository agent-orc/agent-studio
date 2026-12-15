using System.Globalization;
using AgentStudio.Security;

namespace AgentRunner;

/// <summary>
/// Reaps stranded processes in runner work roots and old, reparented processes
/// whose working directories were deleted outside those roots.
/// </summary>
public static class CliOrphanSweep
{
    private static readonly string[] TrackedBinaries = ["claude", "codex"];
    private const string DeletedSuffix = " (deleted)";

    /// <summary>
    /// An MSBuild worker node. Never a durable review or coding worker, so an
    /// orphaned one is unambiguously garbage even while its workspace is alive.
    /// </summary>
    private const string MsBuildNodeMarker = "/nodemode:";

    private const int InitPid = 1;
    private static readonly TimeSpan DeletedCwdMinimumAge = TimeSpan.FromHours(2);

    /// <param name="protectedPaths">
    /// Workspace roots the daemon still owns. A durable worker survives a daemon
    /// restart on purpose and is re-adopted by reconciliation, so it must never
    /// be reaped for merely having been reparented to init.
    /// </param>
    public static int Sweep(
        IReadOnlyList<string> workRootPaths,
        TimeSpan maxAge,
        Action<string> log,
        IEnumerable<string>? protectedPaths = null)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/proc")) return 0;

        return SweepProcesses(
            Directory.EnumerateDirectories("/proc"), workRootPaths, maxAge, log, protectedPaths, DateTime.UtcNow);
    }

    internal static int SweepProcesses(
        IEnumerable<string> processDirectories,
        IReadOnlyList<string> workRootPaths,
        TimeSpan maxAge,
        Action<string> log,
        IEnumerable<string>? protectedPaths,
        DateTime now)
    {
        if (BuildNodeSweep.ReadUid("/proc/self") is not { } ownUid) return 0;

        var roots = NormalizeRoots(workRootPaths.Where(Directory.Exists));
        var protectedRoots = NormalizeRoots(protectedPaths ?? []);
        var ownPid = Environment.ProcessId;
        var reaped = 0;
        foreach (var procDir in processDirectories)
        {
            if (!int.TryParse(Path.GetFileName(procDir), out var pid)
                || pid <= InitPid || pid == ownPid)
                continue;

            try
            {
                var cwd = new DirectoryInfo(Path.Combine(procDir, "cwd"))
                    .ResolveLinkTarget(returnFinalTarget: false)?.FullName;
                if (cwd is null) continue;

                var deleted = cwd.EndsWith(DeletedSuffix, StringComparison.Ordinal);
                var normalizedCwd = deleted ? cwd[..^DeletedSuffix.Length] : cwd;
                var inWorkRoot = IsUnder(normalizedCwd, roots);
                if ((!inWorkRoot && !deleted) || IsUnder(normalizedCwd, protectedRoots))
                    continue;

                var status = File.ReadAllLines(Path.Combine(procDir, "status"));
                if (BuildNodeSweep.StatusField(status, "Uid:") != ownUid) continue;

                var command = File.ReadAllText(Path.Combine(procDir, "cmdline")).Replace('\0', ' ').Trim();
                if (command.Length == 0 || command.Contains("app-server", StringComparison.Ordinal))
                    continue;

                var parentPid = BuildNodeSweep.StatusField(status, "PPid:");
                if (BuildNodeSweep.StartTime(pid) is not { } startedAt) continue;

                var age = now - startedAt;
                var reason = ReapReason(procDir, inWorkRoot, deleted, normalizedCwd, parentPid, ownPid,
                    command, age, maxAge);
                if (reason is null) continue;

                // Signal only the process that passed the ownership and workspace checks.
                if (!ProcessSignalGuard.TryKillSingle(pid, $"cli-orphan-sweep pid={pid}", startedAt, log))
                    continue;

                reaped++;
                log(
                    $"cli-process-reaped pid={pid} " +
                    $"age={age.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)}s " +
                    $"attempt=orphan command=\"{CredentialRedactor.Redact(command).ReplaceLineEndings(" ")}\" " +
                    $"reason=\"{reason}\"");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A process may disappear or change credentials while we inspect it.
            }
        }
        return reaped;
    }

    private static string? ReapReason(
        string procDir,
        bool inWorkRoot,
        bool deleted,
        string cwd,
        int? parentPid,
        int ownPid,
        string command,
        TimeSpan age,
        TimeSpan maxAge)
    {
        if (inWorkRoot && deleted)
            return $"cwd was already removed ({cwd})";

        if (!inWorkRoot)
        {
            return (parentPid == InitPid || parentPid == ownPid) && age >= DeletedCwdMinimumAge
                ? $"reparented process with a deleted cwd ({cwd}) exceeded the {DeletedCwdMinimumAge.TotalHours:F0}h limit"
                : null;
        }

        if (parentPid == InitPid && command.Contains(MsBuildNodeMarker, StringComparison.Ordinal))
            return $"orphaned MSBuild worker node under {cwd}";

        var comm = File.ReadAllText(Path.Combine(procDir, "comm")).Trim();
        return TrackedBinaries.Contains(comm, StringComparer.Ordinal) && age >= maxAge
            ? $"age {age.TotalHours:F1}h exceeded the {maxAge.TotalHours:F0}h orphan CLI budget"
            : null;
    }

    private static string[] NormalizeRoots(IEnumerable<string> paths)
        => paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar))
            .ToArray();

    private static bool IsUnder(string candidate, IReadOnlyList<string> roots)
        => roots.Any(root =>
            string.Equals(candidate, root, StringComparison.Ordinal)
            || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal));
}
