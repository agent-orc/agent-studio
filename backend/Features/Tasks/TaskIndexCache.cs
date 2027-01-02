using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

using AgentStudio.Clients;

namespace AgentStudio.Tasks;

/// <summary>
/// In-memory snapshot cache of <see cref="TaskInfo"/> across all watch paths,
/// invalidated by <see cref="TaskWatcherService"/> events and by direct
/// notifications from mutation services. The polled hot paths
/// (<c>/api/tasks</c>, <c>/api/tasks/grouped</c>, <c>/api/runner/status</c>,
/// <c>FindJob</c>, <c>GetJobDetail</c>, supervisor observations) all bottom
/// out in <see cref="TaskScannerService.ScanAllJobs"/>; routing that call
/// through this cache turns each poll from an O(N) disk walk + JSON parse
/// into an O(1) reference return when nothing changed.
///
/// <para><b>Consistency model:</b> read-after-write is guaranteed for any
/// mutation that calls <see cref="Invalidate"/>. The FileSystemWatcher
/// signal (trailing-edge debounced in <see cref="TaskWatcherService"/>) covers
/// external changes - things touched outside the API. There is also a
/// 15-minute background folder-stamp reconciliation so a missed watcher event
/// cannot produce an indefinitely stale view.</para>
///
/// <para><b>Board reads (AGT-3088)</b> do not use that global contract. A
/// board read takes one already published generation through
/// <see cref="AcquireBoardReadAsync"/> and pins it with <see cref="Pin"/>, so
/// every nested index read of that request (snapshot, reference graph, runner
/// status, the validator's generation) answers from the same generation and
/// never refreshes on the request path. A dirty or expired cache starts one
/// background refresh instead. Once a snapshot exists, no board read waits
/// for a mutation or a rebuild, including a write from the same client. The
/// cold first read answers from the persisted board marked restored (S5) and
/// awaits the first publication only when no board was ever persisted. When a background refresh
/// publishes data that a
/// board read was served stale against, one debounced bulk-changed push tells
/// clients to revalidate. Full-detail reads use resident per-card facts and
/// wait only for publication of that card. Other callers keep the global
/// semantics described above.</para>
///
/// <para><b>Concurrency:</b> the cache slot is one immutable
/// <see cref="TaskIndexPublication"/> swapped under a coarse lock; readers
/// under the lock get a stable snapshot. Refresh is single-flight. While one
/// thread is rescanning, readers dirtied only by external watcher churn see
/// the previous snapshot rather than queueing behind the disk walk. A reader
/// whose required mutation generation at reader entry is newer than the
/// published snapshot awaits that same refresh without spinning and, when
/// necessary, admits exactly one follow-up refresh. Later overlapping
/// mutations do not move that reader's consistency target. This preserves API
/// read-after-write without a thundering herd or starvation under continuous
/// mutation churn.</para>
/// </summary>
public sealed class TaskIndexCache : IDisposable
{
    /// <summary>Coalescing window for the bulk-changed push after a background publish.</summary>
    internal static readonly TimeSpan BulkChangedDebounce = TimeSpan.FromMilliseconds(250);
    /// <summary>
    /// Default wait before a background refresh scans, so mutation readers
    /// arriving together share one scan. <c>TaskIndexCache:RefreshCoalesceMilliseconds</c>
    /// overrides it; a fixture that drives one reader at a time sets 0.
    /// </summary>
    internal static readonly TimeSpan RefreshCoalesceWindow = TimeSpan.FromMilliseconds(200);

    private readonly TimeSpan _safetyTtl;
    private readonly TimeSpan _refreshCoalesceWindow;
    private readonly TimeSpan _reconciliationInterval;
    private readonly TimeProvider _time;
    private readonly Func<List<TaskInfo>> _scanAllJobsRaw;
    private readonly bool _incremental;
    private readonly Dictionary<string, TaskInfo> _folderFacts = new(PathComparer);
    private readonly Dictionary<string, object?> _folderStamps = new(PathComparer);
    private readonly HashSet<string> _pendingFolderPaths = new(PathComparer);
    private bool _enumerateFolders;
    private ITimer? _reconciliationTimer;
    // Set once by Dispose. A refresh that finishes later must not start a
    // periodic timer again: an active timer is a process-wide root.
    private volatile bool _disposed;
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly TaskScannerService _scanner;
    private readonly Action? _beforeRefreshGenerationCapture;
    private readonly ILogger<TaskIndexCache> _logger;

    // Cache slot: snapshot + when it was taken + whether a mutation/watcher
    // event marked it stale before the next read got there.
    private readonly Lock _lock = new();
    private readonly Lock _corePublicationLock = new();
    // One published generation: the live board partition, the archive
    // partition of the same scan, and the reference graphs built from it. The
    // terminal 7-archive lane is kept out of the live partition (board reads
    // must never page through hundreds of terminal cards), but the
    // slim-hydrated archived records are still walked once per refresh, so they
    // are kept for the dedicated paged archive read (ASS-1727) instead of
    // re-walking disk for that endpoint.
    private TaskIndexPublication _publication = TaskIndexPublication.Empty;
    // Core is keyed independently of the freshness-enforcing board partitions.
    private Dictionary<string, TaskCoreRecord> _core = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, TaskInfo> _coreFactsByFolder = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private Dictionary<string, TaskInfo[]> _coreFactsByIdentity = new(StringComparer.OrdinalIgnoreCase);
    private TaskReferenceIndex _coreReferences = TaskReferenceIndex.Build([]);
    private readonly Dictionary<string, long> _coreRevisionByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _coreRevisionVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingCorePublication> _pendingCorePublications =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removedCoreKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _removedCoreKeyVersions = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, TaskCoreRecord> _coreByFolder = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> _staleCoreFolders = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, int> _pendingCoreFolders = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    // Tombstones are retained so a scan started before a move cannot resurrect
    // its old folder. Direct publications and pending watcher reads advance
    // these versions; _staleCoreFolders distinguishes the pending reads.
    private readonly Dictionary<string, long> _coreFolderVersions = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCoreSourceStamp> _coreTaskStamps = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCoreSourceStamp> _apiTaskStamps = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private long _coreWriteGeneration;
    private long _coreDependencyGeneration;
    private long _coreScanSequence;
    public event Action<long, IReadOnlyList<TaskInfo>>? CoreRescanCompleted;

    public long CoreScanSequence
    {
        get { lock (_lock) return _coreScanSequence; }
    }
    private int _coreHydrationQueued;
    private DateTimeOffset _snapshotAt = DateTimeOffset.MinValue;
    private bool _dirty = true;
    private bool _hasSnapshot;

    // AGT-3088 board-read pin. Set for the duration of one board request (and
    // its body build) so every nested index read answers from one generation.
    private readonly AsyncLocal<BoardReadPin?> _pin = new();

    // A board read was answered from a snapshot that an invalidation had
    // already made stale. The publish that catches up pushes one debounced
    // bulk-changed signal so that client revalidates.
    private bool _staleServed;
    // A board read was answered from the persisted board (S5) before the
    // first publication; that publication pushes bulk-changed.
    private bool _restoredServed;
    private long _publishedInvalidationGen;
    private readonly Lock _pushLock = new();
    private ITimer? _pushTimer;
    private Action? _bulkChangedPublisher;

    // Single-flight refresh ownership. Readers never spin. External-only
    // readers return the last good snapshot immediately; cold-start and
    // mutation-freshness readers await the same completion source without
    // consuming CPU.
    private TaskCompletionSource<bool>? _refreshCompletion;

    // Invalidation generation counter. Incremented on every Invalidate so the
    // refresher can detect "did a mutation land while my disk walk was in
    // flight?" — captured before ScanAllJobsRaw, compared after. When the
    // counter has advanced, the just-read snapshot is racy relative to that
    // mutation: we install the snapshot (it's still better than nothing) but
    // leave _dirty=true so the very next read forces another refresh that
    // observes the post-mutation state. Without this guard, a torn read can
    // overwrite a true invalidation with stale data and the cache happily
    // serves the stale snapshot until the next external watcher event or the
    // periodic reconciliation, producing the "optimistic reorder reverts to the old
    // order after the next poll" symptom.
    private long _invalidationGen;
    // Mutation invalidations carry the stronger read-after-write contract.
    // A reader may return stale data for external watcher churn, but never
    // while the published snapshot predates an API mutation.
    private long _requiredMutationGen;
    private long _publishedMutationGen;
    // A direct one-card publication cannot satisfy an earlier mutation
    // invalidation that requires a workspace reconciliation.
    private long _requiredMutationScanGen;
    // The published generation (TaskIndexPublication.Generation) is the
    // monotonic id of the current snapshot. It is incremented once per
    // successful publication (a mutation, a watcher event, or reconciliation).
    // Downstream projections that re-derive expensive per-request state
    // from the same on-disk facts (token snapshots, task-list Git signatures)
    // memoize against it so a warm poll where nothing changed pays O(1)
    // instead of re-walking the workspace.

    // Cheap diagnostics so a perf regression here is visible in /healthz or
    // a future debug endpoint without spinning up a profiler.
    public long Hits;
    public long Misses;
    public long StaleHits;
    public long ExternalInvalidations;
    public long MutationInvalidations;
    internal TaskIndexWork? Work { get; }
    internal long FullRawScans;
    internal long FolderReloads;
    internal long FolderStampProbes;
    private long _blockingRefreshWaits;
    private string? _firstBlockingRefreshWaitStack;

    /// <summary>Sync callers that waited for an in-flight publication.</summary>
    internal long BlockingRefreshWaits => Interlocked.Read(ref _blockingRefreshWaits);
    internal string? FirstBlockingRefreshWaitStack => Volatile.Read(ref _firstBlockingRefreshWaitStack);

    public TaskIndexCache(
        TaskScannerService scanner,
        ILogger<TaskIndexCache> logger,
        IConfiguration config,
        TimeProvider? timeProvider = null)
        : this(scanner, logger, config, scanner.ScanAllJobsRaw, timeProvider: timeProvider,
            incremental: true)
    {
    }

    internal TaskIndexCache(
        TaskScannerService scanner,
        ILogger<TaskIndexCache> logger,
        IConfiguration config,
        Func<List<TaskInfo>> scanAllJobsRaw,
        Action? beforeRefreshGenerationCapture = null,
        TimeProvider? timeProvider = null,
        bool incremental = false)
    {
        _scanner = scanner;
        _time = timeProvider ?? TimeProvider.System;
        _scanAllJobsRaw = scanAllJobsRaw;
        _incremental = incremental;
        _beforeRefreshGenerationCapture = beforeRefreshGenerationCapture;
        _logger = logger;
        if (config.GetValue<bool>("TaskIndexCache:ReaderDiagnostics")) Work = new();
        var ttlSec = int.TryParse(config["TaskIndexCache:SafetyTtlSeconds"], out var v) ? v : 30;
        _safetyTtl = incremental ? TimeSpan.MaxValue : TimeSpan.FromSeconds(Math.Max(1, ttlSec));
        var reconcileSec = int.TryParse(config["TaskIndexCache:ReconciliationSeconds"], out var r) ? r : 900;
        _reconciliationInterval = TimeSpan.FromSeconds(Math.Max(1, reconcileSec));
        _refreshCoalesceWindow = int.TryParse(config["TaskIndexCache:RefreshCoalesceMilliseconds"], out var coalesceMs)
            ? TimeSpan.FromMilliseconds(Math.Max(0, coalesceMs))
            : RefreshCoalesceWindow;
    }

    /// <summary>The refresh in flight, if any (tests wait on it).</summary>
    internal Task? RefreshInFlight
    {
        get { lock (_lock) return _refreshCompletion?.Task; }
    }

    internal TaskIndexCacheStats GetStats() => new(
        Interlocked.Read(ref Hits),
        Interlocked.Read(ref Misses),
        Interlocked.Read(ref StaleHits),
        Interlocked.Read(ref ExternalInvalidations),
        Interlocked.Read(ref MutationInvalidations));

    /// <summary>
    /// Returns the cached snapshot of board jobs (every lane except the
    /// terminal 7-archive). A dirty cache refreshes its indexed folders first.
    /// The archive partition of the same publication
    /// is available via <see cref="GetArchiveSnapshot"/>.
    /// </summary>
    public ImmutableList<TaskInfo> GetSnapshot() => Current().Live;

    /// <summary>
    /// Version stamp of the currently published snapshot. It advances on every
    /// snapshot publish (mutation, watcher event, or reconciliation) and is
    /// stable between publishes, so a caller that already forced freshness via
    /// <see cref="GetSnapshot"/> can memoize derived projections against this
    /// value without re-reading the workspace. This getter never triggers a
    /// refresh; read it after a snapshot accessor when a current value matters.
    /// Inside a pinned board read it is the pinned generation.
    /// </summary>
    public long Generation
    {
        get
        {
            if (Pinned is { } pinned) return pinned.Generation;
            lock (_lock) return _publication.Generation;
        }
    }

    /// <summary>
    /// Returns the cached snapshot of terminal 7-archive jobs, slim-hydrated.
    /// Populated by the same single disk walk that feeds <see cref="GetSnapshot"/>
    /// (partitioned in <see cref="EnsureFresh"/>), so the dedicated paged
    /// archive endpoint (ASS-1727) pays no extra scan: it reads this field in
    /// O(1) when the cache is warm.
    /// </summary>
    public ImmutableList<TaskInfo> GetArchiveSnapshot() => Current().Archive;

    /// <summary>
    /// Atomically captures the live and archive partitions from one published
    /// cache generation. Archive-inclusive readers must use this method rather
    /// than calling <see cref="GetSnapshot"/> and <see cref="GetArchiveSnapshot"/>
    /// separately: a refresh between those calls could otherwise duplicate or
    /// omit a task that changed between a live lane and archive.
    /// </summary>
    public (ImmutableList<TaskInfo> Live, ImmutableList<TaskInfo> Archive) GetSnapshotPartitions()
    {
        var publication = Current();
        return (publication.Live, publication.Archive);
    }

    internal TaskIndexPublication GetSnapshotPublication() => Current();

    /// <summary>Background indexers wait for an in-flight folder refresh so
    /// a task event cannot rejoin Git facts against the previous generation.</summary>
    internal (ImmutableList<TaskInfo> Live, ImmutableList<TaskInfo> Archive) GetCleanSnapshotPartitions()
    {
        EnsureFresh(requireClean: true);
        lock (_lock) return (_publication.Live, _publication.Archive);
    }


    /// <summary>
    /// Returns a projection derived from one published generation, built at
    /// most once per (<paramref name="name"/>, <paramref name="version"/>,
    /// generation) and shared by every caller. Use it for read-model state that
    /// many callers would otherwise rebuild from the same snapshot, such as the
    /// runner queue order that all project runners display.
    /// </summary>
    public T GetDerived<T>(string name, long version, Func<TaskIndexPublication, T> build)
        where T : class
        => Current().GetOrAddDerived(name, version, build);

    /// <summary>Derives from the resident generation without entering the global refresh gate.</summary>
    public T GetDerivedPublished<T>(string name, long version, Func<TaskIndexPublication, T> build)
        where T : class
    {
        TaskIndexPublication publication;
        lock (_lock) publication = Pinned ?? _publication;
        return publication.GetOrAddDerived(name, version, build);
    }

    /// <summary>
    /// The board-read entry point (AGT-3088). Returns an already published
    /// generation without running a disk walk on the caller's thread. A dirty
    /// or expired cache starts one background refresh and the caller gets the
    /// last snapshot. Only a cold start waits, asynchronously; a caller that
    /// can answer from the persisted board (S5) uses
    /// <see cref="TryAcquireBoardRead"/> first and does not wait at all.
    /// Callers pin the result with <see cref="Pin"/>.
    /// </summary>
    public async ValueTask<TaskIndexPublication> AcquireBoardReadAsync(
        string? clientId, CancellationToken cancellationToken)
    {
        using var lookupTrace = TaskSwitchTrace.Span("index.lookup");
        while (true)
        {
            Task refresh;
            lock (_lock)
            {
                if (TryAcquireBoardReadLocked() is { } publication) return publication;
                refresh = _refreshCompletion!.Task;
            }

            using (TaskSwitchTrace.Span("index.wait"))
                await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The non-waiting form of <see cref="AcquireBoardReadAsync"/>: the
    /// published generation, or null on a cold start, after starting the first
    /// publication in the background. Neither path scans on the caller.
    /// </summary>
    public TaskIndexPublication? TryAcquireBoardRead()
    {
        lock (_lock) return TryAcquireBoardReadLocked();
    }

    private TaskIndexPublication? TryAcquireBoardReadLocked()
    {
        if (!_hasSnapshot)
        {
            StartBackgroundRefreshLocked();
            return null;
        }
        Interlocked.Increment(ref Hits);
        if (_dirty || _time.GetUtcNow() - _snapshotAt >= _safetyTtl)
        {
            Interlocked.Increment(ref StaleHits);
            // Only an invalidation makes the push worthwhile: a
            // TTL rescan normally finds nothing new.
            if (_dirty) _staleServed = true;
            StartBackgroundRefreshLocked();
        }
        return _publication;
    }

    /// <summary>
    /// The published generation, or null before the first publication. Never
    /// refreshes and never starts a scan, so a background reader (the board
    /// summary persister) cannot keep an idle index rescanning.
    /// </summary>
    public TaskIndexPublication? TryGetPublished()
    {
        lock (_lock) return _hasSnapshot ? _publication : null;
    }

    /// <summary>
    /// Waits for the mutation requirements present at entry to be published.
    /// Unlike a board read, this observes the write's generation. Later
    /// mutations do not move the target while the caller is waiting.
    /// </summary>
    internal async Task<TaskIndexPublication> WaitForCurrentMutationPublicationAsync(
        CancellationToken cancellationToken)
    {
        long targetMutationGen;
        long targetMutationScanGen;
        lock (_lock)
        {
            targetMutationGen = _requiredMutationGen;
            targetMutationScanGen = _requiredMutationScanGen;
        }

        while (true)
        {
            Task refresh;
            lock (_lock)
            {
                if (_hasSnapshot
                    && _publishedMutationGen >= targetMutationGen
                    && _publishedInvalidationGen >= targetMutationScanGen)
                    return _publication;
                StartBackgroundRefreshLocked();
                refresh = _refreshCompletion!.Task;
            }
            await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lets startup workers wait for the first publication without occupying a
    /// thread-pool worker. A failed scan is retried by the dedicated refresh
    /// worker; recovery passes must not mistake an empty index for an empty board.
    /// </summary>
    public async Task WaitForFirstPublicationAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task refresh;
            lock (_lock)
            {
                if (_hasSnapshot) return;
                StartBackgroundRefreshLocked();
                refresh = _refreshCompletion!.Task;
            }

            try
            {
                await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "task-index-first-publication-retrying");
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A board read was answered from the persisted board before the first
    /// publication. That publication then pushes one debounced bulk-changed
    /// signal so the client revalidates; if it has already happened, the push
    /// is scheduled now.
    /// </summary>
    public void NoteRestoredBoardServed()
    {
        lock (_lock)
        {
            if (!_hasSnapshot)
            {
                _restoredServed = true;
                return;
            }
        }
        SchedulePush();
    }

    /// <summary>
    /// Pins <paramref name="publication"/> for the current async flow until the
    /// returned scope is disposed: every index read below answers from it
    /// without refreshing. Call it from the request method itself, not from an
    /// async helper, because an async-local value set inside an awaited method
    /// does not flow back to its caller. Work that outlives the scope (a
    /// fire-and-forget task started inside it) falls back to the normal
    /// semantics once the scope is disposed.
    /// </summary>
    public IDisposable Pin(TaskIndexPublication publication)
    {
        var pin = new BoardReadPin(this, publication, _pin.Value);
        _pin.Value = pin;
        return pin;
    }

    internal void Unpin(BoardReadPin pin, BoardReadPin? previous)
    {
        if (ReferenceEquals(_pin.Value, pin)) _pin.Value = previous;
    }

    /// <summary>
    /// Registers the push sent after a background publish that followed an
    /// invalidation. Debounced by
    /// <see cref="BulkChangedDebounce"/>.
    /// </summary>
    public void AttachBulkChangedPublisher(Action publish) => _bulkChangedPublisher = publish;

    private TaskIndexPublication? Pinned => _pin.Value is { Active: true } pin ? pin.Publication : null;

    private TaskIndexPublication Current()
    {
        if (Pinned is { } pinned) return pinned;
        EnsureFresh();
        lock (_lock) return _publication;
    }

    /// <summary>Cache-only core lookup. This never invokes EnsureFresh.</summary>
    public TaskCoreLookup GetCore(string identity, string watchPath)
    {
        lock (_lock)
        {
            var key = CoreKey(watchPath, identity);
            if (_core.TryGetValue(key, out var record))
            {
                var expired = _time.GetUtcNow() - _snapshotAt >= _safetyTtl;
                var stale = _staleCoreFolders.Contains(record.FolderPath) || expired;
                if (expired) QueueCoreHydration();
                return new TaskCoreLookup(record, stale);
            }
            if (_removedCoreKeys.Contains(key)) return new TaskCoreLookup(null, false);
            if (!_hasSnapshot || _pendingCorePublications.ContainsKey(key))
            {
                QueueCoreHydration();
                return new TaskCoreLookup(null, true);
            }
            if (_dirty || _time.GetUtcNow() - _snapshotAt >= _safetyTtl)
                QueueCoreHydration();
            return new TaskCoreLookup(null, false);
        }
    }

    /// <summary>
    /// A detail read takes one resident card and its reference graph without
    /// entering the workspace freshness gate. Durable writers publish the card
    /// before acknowledging the mutation; watcher drift is repaired in the
    /// background. Only the affected card receives a stale marker.
    /// </summary>
    public (TaskInfo? Info, TaskReferenceIndex References, bool Stale, bool Warming) GetDetailFacts(
        string identity, string? watchPath)
    {
        lock (_lock)
        {
            TaskInfo? info = null;
            if (!string.IsNullOrWhiteSpace(watchPath)
                && _core.TryGetValue(CoreKey(watchPath, identity), out var record))
                _coreFactsByFolder.TryGetValue(record.FolderPath, out info);
            if (info is null && _coreFactsByIdentity.TryGetValue(identity, out var matches))
                info = matches.FirstOrDefault(task => string.IsNullOrWhiteSpace(watchPath)
                    || WatchPathComparison.PathsEqual(task.WatchPath, watchPath));

            var expired = _time.GetUtcNow() - _snapshotAt >= _safetyTtl;
            if (expired || _dirty || (!_hasSnapshot && info is null)) QueueCoreHydration();
            var stale = info is not null && (expired || _staleCoreFolders.Contains(info.FolderPath));
            var removed = string.IsNullOrWhiteSpace(watchPath)
                ? _removedCoreKeys.Any(key => key.EndsWith("::" + identity,
                    StringComparison.OrdinalIgnoreCase))
                : _removedCoreKeys.Contains(CoreKey(watchPath, identity));
            var pending = string.IsNullOrWhiteSpace(watchPath)
                ? _pendingCorePublications.Keys.Any(key => key.EndsWith("::" + identity,
                    StringComparison.OrdinalIgnoreCase))
                : _pendingCorePublications.ContainsKey(CoreKey(watchPath, identity));
            return (info, _coreReferences, stale,
                info is null && !removed && (!_hasSnapshot || pending));
        }
    }

    /// <summary>Resident cards for permission-safe dependency projections.</summary>
    public IReadOnlyList<TaskInfo> GetResidentTasks()
    {
        lock (_lock) return _coreFactsByFolder.Values
            .Where(task => task.State != TaskStates.Archive).ToArray();
    }

    public TaskReferenceIndex GetCoreReferenceIndex()
    {
        lock (_lock) return _coreReferences;
    }

    public long CoreDependencyGeneration
    {
        get { lock (_lock) return _coreDependencyGeneration; }
    }

    public IReadOnlyList<TaskInfo> GetAllResidentTasks()
    {
        lock (_lock) return _coreFactsByFolder.Values.ToArray();
    }

    /// <summary>Resolve one watcher folder without scanning cards or refreshing the workspace.</summary>
    internal TaskInfo? GetResidentTaskByFolder(string folder)
    {
        lock (_lock) return _coreFactsByFolder.GetValueOrDefault(folder);
    }

    /// <summary>
    /// AGT-5691: whether a read of every card answers now with every completed
    /// write. False while a refresh for a write is due. A change from outside
    /// the API only starts its refresh, as for any reader during a refresh.
    /// </summary>
    internal bool AnswersWithoutWaiting()
    {
        lock (_lock)
        {
            if (Pinned is not null) return true;
            if (!_hasSnapshot || _publishedMutationGen < _requiredMutationGen
                || _publishedInvalidationGen < _requiredMutationScanGen) return false;
            if (_dirty || _time.GetUtcNow() - _snapshotAt >= _safetyTtl) StartBackgroundRefreshLocked();
            return true;
        }
    }

    /// <summary>
    /// AGT-5691: the one resident card an identity names, so a caller can read
    /// that card's own files instead of waiting for a refresh of every card.
    /// <paramref name="current"/> is true when the published generation already
    /// answers with every completed write. Null when the identity is unknown or
    /// names several cards; only the published generation can answer those.
    /// </summary>
    internal TaskInfo? LocateCard(string identity, string? watchPath, out bool current)
    {
        lock (_lock)
        {
            current = Pinned is not null || _hasSnapshot && !_dirty
                && _publishedMutationGen >= _requiredMutationGen
                && _publishedInvalidationGen >= _requiredMutationScanGen
                && _time.GetUtcNow() - _snapshotAt < _safetyTtl;
            if (string.IsNullOrWhiteSpace(identity)
                || !_coreFactsByIdentity.TryGetValue(identity, out var matches)) return null;
            TaskInfo? found = null;
            foreach (var match in matches)
            {
                if (!string.IsNullOrWhiteSpace(watchPath)
                    && !WatchPathComparison.PathsEqual(match.WatchPath, watchPath)) continue;
                if (found is not null) return null;
                found = match;
            }
            // The caller does not need the refresh, but the board does.
            if (found is not null && !current) StartBackgroundRefreshLocked();
            return found;
        }
    }

    /// <summary>All resident cards named by an id or key, without waiting for a workspace scan.</summary>
    public IReadOnlyList<TaskInfo> GetMatchingCoreFacts(string identity, string? watchPath = null)
    {
        lock (_lock)
        {
            if (_dirty || _time.GetUtcNow() - _snapshotAt >= _safetyTtl)
                QueueCoreHydration();
            if (!_coreFactsByIdentity.TryGetValue(identity, out var matches))
            {
                if (!_hasSnapshot) QueueCoreHydration();
                return [];
            }
            return string.IsNullOrWhiteSpace(watchPath)
                ? matches
                : matches.Where(task => WatchPathComparison.PathsEqual(task.WatchPath, watchPath)).ToArray();
        }
    }

    /// <summary>Version of one card's durable publication, independent of board scans.</summary>
    public long GetCoreRevision(string watchPath, string identity)
    {
        lock (_lock) return _coreRevisionByKey.GetValueOrDefault(CoreKey(watchPath, identity));
    }

    /// <summary>Waits only for publication of this card, for at most 25 ms.</summary>
    public async ValueTask<(TaskInfo? Info, TaskReferenceIndex References, bool Stale, bool Warming)>
        GetDetailFactsAsync(string identity, string? watchPath, CancellationToken cancellationToken)
    {
        Task? pending;
        lock (_lock)
        {
            pending = string.IsNullOrWhiteSpace(watchPath)
                ? _pendingCorePublications
                    .Where(pair => pair.Key.EndsWith("::" + identity, StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Value.Completion.Task).FirstOrDefault()
                : _pendingCorePublications.TryGetValue(CoreKey(watchPath, identity), out var publication)
                    ? publication.Completion.Task : null;
        }
        var timedOut = false;
        if (pending is not null)
        {
            try
            {
                using (TaskSwitchTrace.Span("index.wait"))
                    await pending.WaitAsync(TimeSpan.FromMilliseconds(25), _time, cancellationToken)
                        .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                timedOut = true;
            }
        }
        var facts = GetDetailFacts(identity, watchPath);
        if (!timedOut && facts.Info is { } current)
        {
            var stamp = TaskCoreSourceStamp.Read(Path.Combine(current.FolderPath, "task.json"));
            TaskCoreSourceStamp published;
            bool folderStale;
            lock (_lock)
            {
                published = _coreTaskStamps.GetValueOrDefault(current.FolderPath);
                folderStale = _staleCoreFolders.Contains(current.FolderPath);
            }
            if (folderStale || stamp != published || stamp.Bytes < 0)
            {
                Task repair;
                var repaired = false;
                var repairKeys = BeginCorePublication(current);
                void StartRepair() => repair = Task.Run(() =>
                {
                    try
                    {
                        _scanner.PublishCoreFromFolder(current.FolderPath, current.WatchPath,
                            current.ProjectName, current.State, onBoard: false);
                        repaired = true;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "task-core-read-repair-failed folder={Folder}", current.FolderPath);
                    }
                    finally { EndCorePublication(repairKeys); }
                });
                repair = Task.CompletedTask;
                if (ExecutionContext.IsFlowSuppressed()) StartRepair();
                else
                {
                    using (ExecutionContext.SuppressFlow()) StartRepair();
                }
                try
                {
                    using (TaskSwitchTrace.Span("index.wait"))
                        await repair.WaitAsync(TimeSpan.FromMilliseconds(25), _time, cancellationToken)
                            .ConfigureAwait(false);
                    facts = GetDetailFacts(identity, watchPath);
                    if (!repaired) timedOut = true;
                }
                catch (TimeoutException) { timedOut = true; }
            }
        }
        return (facts.Info, facts.References, facts.Stale || timedOut,
            facts.Warming || (timedOut && facts.Info is null));
    }

    private sealed class PendingCorePublication
    {
        public int Count;
        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private string[] BeginCorePublication(TaskInfo info)
    {
        var keys = new[] { info.Id, info.TaskKey, info.Key }
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => CoreKey(info.WatchPath, key!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        lock (_lock)
        {
            foreach (var key in keys)
            {
                if (!_pendingCorePublications.TryGetValue(key, out var publication))
                    _pendingCorePublications[key] = publication = new PendingCorePublication();
                publication.Count++;
            }
        }
        return keys;
    }

    private void EndCorePublication(string[] keys)
    {
        lock (_lock)
        {
            foreach (var key in keys)
            {
                var publication = _pendingCorePublications[key];
                if (--publication.Count != 0) continue;
                _pendingCorePublications.Remove(key);
                publication.Completion.TrySetResult(true);
            }
        }
    }

    private void QueueCoreHydration()
    {
        if (Interlocked.Exchange(ref _coreHydrationQueued, 1) != 0) return;
        // A queued refresh is background ownership. Do not inherit a core
        // request's Git or scan trace through Task.Run's execution context.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() =>
            {
                try { GetSnapshot(); }
                catch (Exception ex) { _logger.LogWarning(ex, "task-core-hydration-failed"); }
                finally { Interlocked.Exchange(ref _coreHydrationQueued, 0); }
            });
        }
    }

    private static string CoreKey(string watchPath, string identity) =>
        $"{watchPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)}::{identity}";

    private static TaskCoreSourceStamp SourceStamp(TaskInfo info) =>
        info.TaskJsonLength >= 0
            ? new TaskCoreSourceStamp(info.TaskJsonLength, info.TaskJsonWriteTicks)
            : TaskCoreSourceStamp.Read(Path.Combine(info.FolderPath, "task.json"));

    /// <summary>Publish one durable write without a workspace walk.</summary>
    public void PublishCore(TaskInfo info, string? sourceFolder = null)
    {
        var pendingKeys = BeginCorePublication(info);
        try
        {
            lock (_corePublicationLock)
            {
                Dictionary<string, TaskInfo> facts;
                Dictionary<string, TaskCoreRecord> records;
                lock (_lock)
                {
                    facts = new Dictionary<string, TaskInfo>(_coreFactsByFolder, _coreFactsByFolder.Comparer);
                    records = new Dictionary<string, TaskCoreRecord>(_coreByFolder, _coreByFolder.Comparer);
                }
                records.TryGetValue(info.FolderPath, out var previous);
                // A move or project transfer may change the folder before publication.
                var removedFolders = new List<string>();
                foreach (var old in facts.Where(pair =>
                    (sourceFolder is not null && facts.Comparer.Equals(pair.Key, sourceFolder))
                    || (WatchPathComparison.PathsEqual(pair.Value.WatchPath, info.WatchPath)
                        && (pair.Value.TaskKey == info.TaskKey || pair.Value.Id == info.Id)))
                    .Select(pair => pair.Key).ToArray())
                {
                    if (old != info.FolderPath)
                    {
                        facts.Remove(old);
                        records.Remove(old);
                        removedFolders.Add(old);
                    }
                }
                facts[info.FolderPath] = info;
                var references = TaskReferenceIndex.Build(facts.Values);
                var waitsOn = info.References.DependsOn.Count > 0 ? references.EvaluateWaitsOn(info) : null;
                records[info.FolderPath] = TaskCoreRecord.Create(info, waitsOn, previous, forceSidecars: true);
                PublishCoreFacts(facts, records, references);
                lock (_lock)
                {
                    var key = CoreKey(info.WatchPath, info.Id);
                    _coreRevisionByKey[key] = _coreRevisionByKey.GetValueOrDefault(key) + 1;
                    _coreFolderVersions[info.FolderPath] = ++_coreWriteGeneration;
                    _coreRevisionVersions[key] = _coreWriteGeneration;
                    _coreTaskStamps[info.FolderPath] = SourceStamp(info);
                    foreach (var old in removedFolders)
                    {
                        _coreFolderVersions[old] = ++_coreWriteGeneration;
                        _coreTaskStamps.Remove(old);
                        _apiTaskStamps.Remove(old);
                    }
                    ClearCoreTombstone(CoreKey(info.WatchPath, info.Id));
                    ClearCoreTombstone(CoreKey(info.WatchPath, info.TaskKey));
                    if (!string.IsNullOrWhiteSpace(info.Key))
                        ClearCoreTombstone(CoreKey(info.WatchPath, info.Key));
                    _staleCoreFolders.Remove(info.FolderPath);
                }
            }
        }
        finally { EndCorePublication(pendingKeys); }
    }

    /// <summary>
    /// AGT-5691: puts a card just read from its folder on the published board,
    /// in the place of its earlier version or of its earlier folder after a
    /// move. A reader of the published generation then sees the write before
    /// the index is refreshed. The reference indexes follow, because the lane
    /// and the release of a card decide whether other cards wait. A card the
    /// generation does not show stays with the refresh.
    /// </summary>
    private void ReplaceOnBoard(TaskInfo info, string? sourceFolder = null)
    {
        lock (_lock) ReplaceOnBoardLocked(info, sourceFolder);
    }

    private void ReplaceOnBoardLocked(TaskInfo info, string? sourceFolder)
    {
        if (!_hasSnapshot) return;
        var prior = _publication;
        bool Earlier(TaskInfo task) => PathComparer.Equals(task.FolderPath, info.FolderPath)
            || sourceFolder is not null && PathComparer.Equals(task.FolderPath, sourceFolder);
        var archived = info.State == TaskStates.Archive;
        var (home, away) = archived ? (prior.Archive, prior.Live) : (prior.Live, prior.Archive);
        var place = home.FindIndex(Earlier);
        if (place < 0 && away.FindIndex(Earlier) < 0) return;
        if (place >= 0) home = home.SetItem(place, info);
        else home = home.Add(info);
        home = home.RemoveAll(task => !ReferenceEquals(task, info) && Earlier(task));
        away = away.RemoveAll(Earlier);
        var (live, archive) = archived ? (away, home) : (home, away);
        var all = live.Concat(archive).ToArray();
        _publication = new TaskIndexPublication(live, archive,
            TaskReferenceIndex.Build(all),
            TaskReferenceIndex.Build(all.Where(task => !task.Fixture)),
            prior.Generation + 1);
    }

    /// <summary>
    /// A routing edit changes one card but neither its identity nor its
    /// reference edges. Replace that card in the published board generation
    /// after publishing the core fact, without a workspace disk walk.
    /// </summary>
    public void PublishRoutingFromFolder(string folder, Func<TaskInfo?> read)
    {
        var published = false;
        try
        {
            while (true)
            {
                (long Version, TaskInfo? Fact) observed;
                lock (_lock) observed = (_coreFolderVersions.GetValueOrDefault(folder),
                    _coreFactsByFolder.GetValueOrDefault(folder));
                var info = read();
                lock (_corePublicationLock)
                {
                    // A publication or watcher marker can move while the card is
                    // being read. Check the fact too, since a refresh prunes
                    // version markers. Retry outside the lock so a read can repair
                    // legacy metadata without taking a folder lock inside it.
                    lock (_lock)
                    {
                        if (_coreFolderVersions.GetValueOrDefault(folder) != observed.Version
                            || !ReferenceEquals(_coreFactsByFolder.GetValueOrDefault(folder), observed.Fact))
                            continue;
                    }
                    if (info is null) return;
                    PublishRoutingMutation(info);
                    published = true;
                    return;
                }
            }
        }
        finally
        {
            // Every routing write ends in a publication or an invalidation.
            if (!published)
                Invalidate(InvalidationSource.Mutation, changedPath: Path.Combine(folder, "task.json"));
        }
    }

    /// <summary>
    /// AGT-5691: routing edits of several cards of one write, such as the new
    /// positions in a lane, in one publication. Each publication copies the
    /// maps of the whole workspace, so one per card made a write to a long
    /// lane slow. A card that changed while it was read is published alone.
    /// </summary>
    public void PublishRoutingFromFolders(IReadOnlyList<(string Folder, Func<TaskInfo?> Read)> cards)
    {
        var open = cards.ToList();
        try
        {
            var reads = new List<(string Folder, long Version, TaskInfo? Fact, TaskInfo? Info)>(cards.Count);
            foreach (var (folder, read) in cards)
            {
                (long Version, TaskInfo? Fact) observed;
                lock (_lock) observed = (_coreFolderVersions.GetValueOrDefault(folder),
                    _coreFactsByFolder.GetValueOrDefault(folder));
                reads.Add((folder, observed.Version, observed.Fact, read()));
            }
            lock (_corePublicationLock)
            {
                List<TaskInfo> settled;
                lock (_lock)
                    settled = reads.Where(item => item.Info is not null
                            && _coreFolderVersions.GetValueOrDefault(item.Folder) == item.Version
                            && ReferenceEquals(_coreFactsByFolder.GetValueOrDefault(item.Folder), item.Fact))
                        .Select(item => item.Info!).ToList();
                PublishRoutingMutations(settled);
                var published = settled.Select(info => info.FolderPath).ToHashSet(PathComparer);
                open.RemoveAll(card => published.Contains(card.Folder));
            }
            while (open.Count > 0)
            {
                var (folder, read) = open[^1];
                open.RemoveAt(open.Count - 1); // It ends in a publication or an invalidation of its own.
                PublishRoutingFromFolder(folder, read);
            }
        }
        finally
        {
            foreach (var (folder, _) in open)
                Invalidate(InvalidationSource.Mutation, changedPath: Path.Combine(folder, "task.json"));
        }
    }

    public void PublishRoutingMutation(TaskInfo info) => PublishRoutingMutations([info]);

    private void PublishRoutingMutations(IReadOnlyList<TaskInfo> infos)
    {
        if (infos.Count == 0) return;
        lock (_corePublicationLock)
        {
            foreach (var unknown in PublishRoutingCore(infos)) PublishCore(unknown);
            lock (_lock)
            {
                if (!_hasSnapshot) return;
                var prior = _publication;
                var open = infos.ToDictionary(info => info.FolderPath, PathComparer);
                var live = Replace(prior.Live, open, archived: false);
                var archive = Replace(prior.Archive, open, archived: true);
                if (open.Count > 0)
                {
                    // A concurrent move or an incomplete startup publication
                    // needs the ordinary reconciliation path.
                    Invalidate(InvalidationSource.Mutation);
                    if (open.Count == infos.Count) return;
                }
                _publication = new TaskIndexPublication(live, archive,
                    prior.References, prior.AutomationReferences,
                    prior.Generation + 1);
                var mutationGeneration = ++_requiredMutationGen;
                // An invalidation above still owes its refresh.
                if (open.Count == 0) _publishedMutationGen = mutationGeneration;
                foreach (var info in infos)
                {
                    if (open.ContainsKey(info.FolderPath)) continue;
                    _apiTaskStamps[info.FolderPath] = SourceStamp(info);
                    if (_incremental)
                        _pendingFolderPaths.Add(Path.Combine(info.FolderPath, "task.json"));
                }
                // A scan already in flight may contain the old card. Its
                // generation check keeps it dirty for one reconciliation pass.
                if (_refreshCompletion is not null) ++_invalidationGen;
            }
        }
    }

    /// <summary>Puts each edited card in its place and takes it from <paramref name="open"/>.</summary>
    private static ImmutableList<TaskInfo> Replace(ImmutableList<TaskInfo> tasks,
        Dictionary<string, TaskInfo> open, bool archived)
    {
        if (!open.Values.Any(info => info.State == TaskStates.Archive == archived)) return tasks;
        var updated = tasks;
        var index = 0;
        foreach (var task in tasks)
        {
            if (open.TryGetValue(task.FolderPath, out var info) && info.State == TaskStates.Archive == archived)
            {
                updated = updated.SetItem(index, info);
                open.Remove(task.FolderPath);
            }
            index++;
        }
        return updated;
    }

    /// <summary>Replaces the core facts of the cards; returns the cards that have none yet.</summary>
    private List<TaskInfo> PublishRoutingCore(IReadOnlyList<TaskInfo> infos)
    {
        var pendingKeys = infos.SelectMany(BeginCorePublication).ToArray();
        try
        {
            lock (_lock)
            {
                var unknown = infos.Where(info => !_coreFactsByFolder.ContainsKey(info.FolderPath)).ToList();
                if (unknown.Count == infos.Count) return unknown;
                var facts = new Dictionary<string, TaskInfo>(_coreFactsByFolder, _coreFactsByFolder.Comparer);
                var records = new Dictionary<string, TaskCoreRecord>(_coreByFolder, _coreByFolder.Comparer);
                var identities = new Dictionary<string, TaskInfo[]>(_coreFactsByIdentity,
                    StringComparer.OrdinalIgnoreCase);
                var aliases = new Dictionary<string, TaskCoreRecord>(_core, StringComparer.OrdinalIgnoreCase);
                foreach (var info in infos)
                {
                    if (!_coreFactsByFolder.ContainsKey(info.FolderPath)) continue;
                    var record = TaskCoreRecord.Create(info,
                        info.References.DependsOn.Count > 0 ? _coreReferences.EvaluateWaitsOn(info) : null,
                        _coreByFolder.GetValueOrDefault(info.FolderPath));
                    facts[info.FolderPath] = info;
                    records[info.FolderPath] = record;
                    foreach (var identity in new[] { info.Id, info.TaskKey, info.Key,
                                 TaskCoreRecord.Limit(info.Id, 128) }
                                 .Where(value => !string.IsNullOrWhiteSpace(value))
                                 .Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (identities.TryGetValue(identity!, out var matches))
                        {
                            var position = Array.FindIndex(matches, task =>
                                facts.Comparer.Equals(task.FolderPath, info.FolderPath));
                            if (position >= 0)
                            {
                                var copy = (TaskInfo[])matches.Clone();
                                copy[position] = info;
                                identities[identity!] = copy;
                            }
                        }
                        var key = CoreKey(info.WatchPath, identity!);
                        if (aliases.TryGetValue(key, out var old)
                            && facts.Comparer.Equals(old.FolderPath, info.FolderPath))
                            aliases[key] = record;
                    }
                    var revisionKey = CoreKey(info.WatchPath, info.Id);
                    _coreRevisionByKey[revisionKey] = _coreRevisionByKey.GetValueOrDefault(revisionKey) + 1;
                    _coreFolderVersions[info.FolderPath] = ++_coreWriteGeneration;
                    _coreRevisionVersions[revisionKey] = _coreWriteGeneration;
                    _coreTaskStamps[info.FolderPath] = SourceStamp(info);
                    _staleCoreFolders.Remove(info.FolderPath);
                }
                _coreFactsByFolder = facts;
                _coreFactsByIdentity = identities;
                _coreByFolder = records;
                _core = aliases;
                return unknown;
            }
        }
        finally { EndCorePublication(pendingKeys); }
    }

    /// <summary>Add one newly created card to the published generation without a disk walk.</summary>
    public void PublishCreatedMutation(TaskInfo info)
    {
        lock (_corePublicationLock)
        {
            PublishCore(info);
            lock (_lock)
            {
                if (!_hasSnapshot) return;
                var prior = _publication;
                var liveIndex = prior.Live.FindIndex(task => task.FolderPath == info.FolderPath);
                var archiveIndex = prior.Archive.FindIndex(task => task.FolderPath == info.FolderPath);
                var live = info.State == TaskStates.Archive ? prior.Live
                    : liveIndex >= 0 ? prior.Live.SetItem(liveIndex, info) : prior.Live.Add(info);
                var archive = info.State == TaskStates.Archive
                    ? archiveIndex >= 0 ? prior.Archive.SetItem(archiveIndex, info) : prior.Archive.Add(info)
                    : prior.Archive;
                var all = live.Concat(archive).ToArray();
                _publication = new TaskIndexPublication(live, archive,
                    TaskReferenceIndex.Build(all),
                    TaskReferenceIndex.Build(all.Where(task => !task.Fixture)),
                    prior.Generation + 1);
                var mutationGeneration = ++_requiredMutationGen;
                _publishedMutationGen = mutationGeneration;
                _apiTaskStamps[info.FolderPath] = SourceStamp(info);
                if (_incremental)
                    _pendingFolderPaths.Add(Path.Combine(info.FolderPath, "task.json"));
                if (_refreshCompletion is not null) ++_invalidationGen;
            }
        }
    }

    /// <summary>
    /// AGT-5318: publish one lane move of a card that keeps its folder (the
    /// flat layout) into the published generation without a workspace walk.
    /// A move used to invalidate the whole index, so the next card lookup of
    /// the same request waited for a scan of every card. Returns false when
    /// the card is not in the published generation; the caller then
    /// invalidates as before.
    /// </summary>
    public bool PublishMovedMutation(TaskInfo info)
    {
        lock (_corePublicationLock)
        {
            lock (_lock)
            {
                if (!_hasSnapshot) return false;
                var prior = _publication;
                var liveIndex = prior.Live.FindIndex(task => PathComparer.Equals(task.FolderPath, info.FolderPath));
                var archiveIndex = prior.Archive.FindIndex(task => PathComparer.Equals(task.FolderPath, info.FolderPath));
                if (liveIndex < 0 && archiveIndex < 0) return false;
            }
            PublishCore(info);
            lock (_lock)
            {
                ReplaceOnBoardLocked(info, sourceFolder: null);
                var mutationGeneration = ++_requiredMutationGen;
                _publishedMutationGen = mutationGeneration;
                _apiTaskStamps[info.FolderPath] = SourceStamp(info);
                if (_incremental)
                    _pendingFolderPaths.Add(Path.Combine(info.FolderPath, "task.json"));
                // A scan already in flight may contain the old lane. Its
                // generation check keeps it dirty for one reconciliation pass.
                if (_refreshCompletion is not null) ++_invalidationGen;
            }
            return true;
        }
    }

    internal readonly record struct FolderRead(TaskInfo? Info, Action? Repair = null);

    // Order the read with publication. A legacy repair takes the folder lock,
    // so run it outside this lock and discard the facts read before it.
    private void PublishFolderRead(Func<FolderRead> read, Action<TaskInfo?> publish)
    {
        Action repair;
        lock (_corePublicationLock)
        {
            var result = read();
            if (result.Repair is null)
            {
                publish(result.Info);
                return;
            }
            repair = result.Repair;
        }

        repair();
        lock (_corePublicationLock) publish(read().Info);
    }

    /// <summary>
    /// Publish a current folder read, including watcher reads. A write to many
    /// cards and the watcher pass <paramref name="onBoard"/> false: a refresh is
    /// due for them, and it shows such a write at once and never half of it.
    /// </summary>
    internal void PublishCoreFromFolder(string folder, Func<FolderRead> read, bool onBoard = true)
    {
        TaskInfo? previous;
        lock (_lock) _coreFactsByFolder.TryGetValue(folder, out previous);
        var pending = previous is null ? Array.Empty<string>() : BeginCorePublication(previous);
        try
        {
            PublishFolderRead(read, info =>
            {
                if (info is null) RemoveCoreByFolder(folder);
                else
                {
                    PublishCore(info);
                    if (onBoard) ReplaceOnBoard(info);
                }
                // A later incremental refresh must read this folder even when
                // task.json and the directory stamp have not changed.
                lock (_lock)
                {
                    if (_incremental) _pendingFolderPaths.Add(Path.Combine(folder, "task.json"));
                    if (_refreshCompletion is not null) ++_invalidationGen;
                }
            });
        }
        finally { EndCorePublication(pending); }
    }

    public Action BeginCoreMove(TaskInfo source)
    {
        var keys = BeginCorePublication(source);
        return () => EndCorePublication(keys);
    }

    internal void MoveCoreFromFolder(string sourceFolder, string targetFolder, Func<FolderRead> read)
    {
        TaskInfo? source;
        lock (_lock) _coreFactsByFolder.TryGetValue(sourceFolder, out source);
        var pending = source is null ? Array.Empty<string>() : BeginCorePublication(source);
        try
        {
            PublishFolderRead(read, target =>
            {
                // PublishCore replaces the old folder for this task in one
                // facts publication. Removing first exposed a brief 404.
                if (target is not null)
                {
                    PublishCore(target, sourceFolder);
                    ReplaceOnBoard(target, sourceFolder);
                }
                else
                {
                    RemoveCoreByFolder(sourceFolder);
                    RemoveCoreByFolder(targetFolder);
                }
            });
        }
        finally { EndCorePublication(pending); }
    }

    private void PublishCoreFacts(Dictionary<string, TaskInfo> facts,
        Dictionary<string, TaskCoreRecord> records, TaskReferenceIndex references)
    {
        // Every publication of one card rebuilds these maps for the whole
        // workspace, so the loops below avoid per-card LINQ and presize the
        // maps (AGT-3369). The result is the same as the grouped, ordered form.
        var identities = new Dictionary<string, List<TaskInfo>>(facts.Count * 2, StringComparer.OrdinalIgnoreCase);
        foreach (var task in facts.Values)
        {
            var limitedId = TaskCoreRecord.Limit(task.Id, 128);
            AddTaskIdentities(identities, task);
            if (!SameIdentity(limitedId, task.Id) && !SameIdentity(limitedId, task.Key)
                && !SameIdentity(limitedId, task.TaskKey))
                AddIdentity(identities, task, limitedId);
        }
        var byIdentity = new Dictionary<string, TaskInfo[]>(identities.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (identity, matches) in identities)
            byIdentity[identity] = matches.Count == 1
                ? [matches[0]]
                : matches.OrderBy(task => Array.IndexOf(TaskStates.All, task.State))
                    .ThenBy(task => task.FolderPath, StringComparer.Ordinal).ToArray();
        var byFolder = new Dictionary<string, TaskCoreRecord>(facts.Count, records.Comparer);
        var aliases = new Dictionary<string, TaskCoreRecord>(facts.Count * 3, StringComparer.OrdinalIgnoreCase);
        var ordered = new (int StateIndex, string Folder, TaskInfo Task)[facts.Count];
        var position = 0;
        foreach (var (folder, task) in facts)
            ordered[position++] = (Array.IndexOf(TaskStates.All, task.State), folder, task);
        // Later entries win an alias: descending lane index, then descending
        // folder. Folders are unique, so the order is total.
        Array.Sort(ordered, static (left, right) =>
        {
            var byState = right.StateIndex.CompareTo(left.StateIndex);
            return byState != 0 ? byState : string.CompareOrdinal(right.Folder, left.Folder);
        });
        foreach (var (_, folder, task) in ordered)
        {
            if (!records.TryGetValue(folder, out var record)) continue;
            var waitsOn = task.References.DependsOn.Count > 0 ? references.EvaluateWaitsOn(task) : null;
            record = record.WithDependencies(task, waitsOn);
            byFolder[folder] = record;
            AddCoreAliases(aliases, record);
        }
        AddLegacyCoreAliases(aliases, byFolder.Values);
        lock (_lock)
        {
            if (DependencyFactsChanged(_coreFactsByFolder, facts))
                _coreDependencyGeneration++;
            _coreFactsByFolder = facts;
            _coreFactsByIdentity = byIdentity;
            _coreByFolder = byFolder;
            _core = aliases;
            _coreReferences = references;
            _coreWriteGeneration++;
        }
    }

    internal static void AddTaskIdentities(Dictionary<string, List<TaskInfo>> identities, TaskInfo task)
    {
        AddIdentity(identities, task, task.Id);
        if (!SameIdentity(task.Key, task.Id))
            AddIdentity(identities, task, task.Key);
        if (!SameIdentity(task.TaskKey, task.Id) && !SameIdentity(task.TaskKey, task.Key))
            AddIdentity(identities, task, task.TaskKey);
    }

    private static void AddIdentity(Dictionary<string, List<TaskInfo>> identities, TaskInfo task, string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity)) return;
        if (!identities.TryGetValue(identity, out var matches))
            identities[identity] = matches = [];
        matches.Add(task);
    }

    private static bool SameIdentity(string? candidate, string? earlier)
        => !string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(earlier)
           && string.Equals(candidate, earlier, StringComparison.OrdinalIgnoreCase);

    private static bool DependencyFactsChanged(
        Dictionary<string, TaskInfo> previous, Dictionary<string, TaskInfo> current)
    {
        if (previous.Count != current.Count) return true;
        foreach (var (folder, task) in current)
        {
            if (!previous.TryGetValue(folder, out var old)
                || old.Key != task.Key || old.State != task.State || old.Released != task.Released
                || old.Title != task.Title || old.Kind != task.Kind
                || old.Decision?.Status != task.Decision?.Status
                || old.MergeRoundWaivesDependencies != task.MergeRoundWaivesDependencies
                || !old.References.DependsOn.SequenceEqual(task.References.DependsOn))
                return true;
        }
        return false;
    }

    // Caller holds _lock. A tombstone survives scans that started before it.
    private void MarkCoreTombstone(string key)
    {
        _removedCoreKeys.Add(key);
        _removedCoreKeyVersions[key] = _coreWriteGeneration + 1;
    }

    private void ClearCoreTombstone(string key)
    {
        _removedCoreKeys.Remove(key);
        _removedCoreKeyVersions.Remove(key);
    }

    public void RemoveCore(TaskInfo info)
    {
        lock (_corePublicationLock)
        {
            Dictionary<string, TaskInfo> facts;
            Dictionary<string, TaskCoreRecord> records;
            lock (_lock)
            {
                facts = new Dictionary<string, TaskInfo>(_coreFactsByFolder, _coreFactsByFolder.Comparer);
                records = new Dictionary<string, TaskCoreRecord>(_coreByFolder, _coreByFolder.Comparer);
                MarkCoreTombstone(CoreKey(info.WatchPath, info.Id));
                if (!string.IsNullOrWhiteSpace(info.TaskKey))
                    MarkCoreTombstone(CoreKey(info.WatchPath, info.TaskKey));
                if (!string.IsNullOrWhiteSpace(info.Key))
                    MarkCoreTombstone(CoreKey(info.WatchPath, info.Key));
                foreach (var key in _core.Where(pair =>
                    WatchPathComparison.PathsEqual(pair.Value.WatchPath, info.WatchPath)
                    && (pair.Value.TaskKey == info.TaskKey || pair.Value.Id == info.Id))
                    .Select(pair => pair.Key))
                    MarkCoreTombstone(key);
            }
            facts.Remove(info.FolderPath);
            records.Remove(info.FolderPath);
            PublishCoreFacts(facts, records, TaskReferenceIndex.Build(facts.Values));
            lock (_lock)
            {
                _coreFolderVersions[info.FolderPath] = ++_coreWriteGeneration;
                _coreTaskStamps.Remove(info.FolderPath);
                _apiTaskStamps.Remove(info.FolderPath);
                _staleCoreFolders.Remove(info.FolderPath);
            }
        }
    }

    public void RemoveCoreByFolder(string folder)
    {
        TaskCoreRecord? record;
        lock (_lock) _coreByFolder.TryGetValue(folder, out record);
        if (record is not null) RemoveCore(new TaskInfo
        {
            Id = record.Id, TaskKey = record.TaskKey,
            WatchPath = record.WatchPath, FolderPath = record.FolderPath,
        });
    }

    public TaskCoreRecord? GetCoreByFolder(string folder)
    {
        lock (_lock) return _coreByFolder.GetValueOrDefault(folder);
    }

    /// <summary>Whether a watcher event echoes a task.json version already published by an API writer.</summary>
    public bool IsCurrentTaskJson(string path)
    {
        if (!string.Equals(Path.GetFileName(path), "task.json", StringComparison.OrdinalIgnoreCase))
            return false;
        var folder = Path.GetDirectoryName(path);
        if (folder is null) return false;
        var stamp = TaskCoreSourceStamp.Read(path);
        lock (_lock)
            return _apiTaskStamps.TryGetValue(folder, out var published) && published == stamp;
    }

    /// <summary>Debounced sidecar refresh on the watcher thread, never on a core read.</summary>
    public void NotifyCoreFileChanged(string path)
    {
        var name = Path.GetFileName(path);
        if (name is not ("task.json" or "prompt.md" or "status.md" or "timeline.jsonl")) return;
        var folder = name == "timeline.jsonl"
            ? Path.GetDirectoryName(Path.GetDirectoryName(path))
            : Path.GetDirectoryName(path);
        if (folder is null) return;
        var observedStamp = TaskCoreSourceStamp.Read(path);
        TaskCoreRecord? known;
        var startWorker = false;
        lock (_lock)
        {
            _coreByFolder.TryGetValue(folder, out known);
            if (name == "task.json" && known is not null
                && _coreTaskStamps.GetValueOrDefault(folder) == observedStamp)
                return;
            // The watcher echoes every sidecar write the API already published
            // with the card. Republishing it rebuilt the whole core index once
            // more per timeline append, the largest allocator under load
            // (AGT-3369). A sidecar whose stamp the published record already
            // carries changes nothing.
            if (known is not null && SidecarAlreadyPublished(known, name, observedStamp))
                return;
            _staleCoreFolders.Add(folder);
            _coreFolderVersions[folder] = ++_coreWriteGeneration;
            startWorker = !_pendingCoreFolders.ContainsKey(folder);
            _pendingCoreFolders[folder] = _pendingCoreFolders.GetValueOrDefault(folder) + 1;
        }
        if (!startWorker) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), _time);
                    int observed;
                    lock (_lock) observed = _pendingCoreFolders[folder];
                    var location = known is not null
                        ? (known.WatchPath, known.ProjectName, known.State)
                        : ResolveUnknownCoreFolder(folder);
                    if (location is { } resolved)
                        _scanner.PublishCoreFromFolder(folder, resolved.WatchPath,
                            resolved.ProjectName, resolved.State, onBoard: false);
                    else QueueCoreHydration();
                    lock (_lock)
                    {
                        if (_pendingCoreFolders[folder] != observed) continue;
                        _pendingCoreFolders.Remove(folder);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "task-core-sidecar-refresh-failed path={Path}", path);
                lock (_lock) _pendingCoreFolders.Remove(folder);
            }
        });
    }

    internal static bool SidecarAlreadyPublished(TaskCoreRecord record, string fileName, TaskCoreSourceStamp observed)
        => fileName switch
        {
            "status.md" => record.Status.State != "stale" && record.StatusStamp == observed,
            "prompt.md" => record.Prompt.State != "stale" && record.PromptStamp == observed,
            "timeline.jsonl" => record.Timeline.State != "stale" && record.TimelineStamp == observed,
            _ => false,
        };

    private (string WatchPath, string ProjectName, string State)? ResolveUnknownCoreFolder(string folder)
    {
        foreach (var entry in _scanner.GetWatchPaths())
        {
            var relative = Path.GetRelativePath(entry.Path, folder);
            if (relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative == ".." || Path.IsPathRooted(relative)) continue;
            var state = relative.Split(Path.DirectorySeparatorChar)[0];
            if (TaskStates.All.Contains(state) || state == TaskStorageLayout.JobsDirName)
                return (entry.Path, entry.Name, state);
        }
        return null;
    }

    // Alias keys of a record. A record is immutable and an unchanged card keeps
    // its record instance across publications, so its keys are built once
    // instead of three strings per card per publication (AGT-3369). The table
    // holds its keys weakly: it is bounded by the records still alive.
    private static readonly ConditionalWeakTable<TaskCoreRecord, string[]> CoreAliasKeys = new();

    private static void AddCoreAliases(Dictionary<string, TaskCoreRecord> core, TaskCoreRecord record)
    {
        foreach (var key in CoreAliasKeys.GetValue(record, static r => string.IsNullOrWhiteSpace(r.Key)
                     ? [CoreKey(r.WatchPath, r.Id), CoreKey(r.WatchPath, r.TaskKey)]
                     : [CoreKey(r.WatchPath, r.Id), CoreKey(r.WatchPath, r.TaskKey), CoreKey(r.WatchPath, r.Key)]))
            core[key] = record;
    }

    private static void AddLegacyCoreAliases(Dictionary<string, TaskCoreRecord> core,
        IEnumerable<TaskCoreRecord> records)
    {
        // Older core replies exposed only this prefix. Keep it as an alias
        // when it identifies one task and does not shadow a canonical key.
        var prefixes = records.Select(record => (Record: record, Prefix: TaskCoreRecord.Limit(record.Id, 128)!))
            .Where(entry => entry.Prefix != entry.Record.Id)
            .GroupBy(entry => CoreKey(entry.Record.WatchPath, entry.Prefix), StringComparer.OrdinalIgnoreCase);
        foreach (var group in prefixes)
            if (group.Count() == 1) core.TryAdd(group.Key, group.Single().Record);
    }

    /// <summary>
    /// Returns the reference graph published with the current live/archive
    /// partitions. Claim polling and endpoint overlays share this instance, so
    /// the O(N) graph build happens once per snapshot refresh, not per request.
    /// </summary>
    public TaskReferenceIndex GetReferenceIndex() => Current().References;

    /// <summary>
    /// Atomically captures the live partition and reference graph from one
    /// published generation for runner pickup and remote claim decisions.
    /// </summary>
    public (ImmutableList<TaskInfo> Live, TaskReferenceIndex References)
        GetLiveSnapshotWithReferenceIndex()
    {
        var publication = Current();
        return (publication.Live, publication.References);
    }

    /// <summary>
    /// Ensures the published generation (<see cref="_publication"/>)
    /// reflects a scan taken after the last <see cref="Invalidate"/> or reconciliation
    /// expiry. Single-flight: only one thread does the disk walk. External-only
    /// readers receive the last good snapshot instead of waiting or spinning.
    /// Cold-start and mutation-freshness readers share one non-spinning wait
    /// because stale data is not valid for them.
    /// </summary>
    private void EnsureFresh(bool requireClean = false)
    {
        using var lookupTrace = TaskSwitchTrace.Span("index.lookup");
        // Freeze the read-after-write target at reader entry. Comparing every
        // retry with the latest global generation turns continuous task churn
        // into a moving goalpost: waiters can be serialized behind one full
        // workspace scan per later mutation even after their own prerequisite
        // generation has been published.
        long targetMutationGen;
        long targetMutationScanGen;
        lock (_lock)
        {
            targetMutationGen = _requiredMutationGen;
            targetMutationScanGen = _requiredMutationScanGen;
        }

        while (true)
        {
            TaskCompletionSource<bool>? refresh = null;
            Task? coldStartRefresh = null;
            lock (_lock)
            {
                if (!_dirty
                    && Volatile.Read(ref _publishedMutationGen)
                    >= targetMutationGen
                    && _publishedInvalidationGen >= targetMutationScanGen
                    && _time.GetUtcNow() - _snapshotAt < _safetyTtl)
                {
                    Interlocked.Increment(ref Hits);
                    return;
                }

                if (_refreshCompletion != null)
                {
                    if (!requireClean && _hasSnapshot
                        && Volatile.Read(ref _publishedMutationGen)
                        >= targetMutationGen
                        && _publishedInvalidationGen >= targetMutationScanGen)
                    {
                        Interlocked.Increment(ref Hits);
                        Interlocked.Increment(ref StaleHits);
                        return;
                    }
                    coldStartRefresh = _refreshCompletion.Task;
                }
                else
                {
                    if (_hasSnapshot && _publishedMutationGen < targetMutationGen)
                    {
                        // Let concurrent mutation readers share the same
                        // short coalescing window instead of each starting a
                        // full workspace walk on its own thread.
                        StartBackgroundRefreshLocked();
                        coldStartRefresh = _refreshCompletion!.Task;
                    }
                    else
                    {
                        refresh = new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        _refreshCompletion = refresh;
                    }
                }
            }

            if (coldStartRefresh != null)
            {
                Interlocked.Increment(ref _blockingRefreshWaits);
                if (Volatile.Read(ref _firstBlockingRefreshWaitStack) is null)
                    Interlocked.CompareExchange(ref _firstBlockingRefreshWaitStack, Environment.StackTrace, null);
                using (TaskSwitchTrace.Span("index.wait"))
                    coldStartRefresh.GetAwaiter().GetResult();

                // The completed refresh may have published this reader's
                // target while a later mutation dirtied the cache again. That
                // later write overlaps this read and belongs to a later
                // reader; do not chase it with another global scan here.
                lock (_lock)
                {
                    if (_hasSnapshot && _publishedMutationGen >= targetMutationGen
                        && _publishedInvalidationGen >= targetMutationScanGen
                        && (!requireClean || !_dirty))
                    {
                        Interlocked.Increment(ref Hits);
                        if (_dirty) Interlocked.Increment(ref StaleHits);
                        return;
                    }
                }
                continue;
            }

            if (refresh == null) continue;
            using (TaskSwitchTrace.Span("index.refresh"))
                Refresh(refresh);
            return;
        }
    }

    private void Refresh(TaskCompletionSource<bool> completion, bool background = false)
    {
        IDisposable? work = null;
        try
        {
            // Every invalidation during this disk walk advances the generation.
            // They collapse into one dirty bit, so after this single-flight
            // finishes at most one follow-up refresh can be admitted.
            _beforeRefreshGenerationCapture?.Invoke();
            long genBefore;
            long mutationGenBefore;
            long coreWriteGenBefore;
            long coreScanSequence;
            Dictionary<string, TaskCoreRecord> previousCoreByFolder;
            lock (_lock)
            {
                // These generations describe one logical cache state and must
                // be captured atomically. Reading them separately allowed a
                // mutation between the reads to look both included and racy,
                // forcing an unnecessary second full scan.
                work = Work?.Begin(!_hasSnapshot ? "cold-publication"
                    : !_incremental || _enumerateFolders ? "reconciliation" : "targeted-publication");
                genBefore = _invalidationGen;
                mutationGenBefore = _requiredMutationGen;
                coreWriteGenBefore = _coreWriteGeneration;
                coreScanSequence = ++_coreScanSequence;
                previousCoreByFolder = new Dictionary<string, TaskCoreRecord>(_coreByFolder, _coreByFolder.Comparer);
            }
            var refreshTimer = System.Diagnostics.Stopwatch.StartNew();
            var fresh = _incremental ? ScanIndexedFolders() : _scanAllJobsRaw();
            refreshTimer.Stop();
            BatchMoveOperationTelemetry.RecordScannerRefresh(refreshTimer.Elapsed);
            TaskIndexWork.SnapshotRows(fresh.Count);
            var board = new List<TaskInfo>(fresh.Count);
            var archive = new List<TaskInfo>();
            foreach (var job in fresh)
            {
                if (string.Equals(job.State, TaskStates.Archive, StringComparison.Ordinal))
                    archive.Add(job);
                else
                    board.Add(job);
            }
            var referenceIndex = TaskReferenceIndex.Build(fresh);
            // Automated pickup and runner queues never see E2E fixtures, and a
            // fixture can satisfy (or shadow) a waits-on key, so they resolve
            // against their own graph: same live-then-archive order as
            // ScanAllAutomationJobsWithArchive, built here once per generation
            // instead of once per runner status read.
            var automationReferences = TaskReferenceIndex.Build(
                board.Concat(archive).Where(task => !task.Fixture));
            var byFolder = new Dictionary<string, TaskCoreRecord>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var factsByFolder = new Dictionary<string, TaskInfo>(byFolder.Comparer);
            foreach (var job in fresh)
            {
                var waitsOn = job.References.DependsOn.Count > 0 ? referenceIndex.EvaluateWaitsOn(job) : null;
                previousCoreByFolder.TryGetValue(job.FolderPath, out var previous);
                var record = TaskCoreRecord.Create(job, waitsOn, previous);
                byFolder[record.FolderPath] = record;
                factsByFolder[job.FolderPath] = job;
            }
            var push = false;
            IReadOnlyList<TaskInfo> completedCoreFacts = [];
            lock (_corePublicationLock)
            {
                Dictionary<string, TaskInfo> mergedFacts;
                Dictionary<string, TaskCoreRecord> mergedRecords;
                Dictionary<string, long> currentFolderVersions;
                HashSet<string> staleCoreFolders;
                lock (_lock)
                {
                    mergedFacts = new Dictionary<string, TaskInfo>(_coreFactsByFolder, _coreFactsByFolder.Comparer);
                    mergedRecords = new Dictionary<string, TaskCoreRecord>(_coreByFolder, _coreByFolder.Comparer);
                    currentFolderVersions = new Dictionary<string, long>(_coreFolderVersions, _coreFolderVersions.Comparer);
                    staleCoreFolders = new HashSet<string>(_staleCoreFolders, _staleCoreFolders.Comparer);
                }
                var adopted = new List<string>();
                var removed = new List<string>();
                foreach (var (folder, scanned) in factsByFolder)
                {
                    if (currentFolderVersions.GetValueOrDefault(folder) > coreWriteGenBefore
                        && !staleCoreFolders.Contains(folder)) continue;
                    mergedFacts[folder] = scanned;
                    mergedRecords[folder] = byFolder[folder];
                    adopted.Add(folder);
                }
                foreach (var folder in mergedFacts.Keys.ToArray())
                {
                    if (factsByFolder.ContainsKey(folder)
                        || (currentFolderVersions.GetValueOrDefault(folder) > coreWriteGenBefore
                            && !staleCoreFolders.Contains(folder))) continue;
                    mergedFacts.Remove(folder);
                    mergedRecords.Remove(folder);
                    removed.Add(folder);
                }
                var mergedReferences = TaskReferenceIndex.Build(mergedFacts.Values);
                PublishCoreFacts(mergedFacts, mergedRecords, mergedReferences);
                completedCoreFacts = mergedFacts.Values.ToArray();
                // A direct API publication may have landed while this scan
                // was reading disk. Keep its newer card in the board as well
                // as the core index, rather than briefly publishing the old
                // scan result until the follow-up reconciliation finishes.
                var changedDuringScan = currentFolderVersions
                    // A watcher marks a folder before its delayed core read.
                    // That pending marker is not a newer published fact and
                    // must not erase the card that this scan just found.
                    .Where(pair => pair.Value > coreWriteGenBefore
                        && !staleCoreFolders.Contains(pair.Key))
                    .Select(pair => pair.Key).ToArray();
                if (changedDuringScan.Length > 0)
                {
                    foreach (var folder in changedDuringScan)
                    {
                        board.RemoveAll(task => mergedFacts.Comparer.Equals(task.FolderPath, folder));
                        archive.RemoveAll(task => mergedFacts.Comparer.Equals(task.FolderPath, folder));
                        if (!mergedFacts.TryGetValue(folder, out var latest)) continue;
                        if (latest.State == TaskStates.Archive) archive.Add(latest);
                        else board.Add(latest);
                    }
                    referenceIndex = TaskReferenceIndex.Build(board.Concat(archive));
                    automationReferences = TaskReferenceIndex.Build(
                        board.Concat(archive).Where(task => !task.Fixture));
                }
                var stamps = adopted.ToDictionary(folder => folder,
                    folder => SourceStamp(factsByFolder[folder]),
                    mergedFacts.Comparer);
                lock (_lock)
                {
                    _publication = new TaskIndexPublication(
                        board.ToImmutableList(), archive.ToImmutableList(),
                        referenceIndex, automationReferences, _publication.Generation + 1);
                    foreach (var folder in adopted)
                    {
                        _coreTaskStamps[folder] = stamps[folder];
                        if (_coreFolderVersions.GetValueOrDefault(folder)
                            == currentFolderVersions.GetValueOrDefault(folder)
                            && currentFolderVersions.GetValueOrDefault(folder) <= coreWriteGenBefore)
                            _staleCoreFolders.Remove(folder);
                    }
                    foreach (var folder in removed)
                    {
                        _coreTaskStamps.Remove(folder);
                        if (_coreFolderVersions.GetValueOrDefault(folder)
                            == currentFolderVersions.GetValueOrDefault(folder)
                            && currentFolderVersions.GetValueOrDefault(folder) <= coreWriteGenBefore)
                            _staleCoreFolders.Remove(folder);
                    }
                    // Tombstones for absent cards survive unrelated scans and
                    // writes. A card that reappears releases only its aliases.
                    foreach (var record in mergedRecords.Values)
                    {
                        ClearCoreTombstone(CoreKey(record.WatchPath, record.Id));
                        ClearCoreTombstone(CoreKey(record.WatchPath, record.TaskKey));
                        if (!string.IsNullOrWhiteSpace(record.Key))
                            ClearCoreTombstone(CoreKey(record.WatchPath, record.Key));
                    }
                    // A completed scan that started after a direct publication
                    // has absorbed its ordering marker. Keep newer markers for
                    // scans that were already in flight when a card changed.
                    foreach (var folder in _coreFolderVersions
                        .Where(pair => pair.Value <= coreWriteGenBefore)
                        .Select(pair => pair.Key).ToArray())
                        _coreFolderVersions.Remove(folder);
                    foreach (var key in _coreRevisionVersions
                        .Where(pair => pair.Value <= coreWriteGenBefore && !_core.ContainsKey(pair.Key))
                        .Select(pair => pair.Key).ToArray())
                    {
                        _coreRevisionVersions.Remove(key);
                        _coreRevisionByKey.Remove(key);
                    }
                    foreach (var key in _removedCoreKeyVersions
                        .Where(pair => pair.Value <= coreWriteGenBefore)
                        .Select(pair => pair.Key).ToArray())
                        ClearCoreTombstone(key);
                    _snapshotAt = _time.GetUtcNow();
                    _hasSnapshot = true;
                    if (_incremental && _reconciliationTimer is null && !_disposed)
                        _reconciliationTimer = _time.CreateTimer(_ => QueueReconciliation(),
                            null, _reconciliationInterval, _reconciliationInterval);
                    _publishedMutationGen = Math.Max(_publishedMutationGen, mutationGenBefore);
                    _dirty = _invalidationGen != genBefore;
                    var followedInvalidation = genBefore != _publishedInvalidationGen;
                    _publishedInvalidationGen = genBefore;
                    if (followedInvalidation && (background || _staleServed))
                    {
                        _staleServed = false;
                        push = true;
                    }
                    if (_restoredServed)
                    {
                        _restoredServed = false;
                        push = true;
                    }
                    if (ReferenceEquals(_refreshCompletion, completion))
                        _refreshCompletion = null;
                    Interlocked.Increment(ref Misses);
                    if (!push && _staleServed && _dirty) StartBackgroundRefreshLocked();
                }
            }
            // Arm the push before releasing waiters, so a reader that resumes
            // on this publication already has the push it implies scheduled.
            if (push) SchedulePush();
            try { CoreRescanCompleted?.Invoke(coreScanSequence, completedCoreFacts); }
            catch (Exception ex) { _logger.LogWarning(ex, "task-core-rescan-listener-failed"); }
            work?.Dispose();
            completion.TrySetResult(true);
        }
        catch (Exception ex)
        {
            work?.Dispose();
            lock (_lock)
            {
                if (ReferenceEquals(_refreshCompletion, completion))
                    _refreshCompletion = null;
            }
            completion.TrySetException(ex);
            throw;
        }
    }

    private bool _folderIndexInitialized;

    /// <summary>Apply queued paths to the resident folder map, probing the tree only for
    /// an unlocated mutation or the periodic missed-event reconciliation.</summary>
    private List<TaskInfo> ScanIndexedFolders()
    {
        if (!_folderIndexInitialized)
        {
            Interlocked.Increment(ref FullRawScans);
            var initial = _scanAllJobsRaw();
            foreach (var task in initial)
            {
                _folderFacts[task.FolderPath] = task;
                // A write can land after the raw scan read this card. Never
                // mark those older facts as current for the new file version.
                var stamp = _scanner.CaptureFolderStamp(task.FolderPath);
                if (stamp is not null && SourceStamp(task) == TaskCoreSourceStamp.Read(Path.Combine(task.FolderPath, "task.json")))
                    _folderStamps[task.FolderPath] = stamp;
            }
            _folderIndexInitialized = true;
            return initial;
        }

        bool enumerate;
        string[] paths;
        lock (_lock)
        {
            enumerate = _enumerateFolders;
            _enumerateFolders = false;
            paths = _pendingFolderPaths.ToArray();
            _pendingFolderPaths.Clear();
        }
        try { return ApplyQueuedFolders(enumerate, paths); }
        catch
        {
            // The taken paths and the enumeration flag are the only record of
            // the disk changes this scan was meant to apply. Put them back, so
            // the next refresh applies them instead of waiting for the
            // periodic reconciliation (AGT-5341).
            lock (_lock)
            {
                _enumerateFolders |= enumerate;
                _pendingFolderPaths.UnionWith(paths);
            }
            throw;
        }
    }

    private List<TaskInfo> ApplyQueuedFolders(bool enumerate, string[] paths)
    {
        var entries = _scanner.GetWatchPaths();
        var candidates = new Dictionary<string, (WatchPathEntry Entry, string State)>(PathComparer);
        var forced = new HashSet<string>(PathComparer);
        foreach (var path in paths)
        {
            var entry = entries.FirstOrDefault(item => IsWithin(item.Path, path));
            if (entry is null) continue;
            var relative = Path.GetRelativePath(entry.Path, path);
            var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? folder = null;
            string state = "";
            if (parts.Length >= 3 && parts[0] == TaskStorageLayout.JobsDirName)
                folder = Path.Combine(entry.Path, parts[0], parts[1], parts[2]);
            else if (parts.Length >= 2 && TaskStates.All.Contains(parts[0]))
            {
                state = parts[0];
                folder = Path.Combine(entry.Path, parts[0], parts[1]);
            }
            if (folder is null) { enumerate = true; continue; }
            candidates[folder] = (entry, state);
            forced.Add(folder);
            // A rename reports its new directory, but the old directory also
            // has to leave the index. Enumeration finds that removal cheaply.
            if (PathComparer.Equals(path, folder)) enumerate = true;
        }
        if (enumerate)
        {
            foreach (var entry in entries)
            {
                var flat = TaskStorageLayout.EnumerateJobDirs(entry.Path).ToArray();
                if (flat.Length > 0)
                {
                    foreach (var folder in flat) candidates[folder] = (entry, "");
                }
                else
                {
                    foreach (var state in TaskStates.All)
                    {
                        var lane = Path.Combine(entry.Path, state);
                        if (!Directory.Exists(lane)) continue;
                        foreach (var folder in Directory.EnumerateDirectories(lane))
                            if (!Path.GetFileName(folder).StartsWith('_'))
                                candidates[folder] = (entry, state);
                    }
                }
            }
            foreach (var folder in _folderFacts.Keys.ToArray())
                if (!candidates.ContainsKey(folder))
                {
                    _folderFacts.Remove(folder);
                    _folderStamps.Remove(folder);
                }
        }
        foreach (var (folder, source) in candidates)
        {
            TaskIndexWork.FolderRows(1);
            Interlocked.Increment(ref FolderStampProbes);
            var stamp = _scanner.CaptureFolderStamp(folder);
            if (stamp is null)
            {
                _folderFacts.Remove(folder);
                _folderStamps.Remove(folder);
                continue;
            }
            // Project names are registry facts, independent of task file stamps.
            var identityChanged = _folderFacts.TryGetValue(folder, out var previous)
                && previous.ProjectName != source.Entry.Name;
            if (!identityChanged && !forced.Contains(folder) && _scanner.FolderStampIsSettled(folder)
                && _folderStamps.TryGetValue(folder, out var prior) && Equals(prior, stamp))
            {
                RefreshVolatileMarkers(folder);
                continue;
            }
            var task = _scanner.ScanJobFolder(folder, source.Entry, source.State,
                bypassMemo: identityChanged || forced.Contains(folder));
            Interlocked.Increment(ref FolderReloads);
            if (task is null)
            {
                _folderFacts.Remove(folder);
                _folderStamps.Remove(folder);
            }
            else
            {
                _folderFacts[folder] = task;
                _folderStamps[folder] = stamp;
            }
        }
        // A changed path may refresh only one card. Every other resident card
        // still needs its in-place marker files read for this publication.
        foreach (var folder in _folderFacts.Keys.ToArray())
            if (!candidates.ContainsKey(folder)) RefreshVolatileMarkers(folder);
        _scanner.RetainPublicationFacts(_folderFacts.ContainsKey);
        return _folderFacts.Values.ToList();

        void RefreshVolatileMarkers(string folder)
        {
            // Direct core publications can be newer than the last board scan.
            // Use that fact as the base so a marker-only read never rolls it back.
            TaskInfo baseFact;
            lock (_lock)
                baseFact = _coreFactsByFolder.GetValueOrDefault(folder) ?? _folderFacts[folder];
            // Archive facts have no volatile live markers and retain their
            // slim-hydrated instance across unchanged refreshes.
            if (baseFact.State == TaskStates.Archive)
            {
                _folderFacts[folder] = baseFact;
                return;
            }
            // One unreadable marker must not fail the refresh of every card.
            // Keep the last known fact; the next refresh reads it again.
            try { _folderFacts[folder] = _scanner.ApplyVolatileMarkers(baseFact, folder); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "task-index-volatile-marker-read-failed folder={Folder}", folder);
                _folderFacts[folder] = baseFact;
            }
        }

        static bool IsWithin(string root, string path)
        {
            var relative = Path.GetRelativePath(root, path);
            return relative == "." || (!Path.IsPathRooted(relative)
                && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar));
        }
    }

    /// <summary>
    /// Stops the reconciliation and push timers. The runtime's timer queue
    /// roots every active timer, and through its callback this cache and the
    /// host services it reaches, so a stopped host stays in memory until its
    /// timers are disposed (AGT-4719).
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _reconciliationTimer?.Dispose();
            _reconciliationTimer = null;
        }
        lock (_pushLock)
        {
            _pushTimer?.Dispose();
            _pushTimer = null;
        }
    }

    internal Task QueueReconciliation()
    {
        lock (_lock)
        {
            // A watcher error can arrive while the host stops (AGT-5341).
            if (_disposed) return Task.CompletedTask;
            _enumerateFolders = true;
            _invalidationGen++;
            _dirty = true;
            StartBackgroundRefreshLocked();
            return _refreshCompletion!.Task;
        }
    }

    /// <summary>
    /// Marks the cache stale so the next <see cref="GetSnapshot"/> call
    /// rescans from disk. Called from TaskWatcherService (external changes)
    /// and from mutation services (API-driven changes) so a write is always
    /// visible on the next read.
    /// </summary>
    /// <param name="clientId">The mutation's client identity, retained for
    /// caller compatibility. Board reads do not wait for it.</param>
    public void Invalidate(
        InvalidationSource source = InvalidationSource.Mutation,
        [CallerMemberName] string callerMemberName = "",
        [CallerFilePath] string callerFilePath = "",
        string? clientId = null,
        string? changedPath = null)
    {
        // Publish the required mutation generation, general invalidation
        // generation and dirty bit under the same lock. A reader can therefore
        // never observe the old clean snapshot in the middle of a mutation
        // invalidation. The refresher still uses generation comparisons because
        // its disk walk intentionally runs outside this lock.
        lock (_lock)
        {
            if (_incremental)
            {
                if (changedPath is null) _enumerateFolders = true;
                else _pendingFolderPaths.Add(changedPath);
            }
            if (source == InvalidationSource.Mutation)
                ++_requiredMutationGen;
            Interlocked.Increment(ref _invalidationGen);
            if (source == InvalidationSource.Mutation)
                _requiredMutationScanGen = _invalidationGen;
            _dirty = true;
        }
        if (source == InvalidationSource.Mutation)
            BatchMoveOperationTelemetry.RecordScannerInvalidation();
        if (source == InvalidationSource.External)
            Interlocked.Increment(ref ExternalInvalidations);
        else
            Interlocked.Increment(ref MutationInvalidations);
        _logger.LogDebug(
            "task-index-cache-invalidated source={Source} caller={Caller} callerFile={CallerFile}",
            source,
            callerMemberName,
            callerFilePath);
    }

    /// <summary>
    /// Starts one dedicated refresh worker. Mutation-freshness readers can
    /// occupy pool threads while waiting for this scan, so the worker must
    /// not need a free pool thread to make progress. It also drops the
    /// request's trace and board pin.
    /// </summary>
    private void StartBackgroundRefreshLocked()
    {
        if (_refreshCompletion != null) return;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _refreshCompletion = completion;

        void StartWorker() => _ = Task.Factory.StartNew(() =>
        {
            if (_refreshCoalesceWindow > TimeSpan.Zero) Thread.Sleep(_refreshCoalesceWindow);
            RunBackgroundRefresh(completion);
        }, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

        if (ExecutionContext.IsFlowSuppressed()) StartWorker();
        else
        {
            using (ExecutionContext.SuppressFlow()) StartWorker();
        }
    }

    private void RunBackgroundRefresh(TaskCompletionSource<bool> completion)
    {
        try
        {
            Refresh(completion, background: true);
        }
        catch (Exception ex)
        {
            // The last published snapshot stays in place and the dirty bit
            // stays set, so the next read starts a fresh attempt. Waiters see
            // the failure through the completion; nobody else has to.
            _ = completion.Task.Exception;
            _logger.LogWarning(ex, "task-index-background-refresh-failed");
        }
    }

    private void SchedulePush()
    {
        if (_bulkChangedPublisher is null) return;
        lock (_pushLock)
        {
            if (_pushTimer is not null || _disposed) return;
            if (ExecutionContext.IsFlowSuppressed())
            {
                _pushTimer = _time.CreateTimer(_ => FirePush(), null, BulkChangedDebounce, Timeout.InfiniteTimeSpan);
                return;
            }
            using (ExecutionContext.SuppressFlow())
                _pushTimer = _time.CreateTimer(_ => FirePush(), null, BulkChangedDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void FirePush()
    {
        lock (_pushLock)
        {
            _pushTimer?.Dispose();
            _pushTimer = null;
        }
        try
        {
            _bulkChangedPublisher?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "task-index-bulk-changed-push-failed");
        }
    }

    /// <summary>
    /// Test / debug hook: forces a synchronous rescan and returns the new
    /// snapshot size. Useful in unit tests that want to assert "the cache
    /// reflects what we just wrote to disk" without racing the lazy path.
    /// </summary>
    public int ForceRefresh()
    {
        Invalidate(InvalidationSource.Mutation);
        // Deliberately not GetSnapshot: a board-read pin must not turn a
        // forced rescan into a read of the pinned generation.
        EnsureFresh(requireClean: true);
        lock (_lock) return _publication.Live.Count;
    }

    public enum InvalidationSource
    {
        /// <summary>FileSystemWatcher fired (something outside the API touched the workspace).</summary>
        External,
        /// <summary>An API mutation just wrote to disk and explicitly invalidated.</summary>
        Mutation,
    }
}

/// <summary>
/// One published generation of the task index: both partitions of one disk
/// walk, the reference graphs built from them, and the read-model projections
/// derived from that generation. Immutable once published.
/// </summary>
public sealed class TaskIndexPublication
{
    private const int MaxDerivedEntries = 32;
    private readonly ConcurrentDictionary<(string Name, long Version), Lazy<object>> _derived = new();

    internal TaskIndexPublication(
        ImmutableList<TaskInfo> live,
        ImmutableList<TaskInfo> archive,
        TaskReferenceIndex references,
        TaskReferenceIndex automationReferences,
        long generation)
    {
        Live = live;
        Archive = archive;
        References = references;
        AutomationReferences = automationReferences;
        Generation = generation;
    }

    internal static TaskIndexPublication Empty { get; } = new(
        ImmutableList<TaskInfo>.Empty,
        ImmutableList<TaskInfo>.Empty,
        TaskReferenceIndex.Build(Array.Empty<TaskInfo>()),
        TaskReferenceIndex.Build(Array.Empty<TaskInfo>()),
        0);

    /// <summary>Every lane except the terminal 7-archive.</summary>
    public ImmutableList<TaskInfo> Live { get; }

    /// <summary>The terminal 7-archive lane, slim-hydrated.</summary>
    public ImmutableList<TaskInfo> Archive { get; }

    /// <summary>Archive-inclusive reference graph over every task, E2E fixtures included.</summary>
    public TaskReferenceIndex References { get; }

    /// <summary>
    /// Archive-inclusive reference graph without E2E fixtures, the graph the
    /// runner's waits-on gate resolves against.
    /// </summary>
    public TaskReferenceIndex AutomationReferences { get; }

    public long Generation { get; }

    internal IReadOnlyList<TaskInfo> IdentityCandidates(string identity, bool archived)
    {
        // The core alias map can be ahead of this publication and orders
        // duplicates differently. Preserve the partition's encounter order.
        if (string.IsNullOrWhiteSpace(identity))
            return archived ? Archive : Live;

        var aliases = archived
            ? GetOrAddDerived("archive-identities", 0, static publication => BuildAliases(publication.Archive))
            : GetOrAddDerived("live-identities", 0, static publication => BuildAliases(publication.Live));
        return aliases.TryGetValue(identity, out var matches) ? matches : [];
    }

    private static Dictionary<string, ImmutableArray<TaskInfo>> BuildAliases(ImmutableList<TaskInfo> tasks)
    {
        TaskIndexWork.SnapshotRows(tasks.Count);
        var identities = new Dictionary<string, List<TaskInfo>>(tasks.Count * 2, StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
            TaskIndexCache.AddTaskIdentities(identities, task);

        return identities.ToDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray(),
            StringComparer.OrdinalIgnoreCase);
    }

    internal T GetOrAddDerived<T>(string name, long version, Func<TaskIndexPublication, T> build)
        where T : class
    {
        var key = (name, version);
        var entry = _derived.GetOrAdd(key, _ => new Lazy<object>(
            () => build(this), LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            var value = (T)entry.Value;
            if (_derived.Count > MaxDerivedEntries) TrimOlderVersions(name, version);
            return value;
        }
        catch
        {
            // Do not cache a failed build for the rest of the generation.
            _derived.TryRemove(new KeyValuePair<(string, long), Lazy<object>>(key, entry));
            throw;
        }
    }

    private void TrimOlderVersions(string name, long version)
    {
        foreach (var stale in _derived.Keys.Where(key => key.Name == name && key.Version != version))
            _derived.TryRemove(stale, out _);
    }
}

internal sealed class BoardReadPin(TaskIndexCache owner, TaskIndexPublication publication, BoardReadPin? previous)
    : IDisposable
{
    private volatile bool _disposed;

    public TaskIndexPublication Publication => publication;

    public bool Active => !_disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        owner.Unpin(this, previous);
    }
}

internal sealed record TaskIndexCacheStats(
    long Hits,
    long Misses,
    long StaleHits,
    long ExternalInvalidations,
    long MutationInvalidations);
