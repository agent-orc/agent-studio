using System.Security.Cryptography;
using System.Text;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Owns the writable preparation copies in this runner's work directory.</summary>
internal sealed class RunnerPreparationCopies(RunnerOptions options, RunnerStateStore state, Action<string> log,
    string? legacyPilotCacheRoot = null)
{
    internal const long DefaultMaxBytes = 20_000_000_000;
    private const string ReleasePending = ".release-pending";
    private const string OwnerMarkerPrefix = ".runner-owner-";
    private enum StoreKind { Project, LinkedProject, LegacyPilot }
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private long _bytes = -1;

    public long? Bytes
    {
        get
        {
            var bytes = Interlocked.Read(ref _bytes);
            return bytes < 0 ? null : bytes;
        }
    }

    private static string Runs(string project) =>
        Path.Combine(Path.GetFullPath(project), "caches", "preparation", ProjectPreparationCacheSweep.RunsDirectoryName);

    private static string RunsFor(string workDir, PersistedRunnerSlot slot) =>
        Runs(GitWorkspace.CachePathForProject(workDir, slot.ProjectId));

    internal static string? ResolveLegacyPilotCacheRoot()
    {
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        return Path.IsPathFullyQualified(data) ? Path.Combine(data, "agent-studio", "cache", "agent-studio-m1-pilot") : null;
    }

    internal static string? RootFor(string workDir, PersistedRunnerSlot slot)
    {
        var runs = RunsFor(workDir, slot);
        if (slot.PreparationCopyId is { } id) return Path.Combine(runs, id.ToString("N"));

        // Slots written before the copy id existed have their binding in the durable worker spec.
        var environment = DurableAgentProcess.TryReadEnvironment(slot.WorkerDirectory);
        if (environment is null) return null;
        foreach (var key in CacheVariables)
        {
            if (!environment.TryGetValue(key, out var path) || !Path.IsPathFullyQualified(path)) continue;
            var root = Directory.GetParent(path)?.FullName;
            if (root is not null && Guid.TryParseExact(Path.GetFileName(root), "N", out _)
                && IsSameDirectory(Path.GetDirectoryName(root)!, runs)) return root;
        }
        return null;
    }

    private static readonly string[] CacheVariables = ["NUGET_PACKAGES", "NPM_CONFIG_CACHE", "PLAYWRIGHT_BROWSERS_PATH"];

    private static string OwnerKey(string physicalWork) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            OperatingSystem.IsWindows() ? physicalWork.ToUpperInvariant() : physicalWork)));

    private static bool IsLink(DirectoryInfo directory) =>
        directory.Attributes.HasFlag(FileAttributes.ReparsePoint);

    internal static void Register(string workDir, PersistedRunnerSlot slot)
    {
        if (slot.PreparationCopyId is null || RootFor(workDir, slot) is not { } path
            || Directory.GetParent(path) is not { Exists: true } runs || !IsLink(runs)) return;

        var physicalWork = PhysicalPath.ResolveDirectory(workDir)
            ?? throw new IOException($"Cannot resolve the runner work directory '{workDir}'.");
        var copy = Directory.CreateDirectory(path);
        if (IsLink(copy)) throw new IOException($"Preparation copy '{path}' is a directory link.");
        // Record ownership before the executor populates the copy or starts a child.
        TouchMarker(path, OwnerMarkerPrefix + OwnerKey(physicalWork));
    }

    internal static void Release(string workDir, PersistedRunnerSlot slot, Action<string> log)
    {
        if (RootFor(workDir, slot) is { } path) Release(workDir, slot, path, log);
    }

    private static void Release(string workDir, PersistedRunnerSlot slot, string path, Action<string> log)
    {
        var copy = new DirectoryInfo(path);
        if (!copy.Exists || IsLink(copy)) return;
        try
        {
            var runs = new DirectoryInfo(RunsFor(workDir, slot));
            var marker = ReleasePending;
            if (runs.Exists && IsLink(runs))
            {
                var physicalWork = PhysicalPath.ResolveDirectory(workDir)
                    ?? throw new IOException($"Cannot resolve the runner work directory '{workDir}'.");
                marker += "-" + OwnerKey(physicalWork);
            }
            TryRelease(path, HostProcessBindings.Find([path]).Contains(path), marker, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"preparation-copy-release-failed path={path} error={ex.Message}");
        }
    }

    internal static async Task<T> DuringAttemptAsync<T>(string workDir, PersistedRunnerSlot slot,
        RunnerStateStore state, CancellationToken daemonShutdown, Func<Task<T>> run, Action<string> log)
    {
        // Capture the legacy worker binding before finalization can remove its spec.
        var path = RootFor(workDir, slot);
        try { return await run(); }
        finally
        {
            if (path is not null && Directory.Exists(path))
            {
                try
                {
                    var latest = state.LoadAll().FirstOrDefault(item => item.AttemptId == slot.AttemptId);
                    if (latest is null || !StillUsesCopy(latest, daemonShutdown))
                        Release(workDir, slot, path, log);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    log($"preparation-copy-owner-unavailable path={path} error={ex.Message}");
                }
            }
        }
    }

    private static bool StillUsesCopy(PersistedRunnerSlot slot, CancellationToken daemonShutdown)
    {
        DurableAgentProcess.TryRecoverIdentity(slot, out var worker, out _);
        var observation = DurableAgentProcess.InspectForReattach(worker);
        // A handed-off result may still trigger an in-attempt same-session resume.
        return observation.IsLive || (daemonShutdown.IsCancellationRequested && observation.Result is not null);
    }

    private static bool TryRelease(string path, bool referenced, string pendingMarker, Action<string> log)
    {
        var copy = new DirectoryInfo(path);
        if (!copy.Exists || IsLink(copy)) return !copy.Exists;
        if (!referenced && TryDelete(path, log)) return true;
        // Startup and pressure can discover an orphan whose terminal cleanup never ran.
        // Retry it below the limit too, including after a partial delete or runner restart.
        try
        {
            TouchMarker(path, pendingMarker);
            log($"preparation-copy-release-deferred path={path}");
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"preparation-copy-release-marker-failed path={path} error={ex.Message}");
        }
        return false;
    }

    private static void TouchMarker(string path, string name)
    {
        try
        {
            using var marker = File.Open(Path.Combine(path, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        catch (IOException) when (HasMarker(path, name)) { }
    }

    private static bool HasMarker(string path, string name) =>
        new FileInfo(Path.Combine(path, name)) is { Exists: true, LinkTarget: null };

    private static bool HasOwnerMarker(DirectoryInfo copy)
    {
        try { return copy.EnumerateFiles(OwnerMarkerPrefix + "*").Any(file => file.LinkTarget is null); }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool TryDelete(string path, Action<string> log)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"preparation-copy-release-failed path={path} error={ex.Message}");
            return false;
        }
    }

    public void Sweep(bool startup)
    {
        try
        {
            var disk = HostFilesystemProbes.Default.Measure([("runner work", options.WorkDir)]).FirstOrDefault();
            var limit = disk is { TotalBytes: > 0 }
                ? Math.Min(options.PreparationCopiesMaxBytes, (long)(disk.TotalBytes * 0.15m))
                : options.PreparationCopiesMaxBytes;
            Interlocked.Exchange(ref _bytes, Sweep(options.WorkDir, state.LoadAll, limit, startup, log, legacyPilotCacheRoot));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log($"preparation-copy-sweep-failed error={ex.Message}");
        }
    }

    public async Task MonitorAsync(RunnerCleanContexts cleanContexts, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            // Contexts from before the Codex plugin settings still hold their
            // catalog. Clear them without delaying the daemon start.
            await Task.Run(() => cleanContexts.PruneRegenerable(RunnerCleanContexts.PruneBudget, stop), stop);
            while (await timer.WaitForNextTickAsync(stop))
            {
                Sweep(startup: false);
                cleanContexts.PruneRegenerable(RunnerCleanContexts.PruneBudget, stop);
                cleanContexts.Sweep(DateTimeOffset.UtcNow, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static List<(DirectoryInfo Directory, StoreKind Kind)> ListCopies(
        string? physicalWork, string? legacyPilotCacheRoot, Action<string> log)
    {
        var stores = new Dictionary<string, StoreKind>(Paths);
        if (physicalWork is not null)
        {
            var work = new DirectoryInfo(physicalWork);
            foreach (var project in work.EnumerateDirectories().Prepend(work))
            {
                var runs = new DirectoryInfo(Runs(project.FullName));
                try
                {
                    if (!runs.Exists || new[] { project, runs.Parent!.Parent!, runs.Parent }.Any(IsLink)) continue;
                    if (PhysicalPath.ResolveDirectory(runs.FullName) is not { } physicalRuns) continue;
                    // Prefer a direct store if another project also links to it.
                    if (!IsLink(runs)) stores[physicalRuns] = StoreKind.Project;
                    else stores.TryAdd(physicalRuns, StoreKind.LinkedProject);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log($"preparation-copy-store-unavailable path={runs.FullName} error={ex.Message}");
                }
            }
        }
        if (legacyPilotCacheRoot is not null && OperatingSystem.IsLinux())
        {
            var runs = Path.GetFullPath(Path.Combine(legacyPilotCacheRoot, ProjectPreparationCacheSweep.RunsDirectoryName));
            // A project alias does not change the retention of the physical pilot store.
            if (TaskCleanContextStore.IsPhysicalDirectory(runs)
                && (!stores.TryGetValue(runs, out var kind) || kind == StoreKind.LinkedProject))
                stores[runs] = StoreKind.LegacyPilot;
        }

        var copies = new List<(DirectoryInfo Directory, StoreKind Kind)>();
        foreach (var (path, kind) in stores)
        {
            try
            {
                foreach (var dir in new DirectoryInfo(path).EnumerateDirectories())
                    if (Guid.TryParseExact(dir.Name, "N", out _) && !IsLink(dir)) copies.Add((dir, kind));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"preparation-copy-store-unavailable path={path} error={ex.Message}");
            }
        }
        return copies;
    }

    internal static long Sweep(string workDir, Func<IReadOnlyList<PersistedRunnerSlot>> slots,
        long limit, bool startup, Action<string> log, string? legacyPilotCacheRoot = null, DateTime? nowUtc = null)
    {
        var physicalWork = PhysicalPath.ResolveDirectory(workDir);
        var copies = ListCopies(physicalWork, legacyPilotCacheRoot, log);
        if (copies.Count == 0) return 0;
        // A slot reserves its unique id before creating any files. Reading the slots
        // after listing candidates closes the race with a concurrently starting attempt.
        var referenced = slots().Select(slot => RootFor(workDir, slot)).OfType<string>()
            .Select(path => PhysicalPath.ResolveDirectory(path) ?? path).ToHashSet(Paths);
        // A linked project store is discovered only when the work directory resolves.
        var owner = physicalWork is null ? null : OwnerKey(physicalWork);
        var ownerMarker = OwnerMarkerPrefix + owner;
        var ownedPending = ReleasePending + "-" + owner;
        var roots = new List<(DirectoryInfo Directory, long Bytes, bool Pending, StoreKind Kind)>();
        foreach (var (dir, kind) in copies)
        {
            try
            {
                // Old builds wrote an unscoped marker only after selecting a copy for release.
                var pending = (owner is not null && HasMarker(dir.FullName, ownedPending)) || HasMarker(dir.FullName, ReleasePending);
                var reserved = referenced.Contains(dir.FullName);
                if (!reserved && (owner is null || !HasMarker(dir.FullName, ownerMarker)))
                {
                    if (kind == StoreKind.LinkedProject && !pending) continue;
                    if (HasOwnerMarker(dir)) continue;
                }
                roots.Add((dir, Measure(dir), pending, kind));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"preparation-copy-unavailable path={dir.FullName} error={ex.Message}");
            }
        }

        var total = roots.Sum(root => root.Bytes);
        var legacyCutoff = (nowUtc ?? DateTime.UtcNow) - ProjectPreparationCacheSweep.DefaultRunRootRetention;
        var candidates = roots.Where(root => !referenced.Contains(root.Directory.FullName)
                && (root.Pending || (root.Kind == StoreKind.LegacyPilot
                    ? root.Directory.LastWriteTimeUtc <= legacyCutoff : startup || total > limit)))
            .OrderBy(root => root.Directory.LastWriteTimeUtc).ThenBy(root => root.Directory.FullName, Paths).ToArray();
        if (candidates.Length == 0) return total;
        var processReferences = HostProcessBindings.Find(candidates.Select(root => root.Directory.FullName).ToArray());
        foreach (var (dir, bytes, pending, kind) in candidates)
        {
            if (kind != StoreKind.LegacyPilot && !pending && !startup && total <= limit) continue;
            var marker = kind == StoreKind.LinkedProject ? ownedPending : ReleasePending;
            if (!TryRelease(dir.FullName, processReferences.Contains(dir.FullName), marker, log)) continue;
            total -= bytes;
            log($"preparation-copy-removed path={dir.FullName} bytes={bytes}");
        }
        return total;
    }

    internal static long Measure(DirectoryInfo root, CancellationToken stop = default)
    {
        long bytes = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var file in root.EnumerateFiles("*", options))
            {
                stop.ThrowIfCancellationRequested();
                try { bytes += file.Length; }
                catch (FileNotFoundException) { }
            }
        }
        catch (DirectoryNotFoundException) { }
        return bytes;
    }

    private static bool IsSameDirectory(string first, string second) =>
        Paths.Equals(first, second)
        || (PhysicalPath.ResolveDirectory(first) is { } physical && Paths.Equals(physical, PhysicalPath.ResolveDirectory(second)));
}
