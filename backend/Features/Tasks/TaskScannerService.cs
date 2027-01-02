using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentStudio.Runner;

namespace AgentStudio.Tasks;

/// <summary>
/// Discovery + read surface for jobs on disk. Resolves the configured
/// watch paths (with the <c>.orchestrator.yml</c> pointer flow), scans
/// the state subfolders into <see cref="TaskInfo"/> records, hydrates
/// the per-job detail view (status / prompt / context-usage / log /
/// summary state), and serves read-only file lookups including the
/// <c>attachments/</c> and <c>results/</c> binary mirrors.
///
/// Writes against <c>task.json</c> live in the sibling services in this
/// folder: <see cref="TaskStateMachine"/> for folder moves,
/// <see cref="TaskMutationService"/> for field-level edits and
/// attachments, and <see cref="TaskSessionLog"/> for session telemetry.
/// </summary>
public partial class TaskScannerService : ITaskScanner
{
    private readonly object _fullScanGate = new();
    private long _rawScanCalls;
    internal long RawScanCalls => Interlocked.Read(ref _rawScanCalls);
    private const int ScanParallelism = 4;
    private readonly IConfiguration _config;
    private readonly ILogger<TaskScannerService> _logger;
    private readonly SummaryGenerationService _summaryService;
    private readonly PipelineExecutionLog? _pipelineLog;
    private readonly TimeProvider _time;
    private readonly FileGenerationIndex? _fileGenerationIndex;
    private readonly AgentStudio.Registry.ProjectRegistry? _projectRegistry;

    /// <summary>
    /// Optional in-memory snapshot cache. Wired by DI through
    /// <see cref="SetIndexCache"/> after both services are constructed
    /// (avoids the constructor cycle: cache needs scanner for raw reads,
    /// scanner needs cache for hot-path reads).
    /// </summary>
    private TaskIndexCache? _indexCache;
    private JobStatsMetadataCache? _statsMetadataCache;
    private readonly ConcurrentDictionary<string, ArchivedFolderSnapshot> _archivedFolders =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// Live-folder memo. The dominant per-scan cost is the ~406 live folders, each
    /// re-reading and re-parsing <c>task.json</c> and tail-scanning
    /// <c>cli-output.log</c> and <c>session-events.jsonl</c> on every ~14s refresh.
    /// This gates those expensive steps behind a cheap folder fingerprint: on a
    /// hit the previous <see cref="TaskInfo"/> is reused wholesale. The
    /// fingerprint is exactly the set of stats <see cref="GetLastActivityTime"/>
    /// already pays, so a hit costs only those probes. Marker files (quota-wait,
    /// pending-intent, lifecycle, steer-pending, park) are deliberately NOT
    /// fingerprinted — they are rewritten in place without touching the tracked
    /// stats — so <see cref="ApplyVolatileMarkers"/> re-reads and re-applies their
    /// derived fields on every hit.
    /// </summary>
    private readonly ConcurrentDictionary<string, LiveFolderSnapshot> _liveFolders =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed record ArchivedFolderSnapshot(
        long TaskJsonLength,
        DateTime TaskJsonWriteUtc,
        long ArchiveManifestLength,
        DateTime ArchiveManifestWriteUtc,
        TaskInfo Task);

    private sealed record LiveFolderFingerprint(
        long TaskJsonLength, DateTime TaskJsonWriteUtc,
        DateTime JobDirWriteUtc,
        DateTime LogsDirWriteUtc, DateTime ResultsDirWriteUtc, DateTime AttachmentsDirWriteUtc,
        DateTime StatusMdWriteUtc,
        long CliOutputLength, DateTime CliOutputWriteUtc,
        long SessionEventsLength, DateTime SessionEventsWriteUtc,
        long ArchiveManifestLength, DateTime ArchiveManifestWriteUtc);

    private sealed record LiveFolderSnapshot(LiveFolderFingerprint Fingerprint, TaskInfo Task);

    /// <summary>
    /// Window <see cref="TaskFolderMemoPolicy"/> judges a folder fingerprint
    /// against. Overridable so tests can pin the decision instead of racing the
    /// filesystem clock; production leaves it at the policy default.
    /// </summary>
    private readonly TimeSpan _folderMemoTimestampGranularity;

    /// <summary>
    /// Watch paths that resolved to a non-existent folder and have already
    /// been warned about. <see cref="ScanAllJobsRaw"/> runs on every cache
    /// refresh, which a busy job's FileSystemWatcher churn can trigger many
    /// times per second; without this latch the "Watch path does not exist"
    /// warning spammed the api log endlessly and buried the real crash cause
    /// in the last seconds before a silent host death (observed 2026-06-02
    /// against the misconfigured Runbook watch path). Warn once per path; a
    /// path that later reappears is removed so a fresh disappearance still
    /// surfaces. Concurrent because the scan fans out across cache readers.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _warnedMissingWatchPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Invalid phase metadata is persisted until a mutation repairs the task.
    /// A full index refresh may inspect that same task many times per second,
    /// so warn once per task/state/value tuple instead of once per scan.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _warnedInvalidPhases = new(StringComparer.OrdinalIgnoreCase);

    public TaskScannerService(
        IConfiguration config,
        ILogger<TaskScannerService> logger,
        SummaryGenerationService summaryService,
        FileGenerationIndex? fileGenerationIndex = null,
        AgentStudio.Registry.ProjectRegistry? projectRegistry = null,
        TimeSpan? folderMemoTimestampGranularity = null,
        PipelineExecutionLog? pipelineLog = null,
        TimeProvider? timeProvider = null)
    {
        _config = config;
        _logger = logger;
        _summaryService = summaryService;
        _pipelineLog = pipelineLog;
        _time = timeProvider ?? TimeProvider.System;
        _fileGenerationIndex = fileGenerationIndex;
        _projectRegistry = projectRegistry;
        _folderMemoTimestampGranularity =
            folderMemoTimestampGranularity ?? TaskFolderMemoPolicy.DefaultTimestampGranularity;
    }

    /// <summary>
    /// Late-binds the cache so <see cref="ScanAllJobs"/> can serve from
    /// memory. Called once at startup from Program.cs after the cache
    /// singleton has been resolved. Without this call the scanner stays
    /// in pre-Cycle-1 disk-walk-on-every-read mode (the existing tests
    /// that build a scanner directly continue to work without a cache).
    /// </summary>
    public void SetIndexCache(TaskIndexCache cache) => _indexCache = cache;

    internal IDisposable? BeginIndexWork(string caller, bool onlyIfUnattributed = false) =>
        _indexCache?.Work?.Begin(caller, onlyIfUnattributed);

    /// <summary>Waits asynchronously for the first index publication before a startup scan.</summary>
    public Task WaitForFirstPublicationAsync(CancellationToken cancellationToken)
        => _indexCache?.WaitForFirstPublicationAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>Resident identity facts for create admission; only a cold index waits for its first publication.</summary>
    public IReadOnlyList<TaskInfo> GetResidentIdentityFacts()
        => _indexCache is null || _indexCache.Generation == 0
            ? ScanAllJobsWithArchive()
            : _indexCache.GetAllResidentTasks();

    private AgentStudio.Runner.MonolithOrchestrationStore? _orchestration;

    public void SetOrchestrationStore(AgentStudio.Runner.MonolithOrchestrationStore store)
        => _orchestration = store;

    private bool IsWaitingForEngine(string folder, string projectId, string taskId, string state)
    {
        var runId = EngineDecisionWaitMarker.Read(folder);
        return runId is not null && (_orchestration?.CanBlockCard(runId, projectId, taskId, state) ?? true);
    }

    /// <summary>
    /// Version stamp of the currently published index snapshot, or 0 when no
    /// cache is wired (test fixtures on the direct disk-walk path). Read it
    /// after a scan so request-scoped projections can memoize against it. It
    /// never triggers a refresh on its own.
    /// </summary>
    public long SnapshotGeneration => _indexCache?.Generation ?? 0;

    public void SetStatsMetadataCache(JobStatsMetadataCache cache) => _statsMetadataCache = cache;

    /// <summary>
    /// Invalidates the in-memory snapshot, if a cache is wired. Mutation
    /// services call this right after a folder move / task.json rewrite so
    /// the next read sees the change synchronously rather than waiting for
    /// the FileSystemWatcher's debounce window. No-op when no cache is
    /// registered (test fixtures that build the scanner directly).
    ///
    /// <para>When the write runs inside a client's write request
    /// (<see cref="AgentStudio.Clients.AmbientClient"/>), the mutation is
    /// recorded for that client: its board reads wait for it, nobody else's
    /// do (AGT-3088).</para>
    /// </summary>
    public void InvalidateCache(
        [CallerMemberName] string callerMemberName = "",
        [CallerFilePath] string callerFilePath = "",
        string? changedPath = null)
    {
        _indexCache?.Invalidate(
            TaskIndexCache.InvalidationSource.Mutation,
            callerMemberName,
            callerFilePath,
            clientId: AgentStudio.Clients.AmbientClient.Id,
            changedPath: changedPath);
        _statsMetadataCache?.Invalidate();
    }

    /// <summary>Reconcile one watch path when a caller reports a task change
    /// without the changed card folder. The folder index probes stamps and
    /// reloads only changed cards; it does not start a raw workspace scan.</summary>
    internal void InvalidateIndexForExternalTaskChange(string watchPath)
        => _indexCache?.Invalidate(TaskIndexCache.InvalidationSource.External,
            changedPath: watchPath);

    /// <summary>
    /// Takes one published index generation for a board read without running
    /// a disk walk on the caller's thread (AGT-3088). Null when no cache is
    /// wired; the caller then keeps the direct disk-walk path.
    /// </summary>
    public async ValueTask<TaskIndexPublication?> AcquireBoardReadAsync(
        string? clientId, CancellationToken cancellationToken)
        => _indexCache is null
            ? null
            : await _indexCache.AcquireBoardReadAsync(clientId, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The non-waiting board acquire (S5). False only on a cold start with a
    /// cache wired: the first publication has been started in the background
    /// and the caller may answer from the persisted board instead of waiting.
    /// True with a null publication when no cache is wired.
    /// </summary>
    public bool TryAcquireBoardRead(out TaskIndexPublication? publication)
    {
        publication = _indexCache?.TryAcquireBoardRead();
        return _indexCache is null || publication is not null;
    }

    /// <summary>The published generation without refreshing, or null before the first one.</summary>
    public TaskIndexPublication? TryGetPublishedBoard() => _indexCache?.TryGetPublished();

    /// <summary>A board read was answered from the persisted board; see <see cref="TaskIndexCache.NoteRestoredBoardServed"/>.</summary>
    public void NoteRestoredBoardServed() => _indexCache?.NoteRestoredBoardServed();

    /// <summary>
    /// Pins <paramref name="publication"/> for the current flow: every index
    /// read below it answers from that generation. Call it from the request
    /// method itself so the pin flows into the rest of the request.
    /// </summary>
    public IDisposable PinBoardRead(TaskIndexPublication? publication)
        => publication is null || _indexCache is null ? NoPin.Instance : _indexCache.Pin(publication);

    /// <summary>
    /// Returns a read model derived from the live and archive partitions of
    /// one generation, built once per (name, version, generation) and shared
    /// by every caller. Without a cache it is rebuilt from a raw walk on each
    /// call, matching the uncached scan semantics.
    /// </summary>
    public T ReadPerGeneration<T>(string name, long version, Func<TaskIndexPublication, T> build)
        where T : class
    {
        if (_indexCache != null) return _indexCache.GetDerived(name, version, build);
        var all = ScanAllJobsRaw();
        var live = all.Where(task => !string.Equals(task.State, TaskStates.Archive, StringComparison.Ordinal))
            .ToImmutableList();
        var archive = all.Where(task => string.Equals(task.State, TaskStates.Archive, StringComparison.Ordinal))
            .ToImmutableList();
        return build(new TaskIndexPublication(
            live,
            archive,
            TaskReferenceIndex.Build(all),
            TaskReferenceIndex.Build(live.Concat(archive).Where(task => !task.Fixture)),
            0));
    }

    public T ReadPublishedGeneration<T>(string name, long version,
        Func<TaskIndexPublication, T> build) where T : class
        => _indexCache is null
            ? ReadPerGeneration(name, version, build)
            : _indexCache.GetDerivedPublished(name, version, build);

    private sealed class NoPin : IDisposable
    {
        public static readonly NoPin Instance = new();
        public void Dispose() { }
    }

    /// <summary>Publish one durable mutation to the cache-only core projection.</summary>
    public void PublishCoreFromFolder(string folder, string watchPath, string projectName, string state,
        bool onBoard = true)
    {
        if (_indexCache is null) return;
        var entry = new WatchPathEntry { Name = projectName, Path = watchPath };
        _indexCache.PublishCoreFromFolder(folder, () => ReadFolderForPublication(folder, entry, state), onBoard);
    }

    /// <summary>Publish a routing edit to both resident projections after its durable write.</summary>
    public void PublishRoutingFromFolder(string folder, string watchPath, string projectName, string state)
    {
        if (_indexCache is null) return;
        var entry = new WatchPathEntry { Name = projectName, Path = watchPath };
        _indexCache.PublishRoutingFromFolder(folder,
            () => ScanJobFolder(folder, entry, state, bypassMemo: true));
    }

    /// <summary>
    /// AGT-5691: publish a write to a card's own file that changes neither its
    /// lane, its identity nor its references, so that no reader waits for a
    /// refresh of every card. A folder the index does not know invalidates it.
    /// </summary>
    internal void PublishRoutingFromKnownFolder(string folder)
    {
        if (FindResidentByFolder(folder) is { } known)
            PublishRoutingFromFolder(folder, known.WatchPath, known.ProjectName, known.State);
        else
            InvalidateCache();
    }

    /// <summary>
    /// AGT-5691: publish cards whose routing one write changed together, such as
    /// their positions in a lane, in one publication.
    /// </summary>
    internal void PublishRouting(IReadOnlyList<TaskInfo> cards)
    {
        if (_indexCache is null || cards.Count == 0) return;
        var watchPaths = GetWatchPaths();
        _indexCache.PublishRoutingFromFolders(cards
            .Select(card => (card.FolderPath, (Func<TaskInfo?>)(() => ReadCurrentCard(card, watchPaths)))).ToList());
    }

    /// <summary>Publish a newly created card into the resident board and core indexes.</summary>
    public void PublishCreatedFromFolder(string folder, string watchPath, string projectName, string state)
    {
        // The stats index has its own archived-inclusive snapshot. The old
        // InvalidateCache call dirtied it as well as the board index; keep that
        // contract when publishing a new card directly into the board.
        _statsMetadataCache?.Invalidate();
        if (_indexCache is null) return;
        var entry = new WatchPathEntry { Name = projectName, Path = watchPath };
        var info = ScanJobFolder(folder, entry, state, bypassMemo: true);
        if (info is not null) _indexCache.PublishCreatedMutation(info);
        else _indexCache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
    }

    /// <summary>
    /// AGT-5318: publish a lane move of a card that keeps its folder into the
    /// resident board and core indexes, without dirtying the whole index.
    /// Falls back to the full invalidation and core publication when the card
    /// cannot be read or is not in the published generation.
    /// </summary>
    public void PublishMovedFromFolder(string folder, string watchPath, string projectName, string state)
    {
        _statsMetadataCache?.Invalidate();
        if (_indexCache is null) return;
        var entry = new WatchPathEntry { Name = projectName, Path = watchPath };
        var info = ScanJobFolder(folder, entry, state, bypassMemo: true);
        if (info is not null && _indexCache.PublishMovedMutation(info)) return;
        InvalidateCache();
        PublishCoreFromFolder(folder, watchPath, projectName, state);
    }

    public void RemoveCore(TaskInfo info) => _indexCache?.RemoveCore(info);

    public void RemoveCoreByFolder(string folder) => _indexCache?.RemoveCoreByFolder(folder);

    public TaskInfo? FindPublishedJob(string jobId, string? watchPath = null)
        => _indexCache is null ? FindJob(jobId, watchPath)
            : _indexCache.GetDetailFacts(jobId, watchPath).Info;

    public void PublishCoreFromKnownFolder(string folder, bool onBoard = true)
    {
        var known = _indexCache?.GetCoreByFolder(folder);
        if (known is not null)
            PublishCoreFromFolder(folder, known.WatchPath, known.ProjectName, known.State, onBoard);
    }

    public void MoveCoreFromKnownFolder(string sourceFolder, string targetFolder,
        string watchPath, string state)
        => MoveCoreFromFolder(sourceFolder, targetFolder, watchPath,
            _indexCache?.GetCoreByFolder(sourceFolder)?.ProjectName ?? Path.GetFileName(watchPath), state);

    public Action BeginCoreMove(TaskInfo source) =>
        _indexCache?.BeginCoreMove(source) ?? (() => { });

    public void MoveCoreFromFolder(string sourceFolder, string targetFolder,
        string watchPath, string projectName, string state)
    {
        _indexCache?.MoveCoreFromFolder(sourceFolder, targetFolder, () =>
        {
            var entry = new WatchPathEntry
            {
                Name = projectName, Path = watchPath
            };
            return ReadFolderForPublication(targetFolder, entry, state);
        });
    }

    private static string? ReadArchiveState(string jobDir)
    {
        var path = Path.Combine(jobDir, "archive-manifest.json");
        if (!TaskIndexWork.Exists(path)) return null;
        try
        {
            // Sidecars are re-read per task on every scan; an oversized one
            // is treated like an unreadable one (AGT-2991).
            var raw = TaskIndexWork.ReadBoundedText(path, BoundedFileRead.SidecarBytes);
            if (raw is null) return null;
            using var manifest = JsonDocument.Parse(raw);
            return manifest.RootElement.TryGetProperty("restoredAt", out var restoredAt)
                   && restoredAt.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
                ? "hot-restored"
                : "cold";
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public List<WatchPathEntry> GetWatchPaths()
    {
        var raw = _config.GetSection("WatchPaths").Get<List<WatchPathEntry>>() ?? [];
        var resolved = new List<WatchPathEntry>(raw.Count);
        foreach (var entry in raw)
        {
            var resolvedEntry = ResolveWatchPath(entry);
            if (!string.IsNullOrWhiteSpace(resolvedEntry.Path))
                resolved.Add(resolvedEntry);
        }

        // WatchPaths is bootstrap compatibility only. API-created projects are
        // registry records and must be readable without a settings edit or restart.
        if (_projectRegistry != null)
        {
            var allRegistryProjects = _projectRegistry.List();
            var registryProjects = allRegistryProjects.Where(p => !p.Archived).ToList();
            var activeStorage = registryProjects.Select(ResolveRegistryStorageLocation)
                .Where(path => path != null).Select(NormalizeWatchPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var archivedStorage = allRegistryProjects.Where(p => p.Archived)
                .Select(ResolveRegistryStorageLocation).Where(path => path != null)
                .Select(NormalizeWatchPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var archivedNames = allRegistryProjects.Where(p => p.Archived)
                .Select(p => p.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A legacy configured path must not resurrect an archived registry project.
            resolved.RemoveAll(entry => !activeStorage.Contains(NormalizeWatchPath(entry.Path))
                && (archivedStorage.Contains(NormalizeWatchPath(entry.Path)) || archivedNames.Contains(entry.Name)));
            for (var i = 0; i < resolved.Count; i++)
            {
                var project = registryProjects.FirstOrDefault(p => string.Equals(
                    NormalizeWatchPath(ResolveRegistryStorageLocation(p)), NormalizeWatchPath(resolved[i].Path),
                    StringComparison.OrdinalIgnoreCase));
                if (project != null)
                {
                    resolved[i] = resolved[i] with
                    {
                        Name = project.DisplayName,
                        RootPath = project.RootPath ?? resolved[i].RootPath,
                        RepositoryPath = project.RepositoryPath ?? resolved[i].RepositoryPath,
                    };
                }
            }

            foreach (var project in registryProjects)
            {
                var storageLocation = ResolveRegistryStorageLocation(project);
                if (storageLocation == null)
                {
                    _logger.LogWarning(
                        "registry-project-storage-skipped projectId={ProjectId} storage={Storage} reason=path-not-absolute",
                        project.Id, project.StorageLocation);
                    continue;
                }

                if (resolved.Any(entry => string.Equals(
                        NormalizeWatchPath(entry.Path), NormalizeWatchPath(storageLocation),
                        StringComparison.OrdinalIgnoreCase)))
                    continue;

                resolved.Add(new WatchPathEntry
                {
                    Name = project.DisplayName,
                    Path = storageLocation,
                    RootPath = project.RootPath ?? "",
                    RepositoryPath = project.RepositoryPath ?? "",
                });
            }
        }
        return resolved;
    }

    private static string NormalizeWatchPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "" : path.Replace('\\', '/').TrimEnd('/');

    /// <summary>
    /// Registry storage is expected to be absolute. Older malformed records can
    /// contain a separator-stripped relative value such as
    /// <c>C:Projectsquality-studio.orchestratorjobs</c>. When the record still
    /// has an absolute project root, recover the legacy store from that root;
    /// otherwise reject the record so startup writers cannot materialise it in
    /// the backend working directory.
    /// </summary>
    private static string? ResolveRegistryStorageLocation(ProjectRecord project)
    {
        if (TryResolveAbsolutePath(project.StorageLocation, basePath: null, out var absolute))
            return absolute;

        if (!string.IsNullOrWhiteSpace(project.RootPath)
            && TryResolveAbsolutePath(
                Path.Combine(project.RootPath, ".orchestrator", "jobs"),
                basePath: null,
                out var legacyStore))
            return legacyStore;

        return null;
    }

    /// <summary>
    /// Resolves a watch path entry's effective task folder. Resolution order:
    /// 1. If <c>Path</c> is explicitly set in config, join a relative value to
    ///    the absolute <c>RootPath</c>, then canonicalise the result.
    /// 2. Otherwise, if <c>RootPath</c> contains <c>.orchestrator.yml</c> with a <c>projectKey</c>,
    ///    resolve to <c>&lt;TaskRepository&gt;/projects/&lt;projectKey&gt;</c>.
    ///    The central <c>TaskRepository</c> path comes from app configuration.
    /// 3. Otherwise, fall back to <c>&lt;RootPath&gt;/.orchestrator/jobs</c> (legacy layout).
    /// </summary>
    private WatchPathEntry ResolveWatchPath(WatchPathEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Path))
        {
            if (TryResolveAbsolutePath(entry.Path, entry.RootPath, out var absolutePath))
                return entry with { Path = absolutePath };

            _logger.LogWarning(
                "watch-path-skipped name={Name} path={Path} rootPath={RootPath} reason=path-not-absolute",
                entry.Name, entry.Path, entry.RootPath);
            return entry with { Path = "" };
        }
        if (string.IsNullOrWhiteSpace(entry.RootPath)) return entry;

        var pointerPath = Path.Combine(entry.RootPath, ".orchestrator.yml");
        if (File.Exists(pointerPath))
        {
            try
            {
                var pointer = ReadOrchestratorPointer(pointerPath);
                var taskRepository = _config["TaskRepository"];
                if (!string.IsNullOrWhiteSpace(pointer.ProjectKey) && !string.IsNullOrWhiteSpace(taskRepository))
                {
                    var combined = Path.Combine(taskRepository, "projects", pointer.ProjectKey);
                    if (TryResolveAbsolutePath(combined, basePath: null, out var absolutePath))
                        return entry with { Path = absolutePath };
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read pointer {Pointer} — falling back to legacy layout", pointerPath);
            }
        }

        var legacy = Path.Combine(entry.RootPath, ".orchestrator", "jobs");
        if (TryResolveAbsolutePath(legacy, basePath: null, out var absoluteLegacy))
            return entry with { Path = absoluteLegacy };

        _logger.LogWarning(
            "watch-path-skipped name={Name} rootPath={RootPath} reason=legacy-path-not-absolute",
            entry.Name, entry.RootPath);
        return entry with { Path = "" };
    }

    private static bool TryResolveAbsolutePath(string? configuredPath, string? basePath, out string absolutePath)
    {
        absolutePath = "";
        if (string.IsNullOrWhiteSpace(configuredPath)) return false;

        try
        {
            var candidate = configuredPath.Trim();
            if (!Path.IsPathFullyQualified(candidate))
            {
                if (string.IsNullOrWhiteSpace(basePath) || !Path.IsPathFullyQualified(basePath))
                    return false;
                candidate = Path.Combine(basePath, candidate);
            }

            // Join first, then canonicalise. Sanitising an unjoined path as a
            // filename removes directory separators and turns the remainder
            // into a backend-CWD-relative folder.
            absolutePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            return Path.IsPathFullyQualified(absolutePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private record OrchestratorPointer(string ProjectKey);

    /// <summary>
    /// Minimal YAML key:value parser for the flat <c>.orchestrator.yml</c> pointer schema.
    /// Currently only <c>projectKey</c> is read.
    /// </summary>
    private static OrchestratorPointer ReadOrchestratorPointer(string path)
    {
        string projectKey = "";
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim().Trim('"', '\'');
            if (key == "projectKey") projectKey = value;
        }
        return new OrchestratorPointer(projectKey);
    }

    /// <summary>
    /// Returns all jobs across configured watch paths. Cycle-1 hot-path
    /// optimization: when a <see cref="TaskIndexCache"/> is registered (the
    /// production case), this returns the cached snapshot in O(1); the
    /// cache refreshes itself on FileSystemWatcher events and on explicit
    /// invalidation from mutation services. Tests that build the scanner
    /// directly (no cache wired) keep the original disk-walk semantics.
    /// </summary>
    public List<TaskInfo> ScanAllJobs()
    {
        if (_indexCache != null)
        {
            // ImmutableList -> List materialization is cheap (copy of refs).
            // Callers that mutate the result still get isolation.
            var snapshot = _indexCache.GetSnapshot();
            TaskIndexWork.SnapshotRows(snapshot.Count);
            return snapshot.ToList();
        }
        return ScanAllJobsRaw();
    }

    /// <summary>
    /// Returns the live task snapshot used by automated pickup, recovery,
    /// review, supervisor, and maintenance scans. Explicit E2E fixtures remain
    /// available through <see cref="ScanAllJobs"/> for opted-in API reads, but
    /// they never participate in background automation.
    /// </summary>
    public List<TaskInfo> ScanAllAutomationJobs()
        => ScanAllJobs().Where(task => !task.Fixture).ToList();

    /// <summary>
    /// Returns only the terminal <c>7-archive</c> tasks, slim-hydrated. Mirrors
    /// <see cref="ScanAllJobs"/>: when a <see cref="TaskIndexCache"/> is wired
    /// (production) this is an O(1) read of the archive partition the cache
    /// already built from its single shared disk walk; tests without a cache
    /// fall back to filtering a fresh raw scan. Powers the paged
    /// <c>GET /api/tasks/archive</c> read endpoint (ASS-1727) - the board
    /// responses deliberately exclude this lane, so it has its own read path.
    /// </summary>
    public List<TaskInfo> ScanArchivedJobs()
    {
        if (_indexCache != null)
        {
            return _indexCache.GetArchiveSnapshot().ToList();
        }
        return ScanAllJobsRaw()
            .Where(j => string.Equals(j.State, TaskStates.Archive, StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>
    /// AGT-2029 — the live board snapshot plus the terminal <c>7-archive</c>
    /// lane, in one list. <see cref="ScanAllJobs"/> deliberately omits archive
    /// (hundreds of terminal cards would bloat every poll), but a waits-on
    /// dependency is fulfilled once its target reaches <c>6-completed</c> OR
    /// <c>7-archive</c>, so cross-project fulfillment resolution must be able to
    /// see archived targets. Cache-backed: O(1) read of the two partitions the
    /// index cache already built; without a cache a single raw walk already
    /// includes archive, so this avoids the double disk walk that
    /// <c>ScanAllJobs().Concat(ScanArchivedJobs())</c> would cost in tests.
    /// </summary>
    public List<TaskInfo> ScanAllJobsWithArchive()
    {
        if (_indexCache != null)
        {
            var (live, archived) = _indexCache.GetSnapshotPartitions();
            TaskIndexWork.SnapshotRows(live.Count + archived.Count);
            var combined = new List<TaskInfo>(live.Count + archived.Count);
            combined.AddRange(live);
            combined.AddRange(archived);
            return combined;
        }
        // No cache (tests / recovery): the raw disk walk already slim-hydrates
        // the 7-archive lane, so it is archive-inclusive by construction.
        return ScanAllJobsRaw();
    }

    /// <summary>Archive-inclusive task facts for background indexers. Wait for
    /// a pending folder refresh so a task event joins the newest publication.</summary>
    internal List<TaskInfo> ScanAllJobsWithArchiveForBackgroundIndex()
    {
        if (_indexCache is null) return ScanAllJobsRaw();
        var (live, archived) = _indexCache.GetCleanSnapshotPartitions();
        var combined = new List<TaskInfo>(live.Count + archived.Count);
        combined.AddRange(live);
        combined.AddRange(archived);
        return combined;
    }

    /// <summary>Archive-inclusive counterpart of <see cref="ScanAllAutomationJobs"/>.</summary>
    public List<TaskInfo> ScanAllAutomationJobsWithArchive()
        => ScanAllJobsWithArchive().Where(task => !task.Fixture).ToList();

    /// <summary>Project-scoped automation snapshot, including archived tasks.</summary>
    public List<TaskInfo> ScanAutomationJobsWithArchive(string watchPath)
    {
        using var work = BeginIndexWork("project-filter", onlyIfUnattributed: true);
        if (_indexCache is null) return ScanWatchPathRaw(watchPath).Where(task => !task.Fixture).ToList();
        var (live, archived) = _indexCache.GetSnapshotPartitions();
        TaskIndexWork.FilterRows(live.Count + archived.Count);
        return live.Concat(archived).Where(task => !task.Fixture
            && WatchPathComparison.PathsEqual(task.WatchPath, watchPath)).ToList();
    }

    /// <summary>
    /// Returns the reverse-reference graph built for the current task snapshot.
    /// Production reads reuse the graph published by <see cref="TaskIndexCache"/>
    /// instead of rebuilding it on every claim poll or endpoint request.
    /// </summary>
    public TaskReferenceIndex GetCoreReferenceIndex() =>
        _indexCache?.GetCoreReferenceIndex() ?? GetReferenceIndex();

    public long CoreDependencyGeneration => _indexCache?.CoreDependencyGeneration ?? 0;

    public TaskReferenceIndex GetReferenceIndex()
    {
        return _indexCache?.GetReferenceIndex()
               ?? TaskReferenceIndex.Build(ScanAllJobsRaw());
    }

    /// <summary>
    /// Returns live tasks and their archive-inclusive reference graph from one
    /// cache generation. The uncached compatibility path also performs only
    /// one raw scan.
    /// </summary>
    public (IReadOnlyList<TaskInfo> Live, TaskReferenceIndex References)
        GetLiveSnapshotWithReferenceIndex()
    {
        if (_indexCache != null)
            return _indexCache.GetLiveSnapshotWithReferenceIndex();

        var all = ScanAllJobsRaw();
        return (
            all.Where(task => !string.Equals(task.State, TaskStates.Archive, StringComparison.Ordinal)).ToList(),
            TaskReferenceIndex.Build(all));
    }

    /// <summary>
    /// The uncached disk walk. Always reads from disk; used by
    /// <see cref="TaskIndexCache"/> for refresh and by callers that want to
    /// bypass the cache (tests, recovery paths).
    /// </summary>
    public List<TaskInfo> ScanAllJobsRaw()
    {
        Interlocked.Increment(ref _rawScanCalls);
        // A full walk is expensive on a busy shared filesystem. Serialize it so
        // concurrent cache refreshes and background sweeps cannot each occupy
        // their own group of worker threads.
        lock (_fullScanGate) return ScanJobsRaw(watchPath: null);
    }

    /// <summary>Read one project's task folder for repository indexing.</summary>
    public List<TaskInfo> ScanWatchPathRaw(string watchPath)
        => ScanJobsRaw(watchPath);

    private List<TaskInfo> ScanJobsRaw(string? watchPath)
    {
        TaskSwitchTrace.WorkspaceScan();
        var sw = Stopwatch.StartNew();

        // Phase 1 — cheap directory enumeration. The flat layout is
        // authoritative when present: jobs live under jobs/<bucket>/<key>/ and
        // the lane comes from task.json.state. The legacy lane scan remains as a
        // read fallback for pre-migration tests and partially initialized
        // workspaces.
        var candidates = new List<(string jobDir, WatchPathEntry entry, string state)>();
        foreach (var entry in GetWatchPaths())
        {
            if (watchPath != null && !WatchPathComparison.PathsEqual(entry.Path, watchPath)) continue;
            if (!Directory.Exists(entry.Path))
            {
                // Log-once per path: this runs on every cache refresh, so an
                // unthrottled warning floods the log under watcher churn.
                if (_warnedMissingWatchPaths.TryAdd(entry.Path, 0))
                    _logger.LogWarning("Watch path does not exist: {Path}", entry.Path);
                continue;
            }
            // Path is present again — clear the latch so a future disappearance
            // is surfaced rather than silently swallowed.
            _warnedMissingWatchPaths.TryRemove(entry.Path, out _);

            var flatJobs = TaskStorageLayout.EnumerateJobDirs(entry.Path).ToList();
            if (flatJobs.Count > 0)
            {
                foreach (var jobDir in flatJobs)
                    candidates.Add((jobDir, entry, ""));
                continue;
            }

            foreach (var state in TaskStates.All)
            {
                var stateDir = Path.Combine(entry.Path, state);
                if (!Directory.Exists(stateDir)) continue;

                foreach (var jobDir in Directory.GetDirectories(stateDir))
                {
                    var dirName = Path.GetFileName(jobDir);
                    if (dirName.StartsWith('_')) continue;
                    candidates.Add((jobDir, entry, state));
                }
            }
        }

        // Phase 2 — parse each folder in parallel. ScanJobFolder is read-only
        // (the only write is a rare divergent-id self-heal that targets that
        // folder's own task.json, so distinct folders never contend) and returns
        // an independent TaskInfo. The dominant per-folder cost is
        // bounded metadata probes plus JSON parsing are independent per folder
        // and overlap well across the dev host's cores. A full board
        // (~1k folders, each with logs/ + results/ subtrees) walked
        // sequentially was the "Neuladen ist langsam" cost the user reported:
        // every cache miss (a reorder that dirtied the index, or the
        // click-into-card FindJob right after a sort) paid the whole walk.
        // Result order is irrelevant; every consumer sorts by State/Order.
        var dop = Math.Min(ScanParallelism, Math.Max(1, Environment.ProcessorCount));
        var jobs = candidates
            .AsParallel()
            .WithDegreeOfParallelism(dop)
            .Select(c => ScanJobFolder(c.jobDir, c.entry, c.state))
            .Where(j => j != null)
            .Select(j => j!)
            .ToList();

        // Archived tasks are terminal and remain memoized across live snapshot
        // refreshes. Drop entries only when their folder disappeared (archive
        // move/delete), so the memo cannot grow with historical locations.
        var candidatePaths = candidates
            .Select(candidate => candidate.jobDir)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var archivedPath in _archivedFolders.Keys)
        {
            if (watchPath == null && !candidatePaths.Contains(archivedPath))
                _archivedFolders.TryRemove(archivedPath, out _);
        }
        // Same bound for the live memo: drop entries whose folder disappeared
        // (lane move to archive, or a delete) so it cannot grow with history.
        foreach (var livePath in _liveFolders.Keys)
        {
            if (watchPath == null && !candidatePaths.Contains(livePath))
                _liveFolders.TryRemove(livePath, out _);
        }
        if (watchPath == null) RetainPublicationFacts(candidatePaths.Contains);

        sw.Stop();
        // Only log when the walk is slow enough to matter, so steady-state
        // cache hits (which never reach here) and fast scans stay quiet.
        if (sw.ElapsedMilliseconds >= 250)
        {
            var archived = jobs.Count(j => string.Equals(j.State, TaskStates.Archive, StringComparison.Ordinal));
            _logger.LogInformation(
                "ScanAllJobsRaw scanned {Count} task folders ({Archived} archived slim-hydrated) in {ElapsedMs}ms (parallel x{Dop})",
                jobs.Count, archived, sw.ElapsedMilliseconds, dop);
        }
        return jobs;
    }

    public virtual TaskInfo? ScanJobFolder(string jobDir, WatchPathEntry entry, string state,
        bool bypassMemo = false)
    {
        var info = ReadJobFolder(jobDir, entry, state, bypassMemo, rereadIfMoved: true, out var repair);
        if (!repair.Needed) return info;

        RepairJobFolder(jobDir, repair);
        return ReadJobFolder(jobDir, entry, state, bypassMemo: true, rereadIfMoved: true, out _);
    }

    private TaskIndexCache.FolderRead ReadFolderForPublication(string jobDir, WatchPathEntry entry, string state)
    {
        var info = ReadJobFolder(jobDir, entry, state, bypassMemo: true, rereadIfMoved: true, out var repair);
        return new(info, repair.Needed ? () => RepairJobFolder(jobDir, repair) : null);
    }

    /// <summary>The scanner's own file and directory stamp, without parsing a card.</summary>
    internal object? CaptureFolderStamp(string folder)
    {
        TaskIndexWork.Stat();
        var taskJson = new FileInfo(Path.Combine(folder, "task.json"));
        return taskJson.Exists ? ComputeLiveFingerprint(folder, taskJson) : null;
    }

    internal bool FolderStampIsSettled(string folder)
    {
        var taskJson = new FileInfo(Path.Combine(folder, "task.json"));
        return taskJson.Exists && TaskFolderMemoPolicy.IsMemoizable(
            taskJson.LastWriteTimeUtc, DateTime.UtcNow, TaskFolderMemoPolicy.DefaultTimestampGranularity);
    }

    private TaskInfo? ReadJobFolder(string jobDir, WatchPathEntry entry, string state,
        bool bypassMemo, bool rereadIfMoved, out FolderRepair repair)
    {
        TaskIndexWork.FolderRows(1);
        repair = default;
        var jobJsonPath = Path.Combine(jobDir, "task.json");
        // One stat for existence + length + mtime. FileInfo caches the probe, so
        // the archive and live memos below reuse it without re-hitting the disk.
        TaskIndexWork.Stat();
        var taskJsonInfo = new FileInfo(jobJsonPath);
        if (!taskJsonInfo.Exists) return null;
        var archiveManifestInfo = new FileInfo(Path.Combine(jobDir, "archive-manifest.json"));

        try
        {
            if (!bypassMemo && _archivedFolders.TryGetValue(jobDir, out var archived)
                && archived.Task.ProjectName == entry.Name
                && archived.TaskJsonLength == taskJsonInfo.Length
                && archived.TaskJsonWriteUtc == taskJsonInfo.LastWriteTimeUtc
                && archived.ArchiveManifestLength == ReadArchiveManifestLength()
                && archived.ArchiveManifestWriteUtc == (archiveManifestInfo.Exists ? archiveManifestInfo.LastWriteTimeUtc : default))
            {
                return archived.Task;
            }

            // Live fast path: an unchanged folder fingerprint means task.json and
            // both tail-scanned logs are byte-identical to the last scan, so the
            // parsed TaskInfo is reusable. Only the un-fingerprinted marker files
            // (see ApplyVolatileMarkers) are re-read, keeping quota-wait / park /
            // steer / lifecycle / intent chips live even on a hit.
            var fingerprint = ComputeLiveFingerprint(jobDir, taskJsonInfo);
            if (!bypassMemo && _liveFolders.TryGetValue(jobDir, out var live)
                && live.Task.ProjectName == entry.Name
                && live.Fingerprint == fingerprint)
            {
                return ApplyVolatileMarkers(live.Task, jobDir);
            }

            string json;
            JsonElement raw;
            using (TaskSwitchTrace.Span("task.json"))
            {
                json = TaskIndexWork.ReadText(jobJsonPath);
                TaskSwitchTrace.FileRead();
                raw = JsonSerializer.Deserialize<JsonElement>(json, TaskJsonFile.ReadOpts);
            }

            var folderId = Path.GetFileName(jobDir);
            var isFlatLayout = IsFlatLayoutJobDir(jobDir);
            var resolvedId = folderId;
            var ownerClientId = ReadOwnerClientId(raw);
            if (isFlatLayout)
            {
                // New layout: folder name is the stable key, while task.json.id
                // remains the external slug/id. Lane is metadata too, so prefer
                // task.json.state over the enumeration context.
                resolvedId = raw.TryGetProperty("id", out var flatId)
                             && flatId.ValueKind == JsonValueKind.String
                             && flatId.GetString() is { Length: > 0 } flatJsonId
                    ? flatJsonId
                    : folderId;
            }
            else
            {
                // Legacy layout: the folder name is the canonical job id.
                // Anything else silently breaks URL slugs, log paths, MoveJob
                // targets, and the runner's job lookups, so self-heal it.
                if (raw.TryGetProperty("id", out var id)
                    && id.GetString() is { Length: > 0 } jsonId
                    && jsonId != folderId)
                {
                    repair = repair with { DivergentId = jsonId };
                    _logger.LogWarning(
                        "Job folder '{Dir}' has divergent id '{JsonId}' in task.json. Expected folder name '{FolderId}'.",
                        jobDir, jsonId, folderId);
                }
            }

            var resolvedState = raw.TryGetProperty("state", out var stateEl)
                                && stateEl.ValueKind == JsonValueKind.String
                                && stateEl.GetString() is { Length: > 0 } jsonState
                ? jsonState
                : state;

            // If a flat-layout folder was scanned but lacks usable state, it is
            // corrupt. Do not surface a lane-less card; the index rebuild/migrator
            // path logs the underlying bad task.json separately.
            if (string.IsNullOrWhiteSpace(resolvedState)) return null;
            repair = repair with { MissingOwner = ownerClientId is null };

            // Slim hydration for the terminal 7-archive lane. The per-folder cost
            // of a scan is dominated by three disk walks - the recursive
            // last-activity walk, the cli-output.log tail read, and the
            // session-events.jsonl scan - and all three only feed live-card
            // affordances (freshness sort, outcome chip, code-activity flag) that
            // a terminal archived card does not need. Skipping them for the ~748
            // archived folders is the memory/CPU/garbage win this lane targets;
            // the cheap task.json header below still carries Id/Title/State/
            // Commits so archived cards render and stats drill-downs resolve their
            // title. Aggregate token/usage numbers come from the Agent Message Bus
            // (logs/bus/), never from these records, so slimming them changes no
            // statistic.
            var isArchive = string.Equals(resolvedState, TaskStates.Archive, StringComparison.Ordinal);
            var lastActivity = isArchive
                ? File.GetLastWriteTime(jobJsonPath)
                : GetLastActivityTime(jobDir);

            ownerClientId ??= DefaultClientIdentity.Id;
            var (commitChain, legacyCommit) = ReadCommitChain(raw);
            DateTime? laneEntry = raw.TryGetProperty("enteredLaneAt", out var entered)
                && entered.ValueKind == JsonValueKind.String && entered.TryGetDateTime(out var enteredAt)
                    ? enteredAt : null;

            var shortVersion = CardShortVersion.Text(raw);
            var shortVersionHash = CardShortVersion.Hash(raw);
            var info = new TaskInfo
            {
                TaskJsonLength = taskJsonInfo.Length,
                TaskJsonWriteTicks = taskJsonInfo.LastWriteTimeUtc.Ticks,
                TokenReceiptStamp = raw.TryGetProperty("tokenSummary", out var receipt)
                    && receipt.ValueKind == JsonValueKind.Object
                        ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                            JsonSerializer.SerializeToUtf8Bytes(receipt)))
                        : "none",
                Id = resolvedId,
                TaskKey = TaskIdentity.CreateKey(entry.Path, resolvedId),
                Key = ReadReferenceKey(raw),
                OwnerClientId = ownerClientId,
                Title = raw.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "",
                Summary = raw.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String
                    ? summary.GetString() : null,
                ShortVersion = shortVersion,
                ShortVersionHash = shortVersionHash,
                ShortVersionGenerated = shortVersion is not null && shortVersionHash is not null,
                AcceptanceScope = ReadAcceptanceScope(raw),
                Goal = raw.TryGetProperty("goal", out var goal) && goal.ValueKind == JsonValueKind.Object
                    && goal.TryGetProperty("key", out var goalKey) && goalKey.ValueKind == JsonValueKind.String
                    ? new TaskGoalLink(goalKey.GetString()!,
                        goal.TryGetProperty("milestone", out var milestone) && milestone.ValueKind == JsonValueKind.String
                            ? milestone.GetString() : null)
                    : null,
                MagazineDeliverable = ResearchMagazineDeliverable.Read(raw),
                State = resolvedState,
                RemoteClaimFailure = raw.TryGetProperty("remoteClaimFailure", out var runnerFailure)
                    && runnerFailure.ValueKind == JsonValueKind.Object
                    ? JsonSerializer.Deserialize<RemoteClaimFailureState>(runnerFailure.GetRawText(), TaskJsonFile.ReadOpts)
                    : null,
                ArchiveState = ReadArchiveState(jobDir),
                Order = raw.TryGetProperty("order", out var ord) && ord.TryGetInt32(out var orderVal) ? orderVal : 999,
                Agent = raw.TryGetProperty("agent", out var agent) ? agent.GetString() ?? "" : "",
                CreatedAt = raw.TryGetProperty("createdAt", out var created) && created.TryGetDateTime(out var dt) ? dt : File.GetCreationTime(jobJsonPath),
                WaveId = raw.TryGetProperty("waveId", out var waveId) ? waveId.GetString() : null,
                CitedPaths = raw.TryGetProperty("citedPaths", out var citedPaths) && citedPaths.ValueKind == JsonValueKind.Array
                    ? citedPaths.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToArray() : [],
                CreationSource = raw.TryGetProperty("creationSource", out var creationSource) ? creationSource.GetString() ?? "human" : "human",
                CreatedBy = raw.TryGetProperty("createdBy", out var createdBy) ? createdBy.GetString() ?? ownerClientId : ownerClientId,
                WatchPath = entry.Path,
                ProjectName = entry.Name,
                FolderPath = jobDir,
                LastActivity = lastActivity,
                // Lane-entry sort anchor. Legacy folders written before this
                // field existed fall back to lastActivity, so the lane-entry
                // sort degrades gracefully instead of treating them as epoch.
                EnteredLaneAt = laneEntry ?? lastActivity,
                RecordedLaneEntryAt = laneEntry,
                SessionName = raw.TryGetProperty("sessionName", out var sn) ? sn.GetString() : null,
                LastUsage = raw.TryGetProperty("lastUsage", out var lu) && lu.ValueKind == JsonValueKind.Object
                    ? JsonSerializer.Deserialize<SessionUsage>(lu.GetRawText(), TaskJsonFile.ReadOpts)
                    : null,
                Model = raw.TryGetProperty("model", out var md) ? md.GetString() : null,
                // Provenance was added with model qualification. Missing means
                // legacy and is conservatively treated as an explicit pin.
                ModelExplicit = !raw.TryGetProperty("modelExplicit", out var modelExplicit)
                    || modelExplicit.ValueKind != JsonValueKind.False,
                NextRoundRouteSetAt = raw.TryGetProperty("nextRoundRouteSetAt", out var routeSetAt)
                    && routeSetAt.ValueKind == JsonValueKind.String && routeSetAt.TryGetDateTime(out var chosenAt)
                    ? chosenAt : null,
                PinMode = raw.TryGetProperty("pinMode", out var pinMode) ? pinMode.GetString() ?? "preference" : "preference",
                EstimatedSize = raw.TryGetProperty("estimatedSize", out var estimatedSize) && estimatedSize.ValueKind == JsonValueKind.String
                    ? estimatedSize.GetString() : null,
                PreferenceModel = raw.TryGetProperty("preferenceModel", out var preferenceModel) ? preferenceModel.GetString() : null,
                PreferenceThinkingLevel = raw.TryGetProperty("preferenceThinkingLevel", out var preferenceThinking) ? preferenceThinking.GetString() : null,
                PreferenceExpiresAt = raw.TryGetProperty("preferenceExpiresAt", out var preferenceExpiry)
                    && preferenceExpiry.TryGetDateTime(out var expiry) ? expiry : null,
                ThinkingLevel = raw.TryGetProperty("thinkingLevel", out var tl) ? tl.GetString() : null,
                ThinkingLevelExplicit = !raw.TryGetProperty("thinkingLevelExplicit", out var thinkingExplicit)
                    || thinkingExplicit.ValueKind != JsonValueKind.False,
                CliType = raw.TryGetProperty("cliType", out var ct) ? ct.GetString() : null,
                // Highest-precedence input of ProjectSettingsService.ResolveContextMode.
                // Only a platform-owned round that must not inherit stale CLI
                // state writes it (AGT-2861); absent means project setting, then
                // the platform default.
                ContextMode = raw.TryGetProperty("contextMode", out var cxm) ? cxm.GetString() : null,
                QuotaWait = QuotaWaitMarker.ToStatus(QuotaWaitMarker.TryRead(jobDir, _logger)),
                CauseWait = CauseWaitMarker.ToStatus(CauseWaitMarker.TryRead(jobDir, _logger)),
                QuotaFallback = AgentStudio.Cli.QuotaFallbackMarker.ToStatus(AgentStudio.Cli.QuotaFallbackMarker.TryRead(jobDir, _logger)),
                Kind = RetiredContainerTask.NormalizeForRead(
                    raw.TryGetProperty("kind", out var kd) ? kd.GetString() : null),
                Dossier = raw.TryGetProperty("dossier", out var dossier) && dossier.ValueKind == JsonValueKind.Object
                    ? JsonSerializer.Deserialize<TaskDossier>(dossier.GetRawText(), TaskJsonFile.ReadOpts)
                    : null,
                Mode = TaskModes.Normalize(raw.TryGetProperty("mode", out var md0) ? md0.GetString() : null),
                NoBranchExpected = ReadNoBranchExpected(raw),
                RequiresIntegration = raw.TryGetProperty("requiresIntegration", out var requiresIntegration)
                    && requiresIntegration.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? requiresIntegration.GetBoolean() : null,
                AllowWebAccess = raw.TryGetProperty("allowWebAccess", out var awa) && awa.ValueKind == JsonValueKind.True,
                UseOwnSession = raw.TryGetProperty("useOwnSession", out var uos) && uos.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? uos.GetBoolean()
                    : null,
                Commit = legacyCommit,
                Commits = commitChain,
                QualityStudioVerdict = resolvedState is TaskStates.AutoReview or TaskStates.HumanReview
                    ? AgentStudio.QualityStudio.QualityChangeReviewStore.LatestVerdict(jobDir) : null,
                IntegrationRecords = ReadIntegrationRecords(raw),
                CompletionClaim = ReadCompletionClaim(raw),
                ArchiveRequest = ReadArchiveRequest(raw, laneEntry),
                IntegrationBranch = raw.TryGetProperty("integrationBranch", out var integrationBranch)
                    && integrationBranch.ValueKind == JsonValueKind.String
                    ? TaskIntegrationBranch.NormalizeRef(integrationBranch.GetString())
                    : null,
                CodeActivityDetected = DetectCodeActivity(raw, jobDir, scanSessionLog: !isArchive),
                SessionChain = ReadSessionChain(raw),
                PendingIntent = ReadPendingIntent(jobDir),
                WaitingForEngineDecision = IsWaitingForEngine(jobDir, entry.Name, resolvedId, resolvedState),
                OlderBriefDelivery = OlderBriefDeliveryStore.Read(jobDir),
                BriefCheck = BriefCheckGate.Read(raw),
                OutcomeIssue = isArchive ? null : ResolveOutcomeIssue(jobDir, resolvedState),
                Fixture = raw.TryGetProperty("fixture", out var fix)
                    && fix.ValueKind is JsonValueKind.True,
                Phase = ReadPhase(raw, resolvedState, jobDir),
                PhaseEnteredAt = raw.TryGetProperty("phaseEnteredAt", out var phaseEntered)
                    && phaseEntered.TryGetDateTime(out var phaseEnteredAt)
                        ? phaseEnteredAt.ToUniversalTime()
                        : null,
                PostProcessingChecks = ReadPostProcessingChecks(jobDir, resolvedState),
                SteerPendingSince = ReadSteerPendingSince(jobDir, resolvedState),
                ConceptReview = ReadConceptReview(jobDir, resolvedState,
                    raw.TryGetProperty("mode", out var conceptMode) ? conceptMode.GetString() : null),
                ParkedBlocker = ReadParkedBlocker(jobDir, resolvedState),
                NeedsInput = ReadNeedsInput(jobDir, resolvedState),
                TaskType = ReadTaskType(raw),
                Tags = ReadTags(raw),
                TaggingStatus = ReadTaggingStatus(raw),
                References = ReadReferences(raw),
                Released = raw.TryGetProperty("released", out var released)
                    && released.ValueKind == JsonValueKind.True,
                RelatedWikiPages = ReadRelatedWikiPages(raw, entry),
                Provenance = ReadProvenance(raw),
                ExternalCompletion = ReadExternalCompletion(raw),
                RemoteDispatchRejection = ReadRemoteDispatchRejection(raw),
                OperatorPark = ReadOperatorPark(raw),
                Exclusive = ReadExclusiveMark(raw),
                Quick = ReadQuickMark(raw),
                Improvement = ReadImprovement(raw),
                Decision = ReadDecision(raw),
                Preview = AgentStudio.Deploy.CardPreviewStore.Read(jobDir)?.Preview
            };
            info = WithMergeRoundFact(info);
            // A concurrent write can move the fingerprint after the facts were
            // read. Read it once more so those facts are never memoized under
            // the new fingerprint.
            TaskIndexWork.Stat();
            taskJsonInfo.Refresh();
            if (ComputeLiveFingerprint(jobDir, taskJsonInfo) != fingerprint)
            {
                _liveFolders.TryRemove(jobDir, out _);
                _archivedFolders.TryRemove(jobDir, out _);
                return rereadIfMoved
                    ? ReadJobFolder(jobDir, entry, state, bypassMemo: true, rereadIfMoved: false, out repair)
                    : info;
            }
            // A write that recent is the one case the fingerprint cannot
            // represent, so it is memoized only once it has aged past the
            // TaskFolderMemoPolicy granule.
            var memoizable = !repair.Needed && TaskFolderMemoPolicy.IsMemoizable(
                taskJsonInfo.LastWriteTimeUtc, DateTime.UtcNow, _folderMemoTimestampGranularity);
            if (isArchive)
            {
                TaskIndexWork.Stat();
                archiveManifestInfo.Refresh();
                _liveFolders.TryRemove(jobDir, out _);
                if (memoizable)
                {
                    _archivedFolders[jobDir] = new ArchivedFolderSnapshot(
                        taskJsonInfo.Length,
                        taskJsonInfo.LastWriteTimeUtc,
                        archiveManifestInfo.Exists ? archiveManifestInfo.Length : -1L,
                        archiveManifestInfo.Exists ? archiveManifestInfo.LastWriteTimeUtc : default,
                        info);
                }
                else
                {
                    _archivedFolders.TryRemove(jobDir, out _);
                }
            }
            else
            {
                _archivedFolders.TryRemove(jobDir, out _);
                if (memoizable)
                {
                    _liveFolders[jobDir] = new LiveFolderSnapshot(fingerprint, info);
                }
                else
                {
                    _liveFolders.TryRemove(jobDir, out _);
                }
            }
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse task.json in {Dir}", jobDir);
            return null;
        }

        long ReadArchiveManifestLength()
        {
            TaskIndexWork.Stat();
            return archiveManifestInfo.Exists ? archiveManifestInfo.Length : -1L;
        }
    }

    private static bool IsFlatLayoutJobDir(string jobDir)
    {
        var bucketDir = Path.GetDirectoryName(jobDir);
        var jobsDir = bucketDir == null ? null : Path.GetDirectoryName(bucketDir);
        return string.Equals(Path.GetFileName(jobsDir), TaskStorageLayout.JobsDirName, StringComparison.Ordinal);
    }

    /// <summary>
    /// The card with this id or key. A lookup answers from the published index
    /// while that index is current. Otherwise it reads the card's own files and
    /// does not wait for the refresh of every other card (AGT-5691).
    /// </summary>
    public TaskInfo? FindJob(string jobId, string? watchPath = null)
        => ReadLocatedCard(jobId, watchPath, evenWhenIndexIsCurrent: false)
            ?? FindJob(jobId, watchPath, usePublicationIndex: false);

    /// <summary>
    /// The card as its own files say now, for a decision that must see the last
    /// completed write to it (AGT-5691). An unknown or ambiguous identity falls
    /// back to the published index and waits for it.
    /// </summary>
    public TaskInfo? FindCurrentJob(string jobId, string? watchPath = null)
        => ReadLocatedCard(jobId, watchPath, evenWhenIndexIsCurrent: true)
            ?? FindJob(jobId, watchPath, usePublicationIndex: false);

    /// <summary>
    /// <see cref="FindCurrentJob"/> without the wait for the index: null when
    /// the identity is unknown, names several cards or its folder moved.
    /// </summary>
    internal TaskInfo? ReadKnownCard(string jobId) => ReadLocatedCard(jobId, watchPath: null, evenWhenIndexIsCurrent: true);

    private TaskInfo? ReadLocatedCard(string jobId, string? watchPath, bool evenWhenIndexIsCurrent)
    {
        if (_indexCache?.LocateCard(jobId, watchPath, out var current) is not { } known
            || current && !evenWhenIndexIsCurrent) return null;
        using var lookup = TaskSwitchTrace.Span("index.lookup");
        return ReadCurrentCard(known, GetWatchPaths()) is { } card && MatchesTaskIdentity(card, jobId) ? card : null;
    }

    /// <summary>
    /// Null when the card is no longer in this folder or its project is gone;
    /// where it went is a question for the index.
    /// </summary>
    private TaskInfo? ReadCurrentCard(TaskInfo known, List<WatchPathEntry> watchPaths)
        => watchPaths.FirstOrDefault(item => WatchPathComparison.PathsEqual(item.Path, known.WatchPath)) is { } entry
            ? ScanJobFolder(known.FolderPath, entry, known.State, bypassMemo: true) : null;

    /// <summary>
    /// Takes <paramref name="gate"/> with an index that already holds every
    /// completed write, so the holder reads every card without a wait
    /// (AGT-5691). The refresh runs before the gate; a write that finished
    /// meanwhile gives the gate back for one more refresh. After three rounds
    /// the holder keeps the gate and waits as before.
    /// </summary>
    internal async Task EnterWithCurrentIndexAsync(SemaphoreSlim gate, CancellationToken ct)
    {
        for (var round = 1; ; round++)
        {
            if (_indexCache is not null) ScanAllJobs();
            await gate.WaitAsync(ct);
            if (_indexCache is null || round == 3 || _indexCache.AnswersWithoutWaiting()) return;
            gate.Release();
        }
    }

    /// <summary>The card the index knows in this folder, for its project and id; its other facts can be older.</summary>
    internal TaskInfo? FindResidentByFolder(string folder) => _indexCache?.GetResidentTaskByFolder(folder);

    /// <summary>
    /// The cards of one lane, each as its own files say now, without waiting
    /// for a refresh of the whole index (AGT-5691).
    /// </summary>
    internal List<TaskInfo> ReadCurrentLane(string watchPath, string state)
    {
        if (_indexCache is null)
            return ScanAllJobsRaw().Where(card => card.State == state
                && WatchPathComparison.PathsEqual(card.WatchPath, watchPath)).ToList();
        var watchPaths = GetWatchPaths();
        return _indexCache.GetAllResidentTasks()
            .Where(card => card.State == state && WatchPathComparison.PathsEqual(card.WatchPath, watchPath))
            .Select(card => ReadCurrentCard(card, watchPaths))
            .OfType<TaskInfo>().Where(card => card.State == state).ToList();
    }

    internal TaskInfo? FindJobInPublication(string jobId, string? watchPath)
        => FindJob(jobId, watchPath, usePublicationIndex: true);

    private TaskInfo? FindJob(string jobId, string? watchPath, bool usePublicationIndex)
    {
        using var work = BeginIndexWork("find-job", onlyIfUnattributed: true);
        // Keep both partitions on the same generation, even if a card moves
        // while this lookup is in flight.
        var publication = _indexCache?.GetSnapshotPublication();
        return FindJob(publication, jobId, watchPath, usePublicationIndex);
    }

    internal TaskInfo? FindJobInPublication(TaskIndexPublication publication, string jobId)
        => FindJob(publication, jobId, null, usePublicationIndex: true);

    private TaskInfo? FindJob(TaskIndexPublication? publication, string jobId, string? watchPath, bool usePublicationIndex)
    {
        IEnumerable<TaskInfo> live = publication is null ? ScanAllJobs()
            : usePublicationIndex ? publication.IdentityCandidates(jobId, archived: false)
            : publication.Live;
        var resolved = FindMatches(live, jobId, watchPath);
        if (resolved.Count == 1) return resolved[0];
        if (resolved.Count > 1)
        {
            // Duplicate job IDs can occur when umlauts were stripped differently during creation,
            // or when a folder copy was left behind after a failed move. Prefer the job in the
            // earliest (most active) state so the user can still open and manage it.
            _logger.LogWarning("Duplicate job id {JobId} found in {Count} locations; returning job in earliest state", jobId, resolved.Count);
            return resolved
                .OrderBy(j => Array.IndexOf(TaskStates.All, j.State))
                .First();
        }

        if (publication is not null)
        {
            var archive = usePublicationIndex ? publication.IdentityCandidates(jobId, archived: true)
                : publication.Archive;
            resolved = FindMatches(archive, jobId, watchPath);
            if (resolved.Count == 1) return resolved[0];
            if (resolved.Count > 1)
            {
                _logger.LogWarning("Duplicate archived job id {JobId} found in {Count} locations; returning first archive match", jobId, resolved.Count);
                return resolved.First();
            }
        }

        return null;
    }

    internal static List<TaskInfo> FindMatches(IEnumerable<TaskInfo> snapshot, string jobId, string? watchPath)
    {
        using var lookupSpan = TaskSwitchTrace.Span("index.lookup");
        // Materialize while the span is active: Where only builds a deferred query.
        // Path-aware comparison is required for cards whose stored path uses a
        // different separator or trailing slash, and for case-sensitive hosts.
        if (snapshot.TryGetNonEnumeratedCount(out var count))
            TaskIndexWork.IdentityRows(count);
        else if (snapshot is IReadOnlyCollection<TaskInfo> rows)
            TaskIndexWork.IdentityRows(rows.Count);
        var matches = snapshot.Where(j => MatchesTaskIdentity(j, jobId));
        if (!string.IsNullOrWhiteSpace(watchPath))
            matches = matches.Where(j => WatchPathComparison.PathsEqual(j.WatchPath, watchPath));
        return matches.ToList();
    }

    internal static bool MatchesTaskIdentity(TaskInfo info, string identity)
        => string.Equals(info.Id, identity, StringComparison.OrdinalIgnoreCase)
           || string.Equals(info.TaskKey, identity, StringComparison.OrdinalIgnoreCase)
           || string.Equals(info.Key, identity, StringComparison.OrdinalIgnoreCase);


    public TaskDetail? GetJobDetail(string jobId, string? watchPath = null)
    {
        var info = FindJob(jobId, watchPath);
        if (info == null) return null;
        return GetJobDetailFromInfo(info);
    }

    /// <summary>Hydrates sidecars for a card already resolved by the keyed index.</summary>
    public TaskDetail GetJobDetailFromInfo(TaskInfo info)
    {
        var dir = info.FolderPath;
        var statusMd = TaskSwitchTrace.Run("sidecar.status", () => ReadFileOrNull(Path.Combine(dir, "status.md")));
        var generated = TaskSwitchTrace.Run("sidecar.other", () => _fileGenerationIndex?.ReadForJob(dir)
            ?? new Dictionary<string, FileGenerationMeta>(StringComparer.OrdinalIgnoreCase));
        return new TaskDetail
        {
            Info = info,
            PromptMarkdown = TaskSwitchTrace.Run("sidecar.prompt", () => ReadFileOrNull(Path.Combine(dir, "prompt.md"))),
            EnrichmentReport = TaskSwitchTrace.Run("sidecar.other", () => PromptEnrichmentService.ReadReport(dir)),
            PromptHistory = TaskSwitchTrace.Run("sidecar.history", () => ReadPromptHistory(dir)),
            TitleHistory = TaskSwitchTrace.Run("sidecar.history", () => TitleHistoryLog.Read(dir)),
            StatusMarkdown = statusMd,
            StatusGeneration = generated.GetValueOrDefault("status.md"),
            ContextUsage = TaskSwitchTrace.Run("sidecar.other", () => ReadContextUsage(dir)),
            Log = TaskSwitchTrace.Run("sidecar.log", () => BuildLog(dir)),
            SummaryState = ResolveSummaryState(info.TaskKey, statusMd),
            ReviewEvidence = TaskSwitchTrace.Run("sidecar.evidence", () => ReviewEvidenceLog.ReadLatestPerId(dir, _logger))
        };
    }

    /// <summary>
    /// Builds the pre-filled coding-task draft for "promote a finished
    /// planning task" (see docs/concepts/planning-research-task-kinds-2026-05.md).
    /// Returns null when the job is not found. Title + prompt body come from
    /// the planning report (<c>status.md</c>); every image under the job's
    /// <c>results/</c> and <c>attachments/</c> folders is listed (deduped by
    /// file name) so the modal can copy them byte-for-byte. The returned
    /// attachment <c>Url</c> is left blank here — the endpoint layer owns the
    /// API route shape and fills it in.
    /// </summary>
    public PromoteToCodingResponse? BuildPromoteToCodingPlan(string jobId, string? watchPath = null)
    {
        var info = FindJob(jobId, watchPath);
        if (info == null) return null;

        var dir = info.FolderPath;
        var statusMd = ReadFileOrNull(Path.Combine(dir, "status.md"));

        var attachments = new List<PromoteAttachmentRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPromotableImages(dir, "results", attachments, seen);
        CollectPromotableImages(dir, "attachments", attachments, seen);

        return new PromoteToCodingResponse
        {
            Title = PlanningPromotion.DeriveTitle(info.Title, statusMd, info.Id),
            Summary = info.Summary,
            PromptMarkdown = PlanningPromotion.ExtractProposedTaskPrompt(statusMd),
            Mode = TaskModes.Coding,
            TargetState = TaskStates.Preparation,
            WatchPath = info.WatchPath,
            ProjectName = info.ProjectName,
            Attachments = attachments,
        };
    }

    private static TaskAcceptanceScope? ReadAcceptanceScope(JsonElement raw)
    {
        if (!raw.TryGetProperty("acceptanceScope", out var element)
            || element.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return TaskAcceptanceScopes.Normalize(
                JsonSerializer.Deserialize<TaskAcceptanceScope>(element.GetRawText(), TaskJsonFile.ReadOpts));
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "TaskScannerService: malformed acceptanceScope ignored");
            return null;
        }
    }

    /// <summary>The card's archive request; one made before the card entered its current lane is stale and dropped.</summary>
    private static TaskArchiveRequest? ReadArchiveRequest(JsonElement raw, DateTime? laneEntry)
    {
        if (!raw.TryGetProperty("archiveRequest", out var request) || request.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            var parsed = request.Deserialize<TaskArchiveRequest>(TaskJsonFile.ReadOpts);
            return parsed is { RequestedBy.Length: > 0, Reason.Length: > 0 }
                   && (laneEntry is not { } entered || parsed.RequestedAt >= entered) ? parsed : null;
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "TaskScannerService: malformed archive request");
            return null;
        }
    }

    private static TaskCompletionClaim? ReadCompletionClaim(JsonElement raw)
    {
        if (!raw.TryGetProperty("completionClaim", out var claim)
            || claim.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            var parsed = claim.Deserialize<TaskCompletionClaim>(TaskJsonFile.ReadOpts);
            if (parsed is null) return null;
            var basis = CompletionClaimBases.Normalize(parsed.Basis);
            // An unknown basis is not a claim: refusing it keeps a hand-edited
            // or future-version value from rendering as a verified ground.
            return basis is null ? null : parsed with { Basis = basis };
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "TaskScannerService: malformed completion claim");
            return null;
        }
    }

    private static List<TaskIntegrationRecord> ReadIntegrationRecords(JsonElement raw)
    {
        if (!raw.TryGetProperty("integrationRecords", out var records)
            || records.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<TaskIntegrationRecord>();
        foreach (var item in records.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            try
            {
                var record = item.Deserialize<TaskIntegrationRecord>(TaskJsonFile.ReadOpts);
                if (record is not null
                    && !string.IsNullOrWhiteSpace(record.Id)
                    && IntegrationRecordClasses.All.Contains(record.Classification, StringComparer.Ordinal))
                {
                    result.Add(record);
                }
            }
            catch (JsonException ex)
            {
                SilentCatch.Note(ex, "TaskScannerService: malformed integration record");
            }
        }
        return result;
    }

    private static ExclusiveMark? ReadExclusiveMark(JsonElement raw)
    {
        if (!raw.TryGetProperty(ExclusiveMark.FieldName, out var mark) || mark.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            // An unreadable mark still holds the project: the card stays exclusive until the mark is cleared.
            return mark.Deserialize<ExclusiveMark>(TaskJsonFile.ReadOpts) ?? new ExclusiveMark();
        }
        catch (JsonException)
        {
            return new ExclusiveMark { Reason = "The exclusive mark is unreadable; allow parallel runs to clear it." };
        }
    }

    private static QuickMark? ReadQuickMark(JsonElement raw)
    {
        if (!raw.TryGetProperty(QuickMark.FieldName, out var mark) || mark.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            // Without a known target the card is a normal card: nothing goes live by mistake.
            return mark.Deserialize<QuickMark>(TaskJsonFile.ReadOpts) is { } read && QuickMarkTargets.IsValid(read.Target)
                ? read : null;
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "TaskScannerService: malformed quick mark");
            return null;
        }
    }

    internal static TaskImprovement? ReadImprovement(JsonElement raw)
    {
        if (!raw.TryGetProperty(TaskImprovement.FieldName, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return value.Deserialize<TaskImprovement>(TaskJsonFile.ReadOpts);
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "TaskScannerService: malformed improvement; the card counts as having none");
            return null;
        }
    }

    private static OperatorPark? ReadOperatorPark(JsonElement raw)
    {
        if (!raw.TryGetProperty(OperatorPark.FieldName, out var park) || park.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            // An unreadable park still holds the card: dispatch fails closed until it is unparked.
            return park.Deserialize<OperatorPark>(TaskJsonFile.ReadOpts) ?? new OperatorPark();
        }
        catch (JsonException)
        {
            return new OperatorPark { Reason = "The operator park record is unreadable; unpark the card to release it." };
        }
    }

    private static RemoteDispatchRejection? ReadRemoteDispatchRejection(JsonElement raw)
    {
        if (!raw.TryGetProperty(RemoteDispatchRejectionStore.FieldName, out var rejection)
            || rejection.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return rejection.Deserialize<RemoteDispatchRejection>(TaskJsonFile.ReadOpts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the validated implementation-card proposals from a delivered
    /// concept Workbench. The published document is the durable source of
    /// truth, not the agent's status report. The developer checkout is read
    /// first; when it does not carry the complete Dossier yet (a Remote merge
    /// lands in the integration worktree and reaches the checkout only when
    /// the branch is released to it), the copy that Dossier placement stored
    /// at the integrated commit is read instead. No git process runs here.
    /// </summary>
    public PromoteConceptResponse? BuildPromoteConceptPlan(string jobId, string? watchPath = null)
        => ReadPromoteConceptPlan(jobId, watchPath).Plan;

    /// <summary>
    /// <see cref="BuildPromoteConceptPlan"/> with the reason when no plan can
    /// be built, so a refusal names the missing piece: no concept card, no
    /// published Dossier (never concept-reviewed), a failed concept review, or
    /// no validated implementation proposals (AGT-3875).
    /// </summary>
    public ConceptPromotionPlanRead ReadPromoteConceptPlan(string jobId, string? watchPath = null)
    {
        var info = FindJob(jobId, watchPath);
        if (info == null)
            return ConceptPromotionPlanRead.Refused(ConceptPromotionRefusals.NoConceptCard,
                $"Card {jobId} was not found, so there is no concept card to promote.");
        var label = info.Key ?? info.Id;
        if (!TaskModes.IsConcept(info.Mode))
            return ConceptPromotionPlanRead.Refused(ConceptPromotionRefusals.NoConceptCard,
                $"{label} is not a concept card. Only a concept card's reviewed Dossier proposes implementation cards.");

        var publication = AgentStudio.Concept.ConceptWorkbenchStore.Read(info.FolderPath);
        if (publication == null || string.IsNullOrWhiteSpace(publication.RepoRelativeDirectory))
            return ConceptPromotionPlanRead.Refused(ConceptPromotionRefusals.NoReview,
                $"Concept card {label} has not delivered a reviewed Dossier yet. Run the concept card; its delivery runs the concept review.");

        var entry = GetWatchPaths().FirstOrDefault(candidate =>
            WatchPathComparison.PathsEqual(candidate.Path, info.WatchPath));
        var repositoryRoot = entry?.RepositoryPath;
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            repositoryRoot = entry?.RootPath;
        if (string.IsNullOrWhiteSpace(repositoryRoot) || !Directory.Exists(repositoryRoot))
            return ConceptPromotionPlanRead.Refused(ConceptPromotionRefusals.RepositoryUnavailable,
                $"The repository of {info.ProjectName ?? "this project"} is not available, so the concept Dossier cannot be read.",
                publication.RepoRelativeDirectory);

        var documentRoot = repositoryRoot;
        var review = AgentStudio.Concept.ConceptWorkbenchContract.ReviewDirectory(
            documentRoot, publication.RepoRelativeDirectory, info.Key ?? info.Id,
            allowAccepted: true);
        var placedCopy = AgentStudio.Concept.ConceptWorkbenchStore.SnapshotRoot(info.FolderPath);
        if (!review.IsComplete && Directory.Exists(placedCopy))
        {
            documentRoot = placedCopy;
            review = AgentStudio.Concept.ConceptWorkbenchContract.ReviewDirectory(
                documentRoot, publication.RepoRelativeDirectory, info.Key ?? info.Id,
                allowAccepted: true);
        }
        if (!review.IsComplete || review.Descriptor == null)
            return ConceptPromotionPlanRead.Refused(ConceptPromotionRefusals.ReviewFailed,
                $"The concept Dossier of {label} did not pass concept review: {review.Summary}",
                publication.RepoRelativeDirectory);

        var plan = new PromoteConceptResponse
        {
            Source = new ConceptSourceDocument
            {
                RepoRelativePath = publication.RepoRelativeEntrypoint,
                Title = review.Descriptor.Title,
                Decisions = AgentStudio.Concept.ConceptDecisionAssumptions.Read(
                    Path.Combine(documentRoot, publication.RepoRelativeDirectory, "index.html"),
                    Path.Combine(documentRoot, publication.RepoRelativeDirectory, "workbench.json")),
            },
            Items = review.Descriptor.ImplementationTasks,
            WatchPath = info.WatchPath,
            ProjectName = info.ProjectName,
        };
        return new ConceptPromotionPlanRead(plan, null, null, publication.RepoRelativeDirectory);
    }

    private static readonly HashSet<string> PromotableImageExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    private static void CollectPromotableImages(
        string jobDir, string subDir, List<PromoteAttachmentRef> sink, HashSet<string> seen)
    {
        var folder = Path.Combine(jobDir, subDir);
        if (!Directory.Exists(folder)) return;

        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (!PromotableImageExtensions.Contains(Path.GetExtension(name))) continue;
            if (!seen.Add(name)) continue;
            sink.Add(new PromoteAttachmentRef { FileName = name, Source = subDir, Url = "" });
        }
    }

    /// <summary>
    /// Whether this job shows any sign that code landed: a stamped
    /// auto-commit, or at least one run that moved repo HEAD (a non-trivial
    /// <c>before..after</c> SHA range in <c>session-events.jsonl</c>). Feeds
    /// <see cref="TaskInfo.CodeActivityDetected"/> so the UI can tell an
    /// analysis-only task (no activity) apart from one where work landed but
    /// the attribution chain is still empty. Deliberately a boolean, not a
    /// count: the commit total is owned by <see cref="TaskInfo.Commits"/>
    /// (the single source of truth), and a count here would re-introduce the
    /// drift this change removes.
    ///
    /// Cheap by construction: skips the disk read entirely when the job has
    /// no auto-commit AND no session log (the majority of <c>1-preparation</c>
    /// / <c>2-ready</c> jobs), and short-circuits on the first range that
    /// moved HEAD.
    ///
    /// <para><paramref name="scanSessionLog"/> is <c>false</c> on the slim
    /// archive-hydration path: an archived card only needs the O(1) inline
    /// auto-commit check, not the full <c>session-events.jsonl</c> scan that
    /// dominates the per-folder cost. Archived tasks that landed work carry the
    /// inline <c>commit</c> field, so the flag stays correct for them; the only
    /// loss is the rare archived task whose sole evidence of code activity was a
    /// HEAD-moving session range with no stamped commit, which the terminal lane
    /// does not surface anyway.</para>
    /// </summary>
    private const int SessionEventScanBytes = 256 * 1024;

    private static bool DetectCodeActivity(JsonElement raw, string jobFolder, bool scanSessionLog = true)
    {
        if (raw.TryGetProperty("commit", out var commit) && commit.ValueKind == JsonValueKind.Object)
            return true;

        if (!scanSessionLog) return false;

        var sessionLog = TaskPaths.SessionEventsLog(jobFolder);
        if (!TaskIndexWork.Exists(sessionLog)) return false;

        // The latest run is the useful signal and session logs can grow for the
        // lifetime of a task. Bound scanner work to a tail window instead of
        // parsing an unbounded JSONL file on every snapshot refresh.
        var tail = ReadTailUtf8(sessionLog, SessionEventScanBytes);
        foreach (var line in tail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            SessionEvent? evt;
            try { evt = JsonSerializer.Deserialize<SessionEvent>(line, TaskJsonFile.ReadOpts); }
            catch { continue; }
            if (evt == null) continue;
            if (string.IsNullOrWhiteSpace(evt.HeadShaBefore) || string.IsNullOrWhiteSpace(evt.HeadShaAfter)) continue;
            if (string.Equals(evt.HeadShaBefore, evt.HeadShaAfter, StringComparison.OrdinalIgnoreCase)) continue;
            return true;
        }

        return false;
    }

    private readonly record struct FolderRepair(bool MissingOwner, string? DivergentId)
    {
        public bool Needed => MissingOwner || DivergentId is not null;
    }

    private static string? ReadOwnerClientId(JsonElement raw) =>
        raw.TryGetProperty("ownerClientId", out var owner)
        && owner.ValueKind == JsonValueKind.String
        && owner.GetString() is { Length: > 0 } existing
            ? existing
            : null;

    private void RepairJobFolder(string jobDir, FolderRepair repair)
    {
        lock (TaskJsonFile.SyncRoot(jobDir))
        {
            try
            {
                // Recheck the predicates against the latest card. A routing
                // writer may have committed while the scan waited for this lock.
                var raw = JsonSerializer.Deserialize<JsonElement>(
                    File.ReadAllText(Path.Combine(jobDir, "task.json")), TaskJsonFile.ReadOpts);
                var fields = new Dictionary<string, object>();
                if (repair.DivergentId is not null
                    && raw.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String
                    && id.GetString() == repair.DivergentId)
                    fields["id"] = Path.GetFileName(jobDir);
                var stampOwner = repair.MissingOwner && ReadOwnerClientId(raw) is null;
                if (stampOwner) fields["ownerClientId"] = DefaultClientIdentity.Id;

                if (fields.Count > 0 && TaskJsonFile.UpdateFields(jobDir, fields, _logger) && stampOwner)
                    _logger.LogInformation("Migrated job folder '{Dir}' to ownerClientId='{Owner}'",
                        jobDir, DefaultClientIdentity.Id);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                _logger.LogDebug(ex, "Task folder '{Dir}' moved before its metadata repair", jobDir);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to repair task.json metadata in {Dir}", jobDir);
            }
        }
    }

    /// <summary>
    /// Reads the optional <c>phase</c> field from <c>task.json</c>. The wire
    /// field stays null when absent on disk; the frontend's lane projection
    /// then falls back to <see cref="LifecyclePhases.DefaultFor"/>. This is
    /// the compatibility contract from
    /// <c>docs/concepts/expanded-lifecycle-lanes-plan-2026-05.md</c>: existing
    /// job folders that predate the field continue to render in the default
    /// lane of their state without a one-shot migration that rewrites every
    /// <c>task.json</c>. Unknown phase strings, or phase strings that do not
    /// belong to <paramref name="state"/>, are dropped with a warning so a
    /// hand-edited / corrupted file cannot wedge the board.
    /// </summary>
    private string? ReadPhase(JsonElement raw, string state, string jobDir)
    {
        if (!raw.TryGetProperty("phase", out var phaseEl)) return null;
        if (phaseEl.ValueKind != JsonValueKind.String) return null;
        var value = phaseEl.GetString();
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!LifecyclePhases.All.Contains(value))
        {
            var warningKey = $"unknown\n{jobDir}\n{state}\n{value}";
            if (_warnedInvalidPhases.TryAdd(warningKey, 0))
                _logger.LogWarning("Unknown phase '{Phase}' in {Dir}; ignoring", value, jobDir);
            return null;
        }
        if (!LifecyclePhases.IsAllowed(state, value))
        {
            var warningKey = $"state\n{jobDir}\n{state}\n{value}";
            if (_warnedInvalidPhases.TryAdd(warningKey, 0))
                _logger.LogWarning("Phase '{Phase}' is not allowed for state '{State}' in {Dir}; ignoring", value, state, jobDir);
            return null;
        }
        return value;
    }

    private List<LifecycleCheck> ReadPostProcessingChecks(string jobDir, string state)
    {
        if (!string.Equals(state, TaskStates.AutoReview, StringComparison.Ordinal)) return [];
        var path = Path.Combine(jobDir, "lifecycle.json");
        if (!TaskIndexWork.Exists(path)) return [];
        try
        {
            var raw = TaskIndexWork.ReadBoundedText(path, BoundedFileRead.SidecarBytes);
            if (raw is null)
            {
                _logger.LogWarning(
                    "Skipping post-processing lifecycle checks from {Path}: file exceeds {MaxBytes} bytes",
                    path, BoundedFileRead.SidecarBytes);
                return [];
            }
            var snapshot = JsonSerializer.Deserialize<LifecycleSnapshot>(raw, TaskJsonFile.ReadOpts);
            return snapshot?.PostProcessingChecks ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Failed to read post-processing lifecycle checks from {Path}; returning an empty projection",
                path);
            return [];
        }
    }

    /// <summary>
    /// Reads the optional <c>taskType</c> field from <c>task.json</c>. Missing
    /// or unknown values fall back to <see cref="TaskTypes.Chore"/>, the
    /// safe neutral default for legacy and technical work that predates the
    /// field. No write-back: lazy defaulting keeps boot scans cheap.
    /// </summary>
    private static string ReadTaskType(JsonElement raw)
    {
        if (!raw.TryGetProperty("taskType", out var t)) return TaskTypes.Chore;
        if (t.ValueKind != JsonValueKind.String) return TaskTypes.Chore;
        return TaskTypes.Normalize(t.GetString());
    }

    internal static bool ReadNoBranchExpected(JsonElement raw)
    {
        if (raw.TryGetProperty("noBranchExpected", out var expected)
            && expected.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        return raw.TryGetProperty("taskType", out var taskType)
               && taskType.ValueKind == JsonValueKind.String
               && AcceptanceIntegrationPolicy.IsNoBranchTaskType(taskType.GetString());
    }

    /// <summary>
    /// Reads the F33 Linear-style reference key (<c>ATP-130</c>, <c>RB-42</c>)
    /// from <c>task.json</c>. Returns null when the field is absent or
    /// non-string so the UI can fall back to <see cref="TaskInfo.Id"/>.
    /// </summary>
    private static string? ReadReferenceKey(JsonElement raw)
    {
        if (!raw.TryGetProperty("key", out var k)) return null;
        if (k.ValueKind != JsonValueKind.String) return null;
        var value = k.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// Reads the optional <c>tags</c> string array from <c>task.json</c>. Drops
    /// non-string entries. Returns an empty list when the field is absent or
    /// the wrong shape; never throws on a malformed value.
    /// </summary>
    private static List<string> ReadTags(JsonElement raw)
    {
        if (!raw.TryGetProperty("tags", out var arr)) return [];
        if (arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var s = item.GetString();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
        }
        return list;
    }

    private static string? ReadTaggingStatus(JsonElement raw)
    {
        if (!raw.TryGetProperty("taggingStatus", out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var status = value.GetString();
        return status is "tagged" or "tags-proposed" ? status : null;
    }

    /// <summary>
    /// Reads the F34 <c>"references"</c> object from <c>task.json</c>. Absent,
    /// null, or non-object yields an empty <see cref="TaskReferences"/>; a
    /// malformed object is tolerated the same way so a bad edge can never
    /// fail the whole scan.
    /// </summary>
    private static TaskReferences ReadReferences(JsonElement raw)
    {
        if (!raw.TryGetProperty("references", out var refs) || refs.ValueKind != JsonValueKind.Object)
            return new TaskReferences();
        try
        {
            return JsonSerializer.Deserialize<TaskReferences>(refs.GetRawText(), TaskJsonFile.ReadOpts)
                ?? new TaskReferences();
        }
        catch
        {
            return new TaskReferences();
        }
    }

    private static List<RelatedWikiPage> ReadRelatedWikiPages(JsonElement raw, WatchPathEntry entry)
    {
        if (!raw.TryGetProperty("relatedWikiPages", out var refs) || refs.ValueKind != JsonValueKind.Array)
            return [];
        try
        {
            var pages = JsonSerializer.Deserialize<List<RelatedWikiPage>>(refs.GetRawText(), TaskJsonFile.ReadOpts) ?? [];
            var root = string.IsNullOrWhiteSpace(entry.RepositoryPath) ? entry.RootPath : entry.RepositoryPath;
            return pages
                .Where(p => !string.IsNullOrWhiteSpace(p.RelPath))
                .GroupBy(p => p.RelPath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First() with
                {
                    Exists = !string.IsNullOrWhiteSpace(root)
                        && File.Exists(Path.Combine(root!, g.First().RelPath.Replace('/', Path.DirectorySeparatorChar)))
                })
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Reads the append-only <c>provenance</c> object (ASS-1724) if present.
    /// Returns null on legacy <c>task.json</c> files that predate the field.
    /// </summary>
    private static TaskProvenance? ReadProvenance(JsonElement raw)
    {
        if (!raw.TryGetProperty("provenance", out var prov) || prov.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return JsonSerializer.Deserialize<TaskProvenance>(prov.GetRawText(), TaskJsonFile.ReadOpts);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the <c>externalCompletion</c> object written by the out-of-band
    /// completion endpoint. Returns null on tasks finished through the normal
    /// runner/review path (the common case). See
    /// <see cref="ExternalCompletionInfo"/>.
    /// </summary>
    private static ExternalCompletionInfo? ReadExternalCompletion(JsonElement raw)
    {
        if (!raw.TryGetProperty("externalCompletion", out var ext) || ext.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return JsonSerializer.Deserialize<ExternalCompletionInfo>(ext.GetRawText(), TaskJsonFile.ReadOpts);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// AGT-2795: reads the structured <c>decision</c> object off a decision card.
    /// Returns null when absent or malformed so a corrupt block renders the card
    /// inert rather than fatal.
    /// </summary>
    private static DecisionContent? ReadDecision(JsonElement raw)
    {
        if (!raw.TryGetProperty("decision", out var dec) || dec.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return JsonSerializer.Deserialize<DecisionContent>(dec.GetRawText(), TaskJsonFile.ReadOpts);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads <c>pending-intent.json</c> if present. Returns null when the
    /// job has no saved follow-up draft. See <see cref="PendingIntent"/>.
    /// </summary>
    private static PendingIntent? ReadPendingIntent(string jobFolder)
    {
        var path = Path.Combine(jobFolder, "pending-intent.json");
        if (!TaskIndexWork.Exists(path)) return null;
        try
        {
            // The draft carries a free-text operator prompt, so it gets the
            // larger text cap rather than the sidecar cap (AGT-2991).
            var raw = TaskIndexWork.ReadBoundedText(path, BoundedFileRead.EvidenceTextBytes);
            return raw is null ? null : JsonSerializer.Deserialize<PendingIntent>(raw, TaskJsonFile.ReadOpts);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Run-Liveness Slice B: the UTC time a 3-progress card's steer-pending wait
    /// started, read from the durable <c>steer-pending.json</c> marker. Only
    /// 3-progress cards carry the wait, so the file probe is skipped otherwise.
    /// The wait-start is read directly (not through the runner marker type) to
    /// keep the scanner free of a Runner-layer dependency.
    /// </summary>
    private static DateTime? ReadSteerPendingSince(string jobFolder, string state)
    {
        if (!string.Equals(state, TaskStates.Progress, StringComparison.OrdinalIgnoreCase)) return null;
        var path = Path.Combine(jobFolder, "steer-pending.json");
        if (!TaskIndexWork.Exists(path)) return null;
        try
        {
            var raw = TaskIndexWork.ReadBoundedText(path, BoundedFileRead.SidecarBytes);
            if (raw is null) return null;
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("waitStartedAt", out var el)
                && el.ValueKind == JsonValueKind.String
                && el.TryGetDateTime(out var dt))
                return dt.ToUniversalTime();
        }
        catch (Exception __ex)
        {
            SilentCatch.Note(__ex, "TaskScannerService: torn / unreadable steer-pending.json - no wait pill");
        }
        return null;
    }

    /// <summary>
    /// AGT-5018: a concept card in Human review waits for its concept review.
    /// The sight-review marker (<c>steer-pending.json</c>, kind
    /// <c>concept-sight-review</c>) adds the question and the wait start when
    /// the delivery wrote it; a concept moved there another way still carries
    /// the marker, so the decision desk lists every such card under Concept review.
    /// </summary>
    internal static ConceptReviewMarker? ReadConceptReview(string jobFolder, string state, string? mode)
    {
        if (!string.Equals(state, TaskStates.HumanReview, StringComparison.OrdinalIgnoreCase)
            || !TaskModes.IsConcept(mode)) return null;
        var path = Path.Combine(jobFolder, "steer-pending.json");
        if (!TaskIndexWork.Exists(path)) return new(null, null);
        try
        {
            var raw = TaskIndexWork.ReadBoundedText(path, BoundedFileRead.SidecarBytes);
            if (raw is null) return new(null, null);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("kind", out var kind) || kind.GetString() != "concept-sight-review")
                return new(null, null);
            var question = root.TryGetProperty("question", out var q) && q.ValueKind == JsonValueKind.String
                ? q.GetString() : null;
            DateTime? since = root.TryGetProperty("waitStartedAt", out var started)
                && started.ValueKind == JsonValueKind.String && started.TryGetDateTime(out var at)
                    ? at.ToUniversalTime() : null;
            return new(question, since);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TaskScannerService: unreadable steer-pending.json - concept review without question");
            return new(null, null);
        }
    }

    /// <summary>
    /// AGT-2492: projects the durable park marker onto the card. Only the two
    /// human-decision lanes carry it, so a card that has moved on never shows a
    /// stale blocker even if its marker file outlives the park.
    /// </summary>
    private ParkedBlockerStatus? ReadParkedStatus(string folder)
    {
        var status = ParkedBlockerMarker.ToStatus(ParkedBlockerMarker.TryRead(folder, _logger), DateTime.UtcNow);
        return status is null ? null : status with { FailureEvidence = DeliveryFailureEvidence.Read(folder) };
    }

    private ParkedBlockerStatus? ReadParkedBlocker(string jobFolder, string state)
    {
        if (ParkedBlockerCatalog.IsParkedLane(state) && ReadParkedStatus(jobFolder) is { } parked)
            return parked;
        if (_pipelineLog is not null && (state == TaskStates.Completed || GateEnvironmentRetryFactsReader.Lanes.Contains(state)))
            return ReadPublicationBlocker(_pipelineLog, jobFolder, state);
        _publicationFacts.TryRemove(jobFolder, out _);
        return null;
    }

    private NeedsInputStatus? ReadNeedsInput(string jobFolder, string state)
    {
        if (state is not (TaskStates.Escalated or TaskStates.HumanReview or TaskStates.Ready or TaskStates.Progress))
            return null;
        var artifact = NeedsInputArtifact.TryRead(jobFolder, _logger);
        if (artifact is null) return null;
        if (state == TaskStates.Escalated)
        {
            var blocker = ParkedBlockerMarker.TryRead(jobFolder, _logger);
            return string.Equals(blocker?.NeedsInputFile, NeedsInputArtifact.RelativePath, StringComparison.Ordinal)
                ? artifact
                : null;
        }
        if (state == TaskStates.HumanReview) return artifact;
        if (state == TaskStates.Progress)
            return ReadSteerPendingSince(jobFolder, state) is not null ? artifact : null;
        var pending = ReadPendingIntent(jobFolder);
        return string.Equals(pending?.Mode, ContinueModes.Steer, StringComparison.OrdinalIgnoreCase)
            ? artifact
            : null;
    }

    private const int OutcomeIssueTailBytes = 16 * 1024;

    private static TaskOutcomeIssue? ResolveOutcomeIssue(string jobFolder, string state)
    {
        var logPath = TaskPaths.CliOutputLog(jobFolder);
        if (!TaskIndexWork.Exists(logPath)) return null;

        var tail = ReadTailUtf8(logPath, OutcomeIssueTailBytes);
        if (string.IsNullOrWhiteSpace(tail)) return null;

        var acceptedVerdictSeen = string.Equals(state, TaskStates.Completed, StringComparison.OrdinalIgnoreCase);
        TaskIndexWork.Stat();
        var lastSeenAt = File.GetLastWriteTimeUtc(logPath);
        var lines = tail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();

            // Reconcile with the final verdict: the orchestrator's accept note
            // (move to 5-human-review / 6-completed) supersedes only the
            // verdict-contradicting ambiguity chips. Non-suppressible issues,
            // such as a failed task-branch push, must remain visible after the
            // lane move.
            if (IsAcceptReconcileLine(line))
            {
                acceptedVerdictSeen = true;
                continue;
            }

            if (line.Contains("[agent-git-violation]", StringComparison.OrdinalIgnoreCase))
                return BuildOutcomeIssue("agent-git-violation", "Agent git violation", "High", line, lastSeenAt);
            if (line.Contains("[worker-head-advanced]", StringComparison.OrdinalIgnoreCase))
                return BuildOutcomeIssue("worker-head-advanced", "Worker advanced HEAD", "Info", line, lastSeenAt);

            // Never derive an outcome issue from an orchestrator decision/reissue/
            // meta line or a supervisor line. Those carry prose - e.g. an accept
            // reason that mentions "classifier-unknown" - that must not be read as
            // a runner outcome and must never become the issue summary. The typed
            // issue tags ([classifier-unknown], [missing-terminal-sentinel], ...)
            // are NOT meta, so genuine outcome lines are still derived.
            if (IsOrchestratorMetaLine(line)) continue;

            if (TryResolveOutcomeIssue(line, lastSeenAt, out var issue))
            {
                // An accepted card should drop stale ambiguity chips, but keep
                // scanning because an older non-suppressible issue can still be
                // the real visible outcome.
                if (TaskOutcomeIssueReconciliation.ShouldSuppress(issue, acceptedVerdictSeen))
                    continue;
                return issue;
            }
        }

        return null;
    }

    private static readonly string[] OrchestratorMetaTags =
        ["[decision]", "[reissue]", "[heuristic]", "[intervention]", "[steer]", "[giveup]"];

    /// <summary>
    /// True for orchestrator decision/reissue/meta lines and supervisor lines.
    /// These carry prose, not a typed runner outcome, so they are never a source
    /// for a <see cref="TaskOutcomeIssue"/> (kind or summary).
    /// </summary>
    private static bool IsOrchestratorMetaLine(string line)
    {
        if (line.Contains("[supervisor]", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var tag in OrchestratorMetaTags)
            if (line.Contains(tag, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// True for the orchestrator's accept decision note (<c>Auto-review accepted
    /// "X" ... Moved to 5-human-review</c>) and the boot backfill's reconcile note.
    /// Both mark the run as accepted, which supersedes earlier outcome markers.
    /// </summary>
    private static bool IsAcceptReconcileLine(string line)
    {
        if (!line.Contains("[decision]", StringComparison.OrdinalIgnoreCase)) return false;
        return line.Contains("auto-review accepted", StringComparison.OrdinalIgnoreCase)
            || line.Contains("reconciled on accept", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ReadTailUtf8(string path, int maxBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length <= 0) return "";
            var length = (int)Math.Min(maxBytes, fs.Length);
            fs.Seek(-length, SeekOrigin.End);
            var buffer = new byte[length];
            var read = fs.Read(buffer, 0, length);
            TaskIndexWork.Read(read);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch
        {
            return "";
        }
    }

    private static bool TryResolveOutcomeIssue(string line, DateTime lastSeenAt, out TaskOutcomeIssue? issue)
    {
        issue = null;
        if (string.IsNullOrWhiteSpace(line)) return false;

        // EnvironmentBlocker takes precedence: the marker is the runtime
        // signal that the host environment (sandbox / logon session /
        // ACLs) refused to let the agent execute. Surfaced as its own
        // chip so the user does not waste time inspecting an empty
        // change set as if it were a normal permission denial.
        if (line.Contains("environment-blocker", StringComparison.OrdinalIgnoreCase) || line.Contains("[environment-blocker]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("environment-blocker", "Environment blocker", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("permission-blocked", StringComparison.OrdinalIgnoreCase) || line.Contains("permission denied and could not request permission", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("permission-blocked", "Permission blocked", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("watchdog-timeout", StringComparison.OrdinalIgnoreCase) || (line.Contains("[watchdog]", StringComparison.OrdinalIgnoreCase) && line.Contains("killed after", StringComparison.OrdinalIgnoreCase)))
        {
            issue = BuildOutcomeIssue("watchdog-timeout", "Watchdog timeout", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("[tool-router-error]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("tool-router-error", "Tool router error", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("[no-reply]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("no-reply", "No reply", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("empty-fast-exit", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("empty-fast-exit", "Empty fast exit", "High", line, lastSeenAt);
            return true;
        }
        // Quarantined / context-overflow are terminal, non-retryable circuit-breaker
        // outcomes (the run was parked in human review to stop an endless reissue
        // loop), so they rank High like the other unrecoverable runner outcomes.
        if (line.Contains("quarantined", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("quarantined", "Quarantined", "High", line, lastSeenAt);
            return true;
        }
        // Require the BRACKETED runner marker, never the bare word. The runner
        // emits "[worktree-containment] ..." (ProjectRunner) only on a real
        // containment violation. The previous bare-substring match also fired
        // when an AGENT merely *mentioned* the pipeline step in its stdout prose
        // (e.g. a self-modifying task describing `worktree-containment` /
        // `git-commit-attribution`) -> a false High-severity chip + spurious
        // reissue (ASS-914). The bracketed form is the runner's structured tag
        // and cannot be produced by the agent describing the pipeline.
        if (line.Contains("[worktree-containment]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("worktree-containment", "Worktree containment", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("[worktree-preparation-failed]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue(
                "worktree-preparation-failed",
                "worktree-preparation-failed",
                "High",
                line,
                lastSeenAt);
            return true;
        }
        if (line.Contains("[agent-git-violation]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("agent-git-violation", "Agent git violation", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("[worker-head-advanced]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("worker-head-advanced", "Worker advanced HEAD", "Info", line, lastSeenAt);
            return true;
        }
        if (line.Contains("[integration-conflict]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("integration-conflict", "Integration conflict", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("[integration-error]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("integration-error", "Integration error", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("[task-branch-unpushed]", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("task-branch-unpushed", "Task branch unpushed", "Warn", line, lastSeenAt);
            return true;
        }
        if (line.Contains("context-overflow", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("context-overflow", "Context overflow", "High", line, lastSeenAt);
            return true;
        }
        if (line.Contains("missing-terminal-sentinel", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("missing-terminal-sentinel", "Missing sentinel", "Warn", line, lastSeenAt);
            return true;
        }
        if (line.Contains("classifier-unknown", StringComparison.OrdinalIgnoreCase) || line.Contains("could not classify the agent's reply", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("classifier-unknown", "Classifier unknown", "Warn", line, lastSeenAt);
            return true;
        }
        if (line.Contains("heuristic-done", StringComparison.OrdinalIgnoreCase))
        {
            issue = BuildOutcomeIssue("heuristic-done", "Heuristic done", "Warn", line, lastSeenAt);
            return true;
        }

        return false;
    }

    private static TaskOutcomeIssue BuildOutcomeIssue(string kind, string label, string severity, string rawLine, DateTime lastSeenAt)
    {
        var technicalDetails = NormalizeOutcomeLine(rawLine);
        return new()
        {
            Kind = kind,
            Label = label,
            Severity = severity,
            Summary = SummarizeOutcomeLine(technicalDetails),
            TechnicalDetails = technicalDetails,
            LastSeenAt = lastSeenAt
        };
    }

    private static string NormalizeOutcomeLine(string line)
    {
        var trimmed = line.Trim();
        var end = trimmed.IndexOf(']');
        if (trimmed.StartsWith("[", StringComparison.Ordinal) && end > 0)
        {
            trimmed = trimmed[(end + 1)..].Trim();
        }
        return trimmed;
    }

    private static string SummarizeOutcomeLine(string normalizedLine)
    {
        var trimmed = normalizedLine.Trim();
        if (trimmed.Length <= 260) return trimmed;
        return trimmed[..257].TrimEnd() + "...";
    }

    /// <summary>
    /// Reads any <c>prompt-N.md</c> siblings of <c>prompt.md</c> in the job
    /// folder and returns them ordered by N. Used by the Task Description
    /// pane to render the blog-style timeline of task extensions written by
    /// Extend mode.
    /// </summary>
    internal static List<TaskPromptHistoryEntry> ReadPromptHistory(string jobFolder)
    {
        var result = new List<TaskPromptHistoryEntry>();
        if (!Directory.Exists(jobFolder)) return result;
        foreach (var path in Directory.EnumerateFiles(jobFolder, "prompt-*.md"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var dash = name.IndexOf('-');
            if (dash < 0 || dash >= name.Length - 1) continue;
            if (!int.TryParse(name[(dash + 1)..], out var index)) continue;
            string body;
            try { body = File.ReadAllText(path); TaskSwitchTrace.FileRead(); }
            catch { continue; }
            DateTime writtenAt;
            try { writtenAt = File.GetLastWriteTimeUtc(path); }
            catch { writtenAt = DateTime.UtcNow; }
            result.Add(new TaskPromptHistoryEntry
            {
                Index = index,
                FileName = Path.GetFileName(path),
                Markdown = body,
                WrittenAt = writtenAt
            });
        }
        result.Sort((a, b) => a.Index.CompareTo(b.Index));
        return result;
    }

    /// <summary>
    /// Returns the in-memory summary state if there is one, otherwise infers
    /// a baseline from disk: <c>Ready</c> for a generated status.md,
    /// <c>Degraded</c> for the marked transition fallback, and <c>None</c> when
    /// absent. A backend restart therefore preserves the honest distinction
    /// without requiring another core run.
    /// </summary>
    internal TaskSummaryState ResolveSummaryState(string jobKey, string? statusMarkdown)
    {
        var live = _summaryService.GetState(jobKey);
        if (live != null) return live;
        return new TaskSummaryState
        {
            Status = string.IsNullOrWhiteSpace(statusMarkdown)
                ? TaskSummaryStatus.None
                : statusMarkdown.Contains(TaskTransitionService.ResultScaffoldMarker, StringComparison.Ordinal)
                    ? TaskSummaryStatus.Degraded
                    : TaskSummaryStatus.Ready,
            BytesWritten = statusMarkdown?.Length
        };
    }

    /// <summary>
    /// Reads <c>sessionChain</c> from task.json with a tolerant fallback: if the
    /// field is missing but a legacy <c>sessionName</c> exists, return a single-
    /// element chain. Anything else returns an empty list.
    /// </summary>
    /// <summary>
    /// Reads the task's commit chain from <c>task.json</c>. Returns a tuple
    /// <c>(chain, legacy)</c> where <c>chain</c> is the ordered list of
    /// commits this task has produced (oldest -&gt; newest) and <c>legacy</c>
    /// is the singular <see cref="TaskInfo.Commit"/> value kept for
    /// backwards compatibility with consumers that have not been
    /// migrated. Reads three shapes:
    /// <list type="bullet">
    /// <item><c>commits</c> is an array of objects -&gt; chain = array,
    ///   legacy = last entry.</item>
    /// <item><c>commits</c> is missing but <c>commit</c> is an object -&gt;
    ///   chain = [commit], legacy = commit (the legacy single-commit
    ///   shape that predates this work).</item>
    /// <item>Neither field present -&gt; chain = [], legacy = null.</item>
    /// </list>
    /// </summary>
    private static (List<TaskCommitInfo> chain, TaskCommitInfo? legacy) ReadCommitChain(JsonElement raw)
    {
        var chain = new List<TaskCommitInfo>();
        if (raw.TryGetProperty("commits", out var commitsEl) && commitsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in commitsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var parsed = JsonSerializer.Deserialize<TaskCommitInfo>(item.GetRawText(), TaskJsonFile.ReadOpts);
                if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Sha))
                    chain.Add(TaskCommitRepository.NormalizeLegacy(parsed));
            }
        }
        TaskCommitInfo? legacy = null;
        if (raw.TryGetProperty("commit", out var commitEl) && commitEl.ValueKind == JsonValueKind.Object)
        {
            legacy = JsonSerializer.Deserialize<TaskCommitInfo>(commitEl.GetRawText(), TaskJsonFile.ReadOpts);
            if (legacy is not null) legacy = TaskCommitRepository.NormalizeLegacy(legacy);
        }
        if (chain.Count == 0 && legacy != null && !string.IsNullOrWhiteSpace(legacy.Sha))
        {
            chain.Add(legacy);
        }
        if (chain.Count > 0)
        {
            // Singular field always tracks the newest entry so legacy
            // consumers see the latest commit, not a stale first one.
            legacy = chain[^1];
        }
        return (chain, legacy);
    }

    private static List<string> ReadSessionChain(JsonElement raw)
    {
        if (raw.TryGetProperty("sessionChain", out var chain) && chain.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in chain.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    list.Add(s);
            }
            return list;
        }
        if (raw.TryGetProperty("sessionName", out var sn) && sn.ValueKind == JsonValueKind.String
            && sn.GetString() is { Length: > 0 } legacy)
        {
            return [legacy];
        }
        return [];
    }

    internal ContextUsageSnapshot? ReadContextUsage(string jobDir)
    {
        var jobJsonPath = Path.Combine(jobDir, "task.json");
        if (!File.Exists(jobJsonPath)) return null;

        try
        {
            string json;
            JsonElement raw;
            using (TaskSwitchTrace.Span("task.json"))
            {
                json = File.ReadAllText(jobJsonPath);
                TaskSwitchTrace.FileRead();
                raw = JsonSerializer.Deserialize<JsonElement>(json, TaskJsonFile.ReadOpts);
            }
            if (!raw.TryGetProperty("contextUsage", out var contextUsage) || contextUsage.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return JsonSerializer.Deserialize<ContextUsageSnapshot>(contextUsage.GetRawText(), TaskJsonFile.ReadOpts);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read contextUsage from {TaskDir}", jobDir);
            return null;
        }
    }

    public string? ReadJobFile(string jobId, string fileName, string? watchPath = null)
    {
        var info = FindJob(jobId, watchPath);
        if (info == null) return null;

        // Path-traversal guard: only files directly in the job root.
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains("..") || fileName.Contains('/') || fileName.Contains('\\'))
            return null;

        // Editable / always-known files plus any supported document the agents
        // or operators drop in the job root (surfaced by the Files tab).
        // Structured aspect verdicts also ship as `aspect-*.json`; those are
        // served too so the Files tab can fetch and render them structurally.
        // HTML is interactive only inside the frontend's allow-scripts sandbox;
        // allow-same-origin stays deliberately omitted there.
        var allowed = new[] { "prompt.md", "status.md", "task.json" };
        var isMarkdown = fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
        var isHtml = fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        var isAspectJson = fileName.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        if (!allowed.Contains(fileName) && !isMarkdown && !isHtml && !isAspectJson) return null;

        return ReadFileOrNull(Path.Combine(info.FolderPath, fileName));
    }

    /// <summary>
    /// Lists every supported document directly in the job root, sorted for the
    /// Files tab (prompt first, then aspect-* alphabetical, then *_NOTE / *_NOTES
    /// alphabetical, then everything else). Supported documents are Markdown,
    /// HTML, and structured aspect JSON. <c>status.md</c> is excluded because it
    /// has its own Protocol tab. Subfolders
    /// (<c>logs/</c>, <c>results/</c>, <c>attachments/</c>) are out of scope.
    /// </summary>
    public TaskArtifactsResponse? ListArtifacts(string jobId, string? watchPath = null)
    {
        var info = FindJob(jobId, watchPath);
        if (info == null) return null;

        var dir = info.FolderPath;
        if (!Directory.Exists(dir)) return new TaskArtifactsResponse { JobId = jobId, Files = [] };

        var generated = _fileGenerationIndex?.ReadForJob(dir)
            ?? new Dictionary<string, FileGenerationMeta>(StringComparer.OrdinalIgnoreCase);
        var artifacts = new List<TaskArtifact>();

        // Structured aspect JSON is the preferred (source-of-truth) artefact:
        // list it, and remember its stem so the markdown twin below is
        // suppressed — one card per aspect, not two. Legacy runs that only
        // wrote the markdown still surface it (their stem is never recorded).
        var suppressedMdTwins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(dir, "aspect-*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            var artifact = BuildArtifact(path, name, generated);
            if (artifact is null) continue;
            artifacts.Add(artifact);
            suppressedMdTwins.Add(Path.GetFileNameWithoutExtension(name) + ".md"); // aspect-x.json -> aspect-x.md
        }

        foreach (var path in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (string.Equals(name, "status.md", StringComparison.OrdinalIgnoreCase)) continue;
            if (suppressedMdTwins.Contains(name)) continue;

            var artifact = BuildArtifact(path, name, generated);
            if (artifact is null) continue;
            artifacts.Add(artifact);
        }

        // Self-contained HTML artifacts use the same Files-tab card contract as
        // Markdown. The frontend renders them with scripts enabled in an opaque
        // origin, so they can be interactive without Studio DOM or state access.
        foreach (var path in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) continue;

            var artifact = BuildArtifact(path, name, generated);
            if (artifact is null) continue;
            artifacts.Add(artifact);
        }

        artifacts.Sort(CompareArtifactsForFilesTab);

        return new TaskArtifactsResponse { JobId = jobId, Files = artifacts };
    }

    private static TaskArtifact? BuildArtifact(
        string path, string name, IReadOnlyDictionary<string, FileGenerationMeta> generated)
    {
        var (kind, aspectName) = ClassifyArtifact(name);
        FileInfo fi;
        try { fi = new FileInfo(path); }
        catch { return null; }

        return new TaskArtifact
        {
            Name = name,
            SizeBytes = fi.Length,
            Mtime = fi.LastWriteTimeUtc,
            Kind = kind,
            AspectName = aspectName,
            Generation = generated.GetValueOrDefault(name),
        };
    }

    private static (TaskArtifactKind Kind, string? AspectName) ClassifyArtifact(string fileName)
    {
        if (string.Equals(fileName, "prompt.md", StringComparison.OrdinalIgnoreCase))
            return (TaskArtifactKind.Prompt, null);

        // Aspect verdicts ship as a structured `.json` source of truth plus a
        // human-readable `.md` twin; both classify as Aspect so the Files tab
        // renders either shape (structured card for JSON, markdown for legacy).
        if (fileName.StartsWith("aspect-", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var ext in new[] { ".json", ".md" })
            {
                if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    var aspect = fileName.Substring(
                        "aspect-".Length, fileName.Length - "aspect-".Length - ext.Length);
                    return (TaskArtifactKind.Aspect, aspect);
                }
            }
        }

        if (fileName.StartsWith("code-review-", StringComparison.OrdinalIgnoreCase) &&
            fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return (TaskArtifactKind.CodeReview, null);

        if (fileName.EndsWith("_NOTE.md", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith("_NOTES.md", StringComparison.OrdinalIgnoreCase))
            return (TaskArtifactKind.Note, null);

        return (TaskArtifactKind.Other, null);
    }

    private static int CompareArtifactsForFilesTab(TaskArtifact a, TaskArtifact b)
    {
        // Prompt always wins; otherwise group by kind ordinal, then by display key.
        int rank(TaskArtifact x) => x.Kind switch
        {
            TaskArtifactKind.Prompt => 0,
            TaskArtifactKind.Aspect => 1,
            TaskArtifactKind.CodeReview => 2,
            TaskArtifactKind.Note   => 3,
            _                      => 4,
        };

        var rA = rank(a);
        var rB = rank(b);
        if (rA != rB) return rA.CompareTo(rB);

        // Within aspect group, sort by aspect name; otherwise by file name.
        var keyA = a.Kind == TaskArtifactKind.Aspect ? (a.AspectName ?? a.Name) : a.Name;
        var keyB = b.Kind == TaskArtifactKind.Aspect ? (b.AspectName ?? b.Name) : b.Name;
        return string.Compare(keyA, keyB, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadFileOrNull(string path)
    {
        if (!TaskIndexWork.Exists(path)) return null;
        var body = File.ReadAllText(path);
        TaskSwitchTrace.FileRead();
        return body;
    }

    public (string? Path, string? ContentType) ResolveAttachment(string jobId, string fileName, string? watchPath = null)
        => ResolveJobBinaryFile(jobId, "attachments", fileName, watchPath);

    /// <summary>
    /// Resolves a file below the task's <c>results/</c> folder for the guarded
    /// artifact-serving route. Nested paths are allowed, but rooted paths,
    /// traversal, and any resolved path outside the results root are rejected.
    /// Known preview types keep an inline MIME type; unknown types retain the
    /// previous octet-stream/download behavior.
    /// </summary>
    public (string? Path, string? ContentType) ResolveResult(string jobId, string relativePath, string? watchPath = null)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return (null, null);

        var normalized = relativePath.Replace('\\', '/');
        if (Path.IsPathRooted(normalized)) return (null, null);
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
            return (null, null);

        var info = FindJob(jobId, watchPath);
        if (info == null) return (null, null);

        var fullPath = ResolveArtifactPath(info, "results", Path.Combine(segments));
        return fullPath is null ? (null, null) : (fullPath, ResultContentType(fullPath));
    }

    private static string ResultContentType(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
    }

    private (string? Path, string? ContentType) ResolveJobBinaryFile(string jobId, string subDir, string fileName, string? watchPath)
    {
        if (string.IsNullOrWhiteSpace(fileName) || Path.IsPathRooted(fileName)
            || fileName.Contains("..") || fileName.Contains('/') || fileName.Contains('\\'))
            return (null, null);

        var info = FindJob(jobId, watchPath);
        if (info == null) return (null, null);

        var fullPath = ResolveArtifactPath(info, subDir, fileName);
        if (fullPath is null) return (null, null);

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var contentType = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
        return (fullPath, contentType);
    }

    /// <summary>
    /// Shares the regular-file boundary for task artifacts. Anchor link checks
    /// at the authoritative task folder so a linked artifact root is refused too.
    /// </summary>
    private static string? ResolveArtifactPath(TaskInfo info, string subDir, string relativePath)
    {
        try
        {
            var root = Path.GetFullPath(Path.Combine(info.FolderPath, subDir));
            var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
            var rootPrefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return fullPath.StartsWith(rootPrefix, comparison)
                && FilesystemPathBoundary.IsRegularFileUnder(info.FolderPath, fullPath)
                    ? fullPath : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static List<TaskLogEntry> BuildLog(string dir)
    {
        var entries = new List<TaskLogEntry>();

        var jobJson = Path.Combine(dir, "task.json");
        if (File.Exists(jobJson))
        {
            entries.Add(new TaskLogEntry
            {
                Timestamp = File.GetCreationTime(jobJson),
                Event = "Job created"
            });
        }

        var promptMd = Path.Combine(dir, "prompt.md");
        if (File.Exists(promptMd))
        {
            entries.Add(new TaskLogEntry
            {
                Timestamp = File.GetLastWriteTime(promptMd),
                Event = "Prompt written"
            });
        }

        var statusMd = Path.Combine(dir, "status.md");
        if (File.Exists(statusMd))
        {
            entries.Add(new TaskLogEntry
            {
                Timestamp = File.GetLastWriteTime(statusMd),
                Event = "Status updated"
            });
        }

        // Pick up any files in a logs/ subfolder as log entries
        var logsDir = Path.Combine(dir, "logs");
        if (Directory.Exists(logsDir))
        {
            foreach (var f in Directory.GetFiles(logsDir, "*", SearchOption.AllDirectories).Take(30))
            {
                entries.Add(new TaskLogEntry
                {
                    Timestamp = File.GetLastWriteTime(f),
                    Event = "Log entry",
                    Detail = Path.GetFileName(f)
                });
            }
        }

        return entries.OrderBy(e => e.Timestamp).ToList();
    }

    /// <summary>
    /// Cheap folder fingerprint that gates the live-folder fast path. Covers
    /// exactly the stats <see cref="GetLastActivityTime"/> pays plus the lengths
    /// of the two tail-scanned logs and the cold-archive manifest, so a matching
    /// fingerprint guarantees the parsed <c>task.json</c>, the
    /// <c>cli-output.log</c>/<c>session-events.jsonl</c> tails, archive state,
    /// and the derived last-activity time are all unchanged. Marker files
    /// are intentionally excluded — they are re-applied per scan. The passed
    /// <paramref name="taskJsonInfo"/> is reused so task.json is not re-stat'd.
    /// </summary>
    private static LiveFolderFingerprint ComputeLiveFingerprint(string jobDir, FileInfo taskJsonInfo)
    {
        var cliOutput = StatFile(TaskPaths.CliOutputLog(jobDir));
        var sessionEvents = StatFile(TaskPaths.SessionEventsLog(jobDir));
        var statusMd = StatFile(Path.Combine(jobDir, "status.md"));
        var archiveManifest = StatFile(Path.Combine(jobDir, "archive-manifest.json"));

        return new LiveFolderFingerprint(
            taskJsonInfo.Length, taskJsonInfo.LastWriteTimeUtc,
            StatDir(jobDir),
            StatDir(Path.Combine(jobDir, "logs")),
            StatDir(Path.Combine(jobDir, "results")),
            StatDir(Path.Combine(jobDir, "attachments")),
            statusMd.WriteUtc,
            cliOutput.Length, cliOutput.WriteUtc,
            sessionEvents.Length, sessionEvents.WriteUtc,
            archiveManifest.Length, archiveManifest.WriteUtc);

        // One stat per path; a missing file/dir yields a stable sentinel so its
        // later appearance flips the fingerprint and forces a re-parse.
        static (long Length, DateTime WriteUtc) StatFile(string path)
        {
            TaskIndexWork.Stat();
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.Length, fi.LastWriteTimeUtc) : (-1L, default);
        }

        static DateTime StatDir(string path)
        {
            TaskIndexWork.Stat();
            var di = new DirectoryInfo(path);
            return di.Exists ? di.LastWriteTimeUtc : default;
        }
    }

    /// <summary>
    /// Re-reads the un-fingerprinted marker files and projects their fields onto a
    /// reused live <see cref="TaskInfo"/>. These markers (quota-wait, pending
    /// intent, post-processing lifecycle, steer-pending, park) can be written in
    /// place without changing the folder fingerprint, so they must be refreshed on
    /// every scan even when the fast path skips the full parse.
    /// </summary>
    internal TaskInfo ApplyVolatileMarkers(TaskInfo cached, string jobDir)
    {
        TaskIndexWork.MarkerRow();
        return WithMergeRoundFact(cached with
        {
            QuotaWait = QuotaWaitMarker.ToStatus(QuotaWaitMarker.TryRead(jobDir, _logger)),
            CauseWait = CauseWaitMarker.ToStatus(CauseWaitMarker.TryRead(jobDir, _logger)),
            QuotaFallback = AgentStudio.Cli.QuotaFallbackMarker.ToStatus(AgentStudio.Cli.QuotaFallbackMarker.TryRead(jobDir, _logger)),
            PendingIntent = ReadPendingIntent(jobDir),
            WaitingForEngineDecision = IsWaitingForEngine(jobDir, cached.ProjectName, cached.Id, cached.State),
            OlderBriefDelivery = OlderBriefDeliveryStore.Read(jobDir),
            PostProcessingChecks = ReadPostProcessingChecks(jobDir, cached.State),
            SteerPendingSince = ReadSteerPendingSince(jobDir, cached.State),
            ConceptReview = ReadConceptReview(jobDir, cached.State, cached.Mode),
            ParkedBlocker = ReadParkedBlocker(jobDir, cached.State),
            NeedsInput = ReadNeedsInput(jobDir, cached.State),
            Preview = AgentStudio.Deploy.CardPreviewStore.Read(jobDir)?.Preview,
        });
    }

    // Reads the lane, the references and the pending intent of the card, so it runs after them.
    private static TaskInfo WithMergeRoundFact(TaskInfo card)
    {
        var waives = AgentStudio.Integration.MergeRoundDependencies.AreWaived(card);
        return card.MergeRoundWaivesDependencies == waives ? card : card with { MergeRoundWaivesDependencies = waives };
    }

    private static DateTime GetLastActivityTime(string dir)
    {
        try
        {
            // Directory mtimes plus the small set of files that drive card
            // freshness are a bounded approximation. The former recursive
            // walk visited every result and log artifact in every live task,
            // making one snapshot refresh proportional to workspace history.
            var latest = Directory.GetLastWriteTimeUtc(dir);
            foreach (var subdirectory in new[] { "logs", "results", "attachments" })
            {
                var path = Path.Combine(dir, subdirectory);
                if (Directory.Exists(path))
                    latest = Max(latest, Directory.GetLastWriteTimeUtc(path));
            }
            foreach (var path in new[]
                     {
                         Path.Combine(dir, "task.json"),
                         Path.Combine(dir, "status.md"),
                         TaskPaths.CliOutputLog(dir),
                         TaskPaths.SessionEventsLog(dir),
                     })
            {
                if (File.Exists(path))
                    latest = Max(latest, File.GetLastWriteTimeUtc(path));
            }
            return latest.ToLocalTime();
        }
        catch { return Directory.GetLastWriteTime(dir); }

        static DateTime Max(DateTime left, DateTime right) => left >= right ? left : right;
    }

}
