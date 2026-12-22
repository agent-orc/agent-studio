using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Tasks;

/// <summary>
/// Watches the resolved job-folder paths configured under
/// <c>WatchPaths</c> and fans out a single <see cref="OnJobChanged"/>
/// event when task.json semantics or task-folder structure changes on disk.
/// High-churn logs and generated sidecars remain available through the raw
/// <see cref="OnPathChanged"/> stream but cannot invalidate the task index.
/// Subscribers include
/// <see cref="TaskIndexCache.Invalidate"/> (Cycle 1 cache invalidation),
/// the SignalR hub (broadcasts <c>jobsChanged</c> to clients), and
/// <see cref="TaskRunnerService.ReconcileRunnerForPath"/> (releases the
/// runner's active-job latch when the folder leaves <c>3-progress</c>
/// outside the API).
///
/// <para><b>Pre-Cycle-1 history:</b> this service used to read
/// <c>WatchPaths</c> as <c>List&lt;string&gt;</c> while the actual config
/// schema is <c>List&lt;WatchPathEntry&gt;</c>; the cast returned an
/// empty list, no <see cref="FileSystemWatcher"/> was ever constructed,
/// and <see cref="OnJobChanged"/> never fired. SignalR <c>jobsChanged</c>
/// pushes and runner reconciliation were dead silent against external
/// folder moves. Cycle 1 fixes the config read by delegating to
/// <see cref="TaskScannerService.GetWatchPaths"/> (which already honours
/// the <c>.orchestrator.yml</c> pointer flow) and watching the resolved
/// <c>entry.Path</c>.</para>
/// </summary>
public class TaskWatcherService : BackgroundService
{
    private readonly TaskScannerService _scanner;
    private readonly ILogger<TaskWatcherService> _logger;
    private readonly List<SelectiveDirectoryWatcher> _watchers = [];
    private readonly List<SelectiveDirectoryWatcher> _wikiWatchers = [];
    private readonly object _wikiRegistrationGate = new();
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _archiveReconcileInterval;
    /// <summary>
    /// Archived card folders left unwatched (AGT-4800), with the task.json
    /// stamp seen when they were excluded. A changed stamp re-evaluates them.
    /// </summary>
    private readonly ConcurrentDictionary<string, ArchivedCardStamp> _archivedCards = new(PathComparer);
    private Timer? _archiveReconcileTimer;
    private readonly ConcurrentDictionary<string, string> _taskIndexSignatures = new(PathComparer);
    private DateTime? _startedAt;
    private int _configuredPathCount;
    private string? _lastError;

    public event Action<string>? OnJobChanged;
    /// <summary>
    /// Debounced docs/ changes, carrying the owning project name and changed
    /// path. The wiki cache subscribes with an eager rebuild.
    /// </summary>
    public event Action<string, string>? OnWikiChanged;
    /// <summary>
    /// Raw filesystem change stream for consumers that own their own narrow
    /// filtering (for example conversation projection of cli-output.log).
    /// Unlike <see cref="OnJobChanged"/>, this event never invalidates the
    /// task index by itself.
    /// </summary>
    public event Action<string>? OnPathChanged;
    /// <summary>
    /// A task folder watcher reported an error, such as a kernel queue
    /// overflow, or was started again after it stopped. Events may have been
    /// lost, so the task index has to rescan (AGT-5341).
    /// </summary>
    public event Action? OnWatchError;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public TaskWatcherService(TaskScannerService scanner, ILogger<TaskWatcherService> logger, IConfiguration config)
    {
        _scanner = scanner;
        _logger = logger;
        var debounceMs = int.TryParse(config["TaskWatcher:DebounceMs"], out var v) ? v : 250;
        _debounce = TimeSpan.FromMilliseconds(Math.Max(50, debounceMs));
        var reconcileSeconds = int.TryParse(config["TaskWatcher:ArchiveReconcileSeconds"], out var r) ? r : 60;
        _archiveReconcileInterval = TimeSpan.FromSeconds(Math.Max(5, reconcileSeconds));
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var entries = _scanner.GetWatchPaths();
        lock (_lock)
        {
            _startedAt = DateTime.UtcNow;
            _configuredPathCount = entries.Count;
            _lastError = null;
        }
        foreach (var entry in entries)
        {
            EnsureWatching(entry);
        }
        LogWatchedDirectories();
        lock (_lock)
        {
            if (!_disposed)
                _archiveReconcileTimer = new Timer(_ =>
                {
                    RestartStoppedWatchers();
                    ReconcileArchivedCards();
                }, null,
                    _archiveReconcileInterval, _archiveReconcileInterval);
        }
        stoppingToken.Register(DisposeResources);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Logs the directories every watcher of this service covers, once at
    /// start (AGT-4800). The memory monitor serves the same counts live.
    /// </summary>
    private void LogWatchedDirectories()
    {
        SelectiveDirectoryWatcher[] watchers;
        SelectiveDirectoryWatcher[] wikiWatchers;
        lock (_lock)
        {
            watchers = _watchers.ToArray();
            wikiWatchers = _wikiWatchers.ToArray();
        }
        _logger.LogInformation(
            "file-watch-started owner={Owner} watchers={Watchers} directories={Directories} archivedCardsExcluded={Excluded} "
                + "wikiWatchers={WikiWatchers} wikiDirectories={WikiDirectories} mode={Mode}",
            TaskWatchOwner, watchers.Length, watchers.Sum(w => w.WatchedDirectoryCount),
            watchers.Sum(w => w.ExcludedSubtreeCount), wikiWatchers.Length,
            wikiWatchers.Sum(w => w.WatchedDirectoryCount),
            watchers.FirstOrDefault()?.Mode ?? wikiWatchers.FirstOrDefault()?.Mode ?? "none");
    }

    internal const string TaskWatchOwner = "task-folders";
    internal const string WikiWatchOwner = "wiki-docs";

    /// <summary>Add a live watcher for an API-created project.</summary>
    public bool EnsureWatching(WatchPathEntry entry)
    {
        EnsureWikiWatching(entry);
        return EnsureTaskWatching(entry);
    }

    private bool EnsureTaskWatching(WatchPathEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Path))
        {
            _logger.LogWarning("WatchPath '{Name}' resolved to empty path; skipping watcher", entry.Name);
            return false;
        }

        lock (_lock)
        {
            if (_watchers.Any(w => string.Equals(w.Root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.Path)),
                    StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        try
        {
            Directory.CreateDirectory(entry.Path);
            var watchPath = entry.Path;
            // AGT-4800: archived card folders are not watched. Archived cards
            // are read on demand; a restore makes the folder watched again
            // (ReconcileArchivedCards, RefreshCardWatch).
            var watcher = new SelectiveDirectoryWatcher(
                TaskWatchOwner,
                watchPath,
                directory => IsArchivedCardFolder(watchPath, directory),
                change => HandleChange(watchPath, change.FullPath, change.ChangeType, change.OldFullPath),
                error => HandleWatcherError(entry, error),
                _logger);
            bool added;
            lock (_lock)
            {
                added = !_disposed;
                if (added)
                {
                    _watchers.Add(watcher);
                    _configuredPathCount = Math.Max(_configuredPathCount, _watchers.Count);
                }
            }
            if (!added)
            {
                watcher.Dispose();
                return false;
            }
            _logger.LogInformation(
                "watch-path-activated project={Name} path={Path} directories={Directories} archivedCardsExcluded={Excluded} mode={Mode}",
                entry.Name, entry.Path, watcher.WatchedDirectoryCount, watcher.ExcludedSubtreeCount, watcher.Mode);
            return true;
        }
        catch (Exception ex)
        {
            lock (_lock) _lastError = ex.Message;
            _logger.LogError(ex, "Failed to start watcher for {Path}", entry.Path);
            return false;
        }
    }

    /// <summary>
    /// A watcher error means events may be lost: ask for a rescan. A watcher
    /// that stopped is dropped and started again, so file events resume
    /// without a process restart. If the new start fails, the periodic
    /// archive reconciliation retries it.
    /// </summary>
    private void HandleWatcherError(WatchPathEntry entry, Exception error)
    {
        lock (_lock) _lastError = error.Message;
        _logger.LogWarning(error, "Task folder watcher error for {Path}", entry.Path);
        RaiseWatchError();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.Path));
        SelectiveDirectoryWatcher[] stopped;
        bool restartNow;
        lock (_lock)
        {
            if (_disposed) return;
            stopped = _watchers.Where(watcher => watcher.IsFaulted
                && string.Equals(watcher.Root, root, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (stopped.Length == 0) return;
            foreach (var watcher in stopped) _watchers.Remove(watcher);
            _restartEntries[root] = entry;
            // A watcher that keeps failing right after its start waits for
            // the periodic retry instead of restarting in a tight loop.
            var now = DateTime.UtcNow;
            restartNow = !_restartedAt.TryGetValue(root, out var last) || now - last >= _archiveReconcileInterval;
            if (restartNow) _restartedAt[root] = now;
        }
        foreach (var watcher in stopped)
        {
            try { watcher.Dispose(); }
            catch (Exception ex) { SilentCatch.Note(ex, "TaskWatcherService: faulted watcher dispose"); }
        }
        // Start the replacement off the failed watcher's reader thread.
        if (restartNow) ThreadPool.QueueUserWorkItem(_ => RestartStoppedWatchers());
    }

    private void RestartStoppedWatchers()
    {
        // The timer and an error can both ask; one restart per root at a time.
        lock (_restartGate)
        {
            KeyValuePair<string, WatchPathEntry>[] entries;
            lock (_lock)
            {
                if (_disposed) return;
                entries = _restartEntries.ToArray();
            }
            foreach (var (root, entry) in entries)
            {
                // Recovery owns only task folders; wiki registration follows the current registry.
                if (!EnsureTaskWatching(entry)) continue;
                lock (_lock) _restartEntries.Remove(root);
                _logger.LogInformation("Task folder watcher restarted for {Path}", entry.Path);
                // Changes between the failure and the restart raised no event.
                RaiseWatchError();
            }
        }
    }

    private void RaiseWatchError()
    {
        try { OnWatchError?.Invoke(); }
        catch (Exception ex) { _logger.LogWarning(ex, "OnWatchError subscriber threw"); }
    }

    private static string? WikiWatchPath(WatchPathEntry entry)
    {
        var repositoryRoot = !string.IsNullOrWhiteSpace(entry.RepositoryPath)
            && Directory.Exists(entry.RepositoryPath)
                ? entry.RepositoryPath
                : entry.RootPath;
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot)) return null;
        var docsPath = Path.Combine(repositoryRoot, ProjectDocsService.WikiRel);
        return Directory.Exists(docsPath) ? docsPath : null;
    }

    /// <summary>Reconcile checkout watchers after a saved registry path or identity change.</summary>
    internal void RefreshWikiWatching()
    {
        lock (_wikiRegistrationGate)
        {
            var entries = _scanner.GetWatchPaths();
            var docsPaths = entries.Select(WikiWatchPath).Where(path => path is not null).ToArray();
            SelectiveDirectoryWatcher[] stale;
            lock (_lock)
            {
                stale = _wikiWatchers.Where(watcher =>
                    !docsPaths.Any(path => WatchPathComparison.PathsEqual(watcher.Root, path))).ToArray();
                foreach (var watcher in stale) _wikiWatchers.Remove(watcher);
            }
            foreach (var watcher in stale)
            {
                try { watcher.Dispose(); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to dispose old wiki watcher for {Path}", watcher.Root); }
            }
            foreach (var entry in entries) EnsureWikiWatching(entry);
        }
    }

    private void EnsureWikiWatching(WatchPathEntry entry)
    {
        lock (_wikiRegistrationGate)
        {
            var docsPath = WikiWatchPath(entry);
            if (docsPath is null) return;

            lock (_lock)
            {
                if (_disposed || _wikiWatchers.Any(w => WatchPathComparison.PathsEqual(w.Root, docsPath)))
                    return;
            }

            try
            {
                var watcher = new SelectiveDirectoryWatcher(
                    WikiWatchOwner,
                    docsPath,
                    _ => false,
                    change =>
                    {
                        // A shared checkout can serve multiple projects, and its
                        // current registry name may differ from the registration.
                        foreach (var project in _scanner.GetWatchPaths())
                            if (WatchPathComparison.PathsEqual(WikiWatchPath(project), docsPath))
                                HandleWikiChange(project.Name, change.FullPath);
                    },
                    error =>
                    {
                        lock (_lock) _lastError = error.Message;
                        _logger.LogWarning(error, "Wiki watcher error for {Path}", docsPath);
                    },
                    _logger);
                bool added;
                lock (_lock)
                {
                    added = !_disposed;
                    if (added) _wikiWatchers.Add(watcher);
                }
                if (!added)
                {
                    watcher.Dispose();
                    return;
                }
                _logger.LogInformation("wiki-watch-activated project={Name} path={Path} directories={Directories}",
                    entry.Name, docsPath, watcher.WatchedDirectoryCount);
            }
            catch (Exception ex)
            {
                lock (_lock) _lastError = ex.Message;
                _logger.LogError(ex, "Failed to start wiki watcher for {Path}", docsPath);
            }
        }
    }

    /// <summary>
    /// Cheap read-only watcher health used by the orchestrator context digest.
    /// It deliberately reports the actual active handle count and last observed
    /// event/error instead of inferring health from the static <c>/healthz</c>
    /// response. No paths are exposed in the snapshot.
    /// </summary>
    public TaskWatcherHealthSnapshot GetHealthSnapshot()
    {
        lock (_lock)
        {
            var active = _watchers.Count;
            return new TaskWatcherHealthSnapshot(
                StartedAt: _startedAt,
                ConfiguredPathCount: _configuredPathCount,
                ActiveWatcherCount: active,
                LastEventAt: _lastEvent == DateTime.MinValue ? null : _lastEvent,
                LastError: _lastError,
                Healthy: _startedAt != null
                    && string.IsNullOrWhiteSpace(_lastError)
                    && (_configuredPathCount == 0 || active == _configuredPathCount));
        }
    }

    private DateTime _lastEvent = DateTime.MinValue;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, PendingDispatch> _pendingDispatches = new(PathComparer);
    private readonly Dictionary<string, PendingWikiDispatch> _pendingWikiDispatches =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;
    /// <summary>Watch paths whose task folder watcher stopped and is not running again yet.</summary>
    private readonly Dictionary<string, WatchPathEntry> _restartEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _restartedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _restartGate = new();

    private sealed class PendingDispatch(string path, Timer timer)
    {
        public string Path { get; set; } = path;
        public Timer Timer { get; } = timer;
    }

    private sealed class PendingWikiDispatch(string projectName, string path, Timer timer)
    {
        public string ProjectName { get; } = projectName;
        public string Path { get; set; } = path;
        public Timer Timer { get; } = timer;
    }

    internal void HandleChange(
        string watchPath,
        string path,
        WatcherChangeTypes changeType,
        string? oldPath = null)
    {
        try { OnPathChanged?.Invoke(path); }
        catch (Exception ex) { _logger.LogWarning(ex, "OnPathChanged subscriber threw for {Path}", path); }

        var notify = ShouldNotifyIndexChange(watchPath, path, changeType, oldPath, out var state);
        if (notify) Debounce(path);
        // AGT-4800: a card archived in place (flat layout) stops being
        // watched after this, its last event.
        if (string.Equals(state, TaskStates.Archive, StringComparison.Ordinal)
            && Path.GetDirectoryName(path) is { } cardFolder
            && IsFlatCardFolder(watchPath, cardFolder))
            RefreshCardWatch(watchPath, cardFolder);
    }

    /// <summary>
    /// The exclusion rule of a project's task watcher (AGT-4800): an archived
    /// card folder is not watched. Legacy layout: every card folder under the
    /// <c>7-archive</c> lane. Flat layout: a card folder whose task.json
    /// state is <c>7-archive</c>. Every other folder (lanes, buckets, active
    /// cards, <c>id/</c>, <c>chat/</c>) stays watched with its subtree.
    /// </summary>
    internal bool IsArchivedCardFolder(string watchPath, string directory)
    {
        var parts = RelativeParts(watchPath, directory);
        if (parts is null) return false;
        if (parts.Length == 2 && string.Equals(parts[0], TaskStates.Archive, StringComparison.Ordinal))
            return true;
        if (parts.Length != 3
            || !string.Equals(parts[0], TaskStorageLayout.JobsDirName, StringComparison.OrdinalIgnoreCase))
            return false;

        var taskJson = Path.Combine(directory, "task.json");
        var stamp = ArchivedCardStamp.Read(watchPath, taskJson);
        if (stamp is null || !string.Equals(ReadTaskState(taskJson), TaskStates.Archive, StringComparison.Ordinal))
        {
            _archivedCards.TryRemove(directory, out _);
            return false;
        }
        _archivedCards[directory] = stamp;
        return true;
    }

    /// <summary>
    /// Re-evaluates whether one card folder is watched: an archived card
    /// loses its watches, a restored card gets them back.
    /// </summary>
    internal void RefreshCardWatch(string watchPath, string cardFolder)
    {
        var watcher = FindWatcher(watchPath);
        if (watcher is null) return;
        watcher.Refresh(cardFolder);
        if (watcher.IsWatching(cardFolder)) _archivedCards.TryRemove(cardFolder, out _);
    }

    /// <summary>
    /// Re-checks the archived card folders that are not watched. Only a
    /// folder whose task.json changed since it was excluded is read again, so
    /// a pass over thousands of archived cards costs one metadata read each.
    /// Runs on a timer and when the API restores a card from the archive.
    /// </summary>
    public void ReconcileArchivedCards()
    {
        foreach (var (folder, stamp) in _archivedCards)
        {
            if (_disposed) return;
            try
            {
                if (!Directory.Exists(folder))
                {
                    _archivedCards.TryRemove(folder, out _);
                    continue;
                }
                var current = ArchivedCardStamp.Read(stamp.WatchPath, Path.Combine(folder, "task.json"));
                if (current == stamp) continue;
                RefreshCardWatch(stamp.WatchPath, folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Archived card watch reconciliation failed for {Folder}", folder);
            }
        }
    }

    /// <summary>Whether <paramref name="folder"/> has its own watch in the project's task watcher.</summary>
    internal bool IsWatchingFolder(string watchPath, string folder)
        => FindWatcher(watchPath)?.IsWatching(folder) == true;

    internal SelectiveDirectoryWatcher? FindWatcher(string watchPath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(watchPath));
        lock (_lock)
            return _watchers.FirstOrDefault(w => string.Equals(w.Root, root, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Reads the top-level <c>state</c> of a task.json, or null.</summary>
    internal static string? ReadTaskState(string taskJsonPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(taskJsonPath);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) return null;
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.CurrentDepth == 1 && reader.ValueTextEquals("state"u8))
                {
                    reader.Read();
                    return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }
                reader.Read();
                reader.TrySkip();
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed record ArchivedCardStamp(string WatchPath, long WriteTicks, long Length)
    {
        public static ArchivedCardStamp? Read(string watchPath, string taskJson)
        {
            var info = new FileInfo(taskJson);
            return info.Exists ? new ArchivedCardStamp(watchPath, info.LastWriteTimeUtc.Ticks, info.Length) : null;
        }
    }

    private static bool IsFlatCardFolder(string watchPath, string folder)
        => RelativeParts(watchPath, folder) is { Length: 3 } parts
           && string.Equals(parts[0], TaskStorageLayout.JobsDirName, StringComparison.OrdinalIgnoreCase);

    private static string[]? RelativeParts(string watchPath, string path)
    {
        try
        {
            var relative = Path.GetRelativePath(watchPath, path);
            if (relative == "." || Path.IsPathRooted(relative)) return null;
            var parts = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            return parts.Any(part => part == "..") ? null : parts;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            SilentCatch.Note(ex, "TaskWatcherService: relative path failed");
            return null;
        }
    }

    internal void HandleWikiChange(string projectName, string path)
    {
        if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(path)) return;
        lock (_lock)
        {
            if (_disposed) return;
            if (_pendingWikiDispatches.TryGetValue(projectName, out var pending))
            {
                pending.Path = path;
                pending.Timer.Change(_debounce, Timeout.InfiniteTimeSpan);
                return;
            }

            var timer = new Timer(
                _ => DispatchPendingWiki(projectName),
                null,
                _debounce,
                Timeout.InfiniteTimeSpan);
            _pendingWikiDispatches[projectName] = new PendingWikiDispatch(projectName, path, timer);
        }
    }

    private void DispatchPendingWiki(string projectName)
    {
        PendingWikiDispatch? pending;
        lock (_lock)
        {
            if (_disposed || !_pendingWikiDispatches.Remove(projectName, out pending)) return;
            _lastEvent = DateTime.UtcNow;
        }
        pending.Timer.Dispose();
        _logger.LogDebug("Wiki watcher fired for {Project} {Path}", pending.ProjectName, pending.Path);
        try { OnWikiChanged?.Invoke(pending.ProjectName, pending.Path); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OnWikiChanged subscriber threw for {Project} {Path}", pending.ProjectName, pending.Path);
        }
    }

    /// <summary>
    /// Coalesces bursty FileSystemWatcher events into a single trailing-edge
    /// <see cref="OnJobChanged"/> invocation per task after a quiet window.
    /// Filtering happens before this method so generated sidecars never enter
    /// the task-index invalidation path.
    /// </summary>
    private void Debounce(string path)
    {
        string key;
        lock (_lock)
        {
            if (_disposed) return;
            key = string.Equals(Path.GetFileName(path), "task.json", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(path) ?? path
                : path;
            if (_pendingDispatches.TryGetValue(key, out var pending))
            {
                pending.Path = key;
                pending.Timer.Change(_debounce, Timeout.InfiniteTimeSpan);
                return;
            }

            var timer = new Timer(
                _ => DispatchPending(key),
                null,
                _debounce,
                Timeout.InfiniteTimeSpan);
            _pendingDispatches[key] = new PendingDispatch(key, timer);
        }
    }

    private void DispatchPending(string key)
    {
        PendingDispatch? pending;
        lock (_lock)
        {
            if (_disposed || !_pendingDispatches.Remove(key, out pending)) return;
            _lastEvent = DateTime.UtcNow;
        }
        pending.Timer.Dispose();

        _logger.LogDebug("Watcher fired for {Path}", pending.Path);
        // FileSystemWatcher delivers callbacks on the thread pool. An
        // unhandled exception escaping a subscriber goes through
        // AppDomain.UnhandledException and terminates the host - the
        // silent-kill class we are guarding against. Log and swallow so a
        // single bad subscriber cannot crash the process.
        try { OnJobChanged?.Invoke(pending.Path); }
        catch (Exception ex) { _logger.LogWarning(ex, "OnJobChanged subscriber threw for {Path}", pending.Path); }
    }

    private void DisposeResources()
    {
        SelectiveDirectoryWatcher[] watchers;
        SelectiveDirectoryWatcher[] wikiWatchers;
        Timer[] timers;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            watchers = _watchers.ToArray();
            wikiWatchers = _wikiWatchers.ToArray();
            timers = _pendingDispatches.Values.Select(p => p.Timer)
                .Concat(_pendingWikiDispatches.Values.Select(p => p.Timer))
                .Concat(_archiveReconcileTimer is null ? [] : [_archiveReconcileTimer])
                .ToArray();
            _archiveReconcileTimer = null;
            _watchers.Clear();
            _wikiWatchers.Clear();
            _pendingDispatches.Clear();
            _pendingWikiDispatches.Clear();
        }
        foreach (var timer in timers) timer.Dispose();
        foreach (var watcher in watchers)
        {
            try { watcher.Dispose(); }
            catch (Exception ex) { SilentCatch.Note(ex, "TaskWatcherService: watcher dispose"); }
        }
        foreach (var watcher in wikiWatchers)
        {
            try { watcher.Dispose(); }
            catch (Exception ex) { SilentCatch.Note(ex, "TaskWatcherService: wiki watcher dispose"); }
        }
    }

    public override void Dispose()
    {
        DisposeResources();
        base.Dispose();
    }

    /// <summary>
    /// Decides whether a filesystem event can change a cached
    /// <see cref="TaskInfo"/>. Only task.json content and task-folder
    /// structural moves/deletes qualify. Generated sidecars, logs, results,
    /// lifecycle output and index mirrors are intentionally excluded: API
    /// writers invalidate synchronously, while genuinely external edits are
    /// covered by the background folder-stamp reconciliation.
    ///
    /// Task-local <c>lastProgressAt</c> and <c>contextUsage</c> telemetry is
    /// excluded after the first observation. Neither field is projected into
    /// <see cref="TaskInfo"/>; treating each activity flush as a board mutation
    /// caused a full workspace scan feedback loop.
    /// </summary>
    internal bool ShouldNotifyIndexChange(
        string watchPath,
        string path,
        WatcherChangeTypes changeType,
        string? oldPath = null)
        => ShouldNotifyIndexChange(watchPath, path, changeType, oldPath, out _);

    /// <param name="state">The task.json state when a changed task.json was read, else null.</param>
    private bool ShouldNotifyIndexChange(
        string watchPath,
        string path,
        WatcherChangeTypes changeType,
        string? oldPath,
        out string? state)
    {
        state = null;
        if (string.IsNullOrWhiteSpace(watchPath) || string.IsNullOrWhiteSpace(path)) return false;

        if (string.Equals(Path.GetFileName(path), "task.json", StringComparison.OrdinalIgnoreCase))
        {
            if (changeType == WatcherChangeTypes.Deleted)
            {
                _taskIndexSignatures.TryRemove(path, out _);
                return true;
            }

            if (!string.IsNullOrWhiteSpace(oldPath)
                && !string.Equals(oldPath, path, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
            {
                _taskIndexSignatures.TryRemove(oldPath, out _);
            }

            var signature = ComputeTaskIndexSignature(path, out state);
            if (signature == null) return true; // partial/locked write: fail open
            if (_taskIndexSignatures.TryGetValue(path, out var previous)
                && string.Equals(previous, signature, StringComparison.Ordinal))
                return false;
            _taskIndexSignatures[path] = signature;
            return true;
        }

        if (changeType is WatcherChangeTypes.Deleted or WatcherChangeTypes.Renamed)
            return IsTaskFolderPath(watchPath, path)
                   || (!string.IsNullOrWhiteSpace(oldPath) && IsTaskFolderPath(watchPath, oldPath));

        return false;
    }

    internal static string? ComputeTaskIndexSignature(string taskJsonPath)
        => ComputeTaskIndexSignature(taskJsonPath, out _);

    private static string? ComputeTaskIndexSignature(string taskJsonPath, out string? state)
    {
        state = null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(taskJsonPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var signature = new StringBuilder();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "state", StringComparison.Ordinal)
                    && property.Value.ValueKind == JsonValueKind.String)
                    state = property.Value.GetString();
                if (string.Equals(property.Name, "lastProgressAt", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(property.Name, "contextUsage", StringComparison.OrdinalIgnoreCase))
                    continue;
                signature.Append(property.Name.Length).Append(':').Append(property.Name)
                    .Append('=').Append(property.Value.GetRawText()).Append(';');
            }
            return signature.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsTaskFolderPath(string watchPath, string path)
    {
        try
        {
            var relative = Path.GetRelativePath(watchPath, path);
            if (relative == "." || Path.IsPathRooted(relative)) return false;
            var parts = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(part => part == "..")) return false;

            // Legacy: <root>/<lane>/<slug>. Flat: <root>/tasks/<bucket>/<key>.
            return parts.Length == 2 && TaskStates.All.Contains(parts[0], StringComparer.Ordinal)
                   || parts.Length == 3
                   && string.Equals(parts[0], TaskStorageLayout.JobsDirName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Read-only health projection for <see cref="TaskWatcherService"/>.</summary>
public sealed record TaskWatcherHealthSnapshot(
    DateTime? StartedAt,
    int ConfiguredPathCount,
    int ActiveWatcherCount,
    DateTime? LastEventAt,
    string? LastError,
    bool Healthy);
