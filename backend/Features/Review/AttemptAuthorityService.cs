using AgentStudio.OrchestrationDecisions;
using ExecutionAttemptLease = AgentStudio.TaskServer.Contracts.ExecutionAttemptLease;
using ExecutionLeaseObservation = AgentStudio.TaskServer.Contracts.ExecutionLeaseObservation;
using RunnerProcessInventory = AgentStudio.TaskServer.Contracts.RunnerProcessInventory;
using SelectionRoute = AgentStudio.TaskServer.Contracts.SelectionRoute;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Shared;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.Review;

public sealed record AttemptIndexedDeliveryRef(
    string TaskKey,
    string Ref,
    string ResultSha,
    DateTime RecordedAt);

public sealed record ReviewQueueEntry(string Priority, int? Position);

internal readonly record struct BoardReviewActivity(
    AttemptLifecycleState State,
    DateTime? LeaseExpiresAt,
    string Priority = "normal",
    DateTime? CreatedAt = null,
    string? AttemptId = null,
    bool MissingResultEnvelope = false,
    // AGT-3094: what the board needs to say who reviews the card, or why
    // nothing does, without taking the authority lock.
    string? ExecutorId = null,
    DateTime? AcquiredAt = null,
    ReviewTerminalOutcome? Outcome = null,
    DateTime? PendingInfrastructureRetryAt = null,
    // AGT-3690: what the card needs to say why a review was lost and which
    // automatic retry comes next, instead of only the outcome enum.
    string? FailureClassification = null,
    string? HostId = null,
    DateTime? TerminalAt = null,
    int? PendingInfrastructureRetryNumber = null,
    ReviewLeaseExpiryRecovery? LeaseExpiryRecovery = null,
    int CodexPlaces = 0);

internal readonly record struct BoardRunActivity(
    string TaskKey,
    string AttemptId,
    long AuthorityEpoch,
    AttemptLifecycleState State,
    AttemptLeaseDto Lease);

internal readonly record struct DeliveryVerdictRunInput(
    string? AttemptId, AttemptLifecycleState? State, string? ResultSha, bool HasEnvelope);

internal readonly record struct DeliveryVerdictReviewInput(
    string? AttemptId, AttemptLifecycleState? State, string? SourceRunId,
    string? SubjectRunId, string? ExpectedSha, string? TestedSha);

internal readonly record struct DeliveryVerdictInput(
    DeliveryVerdictRunInput Run, DeliveryVerdictReviewInput Review);

/// <summary>
/// The immutable board-side view of the attempt authority, published after
/// every committed write. <see cref="KnownTaskKeys"/> holds every task key with
/// a live run or review attempt (the complement of
/// <see cref="AttemptAuthorityProjection.LegacyTask"/>), so a board read can
/// tell a canonical card from a legacy one without the lock.
/// </summary>
internal sealed record BoardAuthoritySnapshot(
    ImmutableDictionary<string, BoardReviewActivity> Reviews,
    ImmutableHashSet<string> KnownTaskKeys,
    ImmutableDictionary<string, BoardRunActivity>? Runs = null,
    ImmutableDictionary<string, DeliveryVerdictInput>? DeliveryVerdicts = null)
{
    // Monotonic across committed writes that can change retention facts.
    public long BranchRetentionVersion { get; init; }

    public static readonly BoardAuthoritySnapshot Empty = new(
        ImmutableDictionary.Create<string, BoardReviewActivity>(StringComparer.OrdinalIgnoreCase),
        ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase),
        ImmutableDictionary.Create<string, BoardRunActivity>(StringComparer.OrdinalIgnoreCase));
}

internal sealed record ReviewLeaseIsolation(
    string ResourceNamespace,
    int PortBase);

internal enum ReviewReClaimReplayStatus
{
    Missing,
    Replayed,
    Conflict,
}

internal sealed record ReviewReClaimReplayLookup(
    ReviewReClaimReplayStatus Status,
    ReviewAttemptDto? ReviewAttempt = null,
    ReviewLeaseIsolation? Isolation = null,
    string? Message = null);

internal sealed record ReviewDaemonRestartObservation(
    string RunnerId,
    string HostId,
    string InstanceId,
    DateTime RestartedAt,
    int ReviewsLost);

/// <summary>
/// Durable Task Server authority for coding and review attempts. This store owns
/// identity, leases, monotonically increasing fences, the authority epoch,
/// immutable review subjects, terminal facts, and delivery idempotency. It does
/// not resolve or materialize a repository and never runs a product command.
/// </summary>
public sealed partial class AttemptAuthorityService
{
    public const string RelativePath = ".metadata/attempt-authority.json";
    public const int DefaultTerminalRetentionCount = 128;
    private static readonly TimeSpan TerminalRetentionAge = TimeSpan.FromHours(24);

    /// <summary>
    /// Minimum spacing of routine compaction passes. Every pass that archives
    /// records writes the shard of its UTC hour, so steady state produces at
    /// most one archive write per hour instead of one per terminal transition.
    /// </summary>
    private static readonly TimeSpan CompactionInterval = TimeSpan.FromHours(1);
    public const int ReviewInfrastructureRetryBudget = 2;
    private const string ReviewLeaseExpired = "LeaseExpired";
    /// <summary>Restarts kept per review runner identity (AGT-3690).</summary>
    internal const int ReviewDaemonRestartHistoryLimit = 20;
    public const string UnmaterializableReviewSubjectReason = "review-subject-unmaterialisierbar";

    /// <summary>
    /// Bounded backoff before each linked infrastructure retry is created,
    /// indexed by retry number (1-based). AGT-2841: an infra retry used to be
    /// created in the same instant as the failure report, so a host outage that
    /// takes a few minutes to clear burned its whole budget in one breath. The
    /// delay gives a transient host or provider fault time to pass before the
    /// next attempt spends more of the budget on the same cause.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> ReviewInfrastructureRetryBackoff =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(3),
        TimeSpan.FromMinutes(9),
    ];
    internal const int CurrentSchemaVersion = 7;
    private const int ArchiveSchemaVersion = 2;
    private const string ArchiveFilePattern = "attempt-authority.archive-*.json";
    private static readonly TimeSpan MinTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LegacyEnvelopeTerminalizeGrace = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new ReviewSubjectReferenceConverter() },
    };
    private static readonly JsonSerializerOptions Schema6JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly object _gate = new();
    /// <summary>
    /// Per-task continuation gates. A review continuation holds its task's gate
    /// while it applies; successor creation takes the same gate before
    /// <see cref="_gate"/>. Lock order is always continuation gate, then _gate.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _continuationGates =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _path;
    private readonly ILogger<AttemptAuthorityService> _logger;
    private readonly Func<DateTime> _utcNow;
    private readonly IAtomicJsonFileWriter _writer;
    private readonly Func<string, string> _readArchiveText;
    /// <summary>Holds the shared Claude limit; null for offline tools, which use the default.</summary>
    private readonly ModelSelectionPolicyStore? _policy;
    private readonly int _terminalRetentionCount;
    private readonly bool _useJournal;
    private readonly Dictionary<string, string> _recordHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _recordSnapshots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtyRecordIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _terminalTaskKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _metadataHashes = new(StringComparer.Ordinal);
    private long _journalSequence;
    private int _journalEntries;
    private long _committedAuthorityEpoch;
    private DateTime? _committedLastCompactedAt;
    private AuthorityState _state;
    private bool _journalRecoveryIncomplete;
    private string? _recoverySource;
    private BoardAuthoritySnapshot _boardSnapshot = BoardAuthoritySnapshot.Empty;
    private bool _branchRetentionWriteFailed;

    /// <summary>
    /// Task keys and delivery refs per archive shard, read from disk once, by
    /// <see cref="WarmArchiveIndex"/> after startup or by the first history read
    /// that beats it. Shards this process writes afterwards are recorded in
    /// <see cref="_archiveWrites"/>, so compaction never waits for the build.
    /// </summary>
    private readonly object _archiveIndexBuildGate = new();
    private IReadOnlyDictionary<string, ArchiveIndexEntry>? _archiveIndexFromDisk;
    private static readonly TimeSpan ArchiveIndexRetryDelay = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, DateTime> _archiveIndexFailedShards = new(FileSystemPathComparer.Instance);
    private readonly HashSet<string> _archiveIndexReportedShards = new(FileSystemPathComparer.Instance);
    private long _archiveIndexNextRetryTicks = long.MaxValue;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ArchiveIndexEntry> _archiveWrites =
        new(FileSystemPathComparer.Instance);

    /// <summary>
    /// Latest UTC time of a ReviewAttempt claim that can no longer be deferred:
    /// its lease was delivered, settled, expired, or re-fenced. In-memory only
    /// (not persisted, reset on restart); <see cref="ReadReviewClaimActivity"/>
    /// combines it with persisted lease acquisitions so the review-claim
    /// stagnation clock survives a restart.
    /// </summary>
    private DateTime? _settledReviewClaimAtUtc;

    /// <summary>
    /// Claim times of review leases that are still live and may still be
    /// relinquished by <see cref="DeferReviewClaim"/>, keyed per attempt and
    /// fence. A deferred claim is removed without ever counting as drain
    /// progress; any other end of the lease folds its time into
    /// <see cref="_settledReviewClaimAtUtc"/>. Keeping one entry per lease makes
    /// out-of-order deferrals of concurrent claims exact (AGT-2987).
    /// </summary>
    private readonly Dictionary<(string AttemptId, long Fence), DateTime> _deferrableReviewClaims = new();
    /// <summary>Sets the priority of this card and its current or future review attempt.</summary>
    public bool SetReviewPriority(string taskKey, string priority, Func<bool>? isInAutoReview = null)
    {
        if (priority is not ("urgent" or "normal") || Blank(taskKey)) return false;
        lock (_gate)
        {
            if (isInAutoReview is not null && !isInAutoReview()) return false;
            taskKey = Normalize(taskKey);
            if (priority == "urgent") _state.ReviewPrioritiesByTask[taskKey] = priority;
            else _state.ReviewPrioritiesByTask.Remove(taskKey);
            if (CurrentReview(taskKey) is { } review)
                review.Priority = priority;
            PersistLocked();
            return true;
        }
    }

    /// <summary>Discard an operator priority after the card leaves the review lane.</summary>
    public void ClearReviewPriority(string taskKey)
    {
        if (Blank(taskKey)) return;
        lock (_gate)
        {
            taskKey = Normalize(taskKey);
            if (!_state.ReviewPrioritiesByTask.Remove(taskKey)) return;
            if (CurrentReview(taskKey) is { } review) review.Priority = "normal";
            PersistLocked();
        }
    }

    public IReadOnlyDictionary<string, ReviewQueueEntry> ReadReviewQueue()
    {
        var now = _utcNow();
        var snapshot = ReadBoardReviewActivity();
        var entries = new Dictionary<string, ReviewQueueEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (taskKey, review) in snapshot)
            entries[taskKey] = new ReviewQueueEntry(review.Priority, null);
        var queued = snapshot
            .Where(item => item.Value.CreatedAt is not null && !Terminal(item.Value.State))
            .Where(item => item.Value.LeaseExpiresAt is null || item.Value.LeaseExpiresAt <= now)
            .Where(item => item.Value.LeaseExpiryRecovery?.NextEligibleAt is not { } eligibleAt || eligibleAt <= now)
            .Where(item => !item.Value.MissingResultEnvelope || now - item.Value.CreatedAt >= LegacyEnvelopeTerminalizeGrace)
            .OrderByDescending(item => item.Value.Priority == "urgent")
            .ThenBy(item => item.Value.CreatedAt)
            .ThenBy(item => item.Value.AttemptId)
            .ToArray();
        for (var i = 0; i < queued.Length; i++)
            entries[queued[i].Key] = new ReviewQueueEntry(queued[i].Value.Priority, i + 1);
        return entries;
    }

    public AttemptAuthorityService(
        IConfiguration configuration,
        ILogger<AttemptAuthorityService> logger,
        Func<DateTime>? utcNow = null,
        IAtomicJsonFileWriter? writer = null,
        ModelSelectionPolicyStore? policy = null)
        : this(configuration, logger, utcNow, writer, File.ReadAllText, suppressStartupWrites: false)
    {
        _policy = policy;
    }

    /// <summary>
    /// <paramref name="readArchiveText"/> reads one archive shard; tests inject
    /// a reader that counts which shards a read opens.
    /// </summary>
    internal AttemptAuthorityService(
        IConfiguration configuration,
        ILogger<AttemptAuthorityService> logger,
        Func<DateTime>? utcNow,
        IAtomicJsonFileWriter? writer,
        Func<string, string> readArchiveText,
        bool suppressStartupWrites = false,
        bool compatibilityProbe = false)
    {
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _writer = (writer ?? new AtomicJsonFileWriter()).WithLastGoodBackup();
        _readArchiveText = readArchiveText;
        _archiveCardCache = new ByteBudgetLruCache<ArchivedTaskHistory>(
            ArchiveCacheBudget(configuration, ArchiveCardCacheBytesKey, DefaultArchiveCardCacheBytes),
            StringComparer.OrdinalIgnoreCase);
        _archiveShardCache = new ByteBudgetLruCache<CachedArchiveShard>(
            ArchiveCacheBudget(configuration, ArchiveShardCacheBytesKey, DefaultArchiveShardCacheBytes),
            FileSystemPathComparer.Instance,
            () => _utcNow().Ticks);
        _subjectCache = new ByteBudgetLruCache<ReviewSubjectPayload>(
            ArchiveCacheBudget(configuration, SubjectCacheBytesKey, DefaultSubjectCacheBytes),
            StringComparer.OrdinalIgnoreCase);
        _useJournal = _writer is AtomicJsonFileWriter;
        var root = configuration["TaskRepository"];
        _path = string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, RelativePath);
        if (!compatibilityProbe)
        {
            LoadReviewRestartFences();
            CleanupStaleTemporaryFiles();
        }
        _state = Load(out var recovery, out var pending, compatibilityProbe);
        if (recovery is not null && !compatibilityProbe)
            CompleteJournalRecovery(_state, recovery, pending);
        var requiresCompactionMigration = _state.SchemaVersion < CurrentSchemaVersion;
        if (requiresCompactionMigration && !suppressStartupWrites && _path is not null
            && (_recoverySource is not null || File.Exists(_path)))
            WriteSchema6MigrationBackup();
        NormalizeLoadedState();
        if (_state.AuthorityEpoch <= 0) _state.AuthorityEpoch = 1;
        _terminalRetentionCount = configuration.GetValue<int?>("AttemptAuthority:TerminalRetentionCount")
            ?? DefaultTerminalRetentionCount;
        if (_terminalRetentionCount <= 0)
            throw new InvalidDataException("AttemptAuthority:TerminalRetentionCount must be greater than zero.");
        var refreshBackup = requiresCompactionMigration || (_recoverySource is not null && recovery is null);
        if (!suppressStartupWrites && (refreshBackup || NeedsStartupCompaction()) && _path is not null)
            PersistLocked(forceCompaction: true);
        if (!suppressStartupWrites && refreshBackup && _path is not null)
            _writer.WriteJson(_path, _state, JsonOptions);
        RebuildRecordHashes();
        _boardSnapshot = BuildBoardSnapshotLocked();
    }

    internal AttemptAuthorityService(ILogger<AttemptAuthorityService> logger, Func<DateTime>? utcNow = null)
        : this(new ConfigurationBuilder().Build(), logger, utcNow)
    {
    }

    public long AuthorityEpoch
    {
        get { lock (_gate) return _state.AuthorityEpoch; }
    }

    public string? RecoverySource => _recoverySource;

    internal static void VerifyServingCompatibility(string workspace)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = workspace }).Build();
        var reader = new AttemptAuthorityService(configuration,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AttemptAuthorityService>.Instance,
            null, null, File.ReadAllText, suppressStartupWrites: true, compatibilityProbe: true);
        var directory = Path.GetDirectoryName(reader._path!)!;
        if (Directory.Exists(directory))
            foreach (var path in Directory.EnumerateFiles(directory, ArchiveFilePattern))
                reader.LoadArchive(path);
    }

    private void WriteSchema6MigrationBackup()
    {
        var backupPath = Path.Combine(Path.GetDirectoryName(_path!)!, "attempt-authority.schema6-backup.json");
        if (File.Exists(backupPath)) return;
        var temporaryPath = backupPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var originalSchema = _state.SchemaVersion;
        try
        {
            _state.SchemaVersion = 6;
            // The loaded state includes replayed journal entries, so the backup
            // is a complete old-format authority, not just the last checkpoint.
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _state, Schema6JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, backupPath, overwrite: false);
            AtomicJsonFileWriter.FlushDirectory(backupPath);
        }
        finally
        {
            _state.SchemaVersion = originalSchema;
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    /// <summary>Offline rollback of the live authority and archive shards for a schema-6 host.</summary>
    public static void DowngradeToSchema6(string taskRepository)
        => DowngradeToSchema6(taskRepository, null, null);

    /// <summary>Offline rollback with an injected clock and step hook for recovery drills.</summary>
    public static void DowngradeToSchema6(
        string taskRepository, Func<DateTime>? utcNow, Action<string>? afterStep)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRepository);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = taskRepository }).Build();
        var service = new AttemptAuthorityService(configuration,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AttemptAuthorityService>.Instance,
            utcNow, null, File.ReadAllText, suppressStartupWrites: true);
        service.WriteSchema6Store(afterStep);
    }

    private void WriteSchema6Store(Action<string>? afterStep)
    {
        if (_path is null || !File.Exists(_path))
            throw new FileNotFoundException("Attempt authority snapshot is missing.", _path);
        var writer = new AtomicJsonFileWriter();
        var directory = Path.GetDirectoryName(_path)!;
        var currentRunIds = _state.CurrentRunByTask.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var currentReviewIds = _state.CurrentReviewByTask.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var liveRunIds = _state.RunAttempts.Select(run => run.AttemptId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var liveReviewIds = _state.ReviewAttempts.Select(review => review.AttemptId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(directory, ArchiveFilePattern))
        {
            var archive = LoadArchive(path);
            InlineReviewPayloads(archive.ReviewAttempts);
            foreach (var run in archive.RunAttempts.Where(run => currentRunIds.Contains(run.AttemptId)))
                if (liveRunIds.Add(run.AttemptId)) _state.RunAttempts.Add(run);
            foreach (var review in archive.ReviewAttempts.Where(review => currentReviewIds.Contains(review.AttemptId)))
                if (liveReviewIds.Add(review.AttemptId)) _state.ReviewAttempts.Add(review);
            archive.SchemaVersion = 1;
            writer.WriteJson(path, archive, Schema6JsonOptions);
            afterStep?.Invoke("archive");
        }
        InlineReviewPayloads(_state.ReviewAttempts);
        foreach (var (taskKey, subject) in _state.CurrentSubjectByTask.ToArray())
            _state.CurrentSubjectByTask[taskKey] = ResolveSubject(subject);
        _state.SchemaVersion = 6;
        // Keep both journals until the primary and its backup each contain the
        // complete replayed state. A stale backup still needs those journals if
        // the first snapshot swap is interrupted or its primary is damaged.
        writer.WriteJson(_path, _state, Schema6JsonOptions);
        afterStep?.Invoke("primary");
        writer.WriteJson(_path + ".bak", _state, Schema6JsonOptions);
        afterStep?.Invoke("backup");
        foreach (var journal in new[] { JournalPath, JournalPath + ".bak" })
        {
            if (!File.Exists(journal)) continue;
            File.Move(journal, journal + ".schema7-backup", overwrite: true);
            AtomicJsonFileWriter.FlushDirectory(journal);
            afterStep?.Invoke(journal == JournalPath ? "journal" : "journal-backup");
        }
    }

    private void InlineReviewPayloads(IEnumerable<ReviewAttemptRecord> reviews)
    {
        foreach (var review in reviews)
        {
            review.StoredSubject = ResolveSubject(review.StoredSubject);
            foreach (var receipt in review.ReClaimDeliveries)
            {
                receipt.LegacyReviewAttempt = ResolveReceipt(receipt);
                receipt.ReviewAttemptDigest = null;
            }
        }
    }

    /// <summary>Archive settled authority for cards whose terminal lane is durable.</summary>
    public void CompactTerminalTasks(IEnumerable<string> taskKeys)
    {
        if (_path is null) return;
        lock (_gate)
        {
            var priorTerminalTaskKeys = _terminalTaskKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = false;
            var activeKeys = _state.RunAttempts.Select(run => run.TaskKey)
                .Concat(_state.ReviewAttempts.Select(review => review.TaskKey))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var taskKey in taskKeys.Where(key => !Blank(key)))
                if (activeKeys.Contains(Normalize(taskKey)))
                    added |= _terminalTaskKeys.Add(Normalize(taskKey));
            if (added)
            {
                var now = _utcNow();
                foreach (var run in _state.RunAttempts.Where(run => _terminalTaskKeys.Contains(run.TaskKey)
                    && !Terminal(run.State)))
                {
                    run.State = AttemptLifecycleState.Superseded;
                    run.TerminalAt = now;
                    run.TerminalOutcome = "terminal-task-orphan";
                    run.TerminalReason = "Task entered a completed or archived lane before the run settled.";
                    _dirtyRecordIds.Add("r:" + run.AttemptId);
                }
                foreach (var review in _state.ReviewAttempts.Where(review => _terminalTaskKeys.Contains(review.TaskKey)
                    && !Terminal(review.State)))
                {
                    review.State = AttemptLifecycleState.Superseded;
                    review.Outcome = ReviewTerminalOutcome.Superseded;
                    review.TerminalAt = now;
                    review.TerminalReason = "Task entered a completed or archived lane before the review settled.";
                    _dirtyRecordIds.Add("v:" + review.AttemptId);
                }
                try
                {
                    PersistLocked(forceCompaction: true);
                }
                catch
                {
                    _terminalTaskKeys.Clear();
                    _terminalTaskKeys.UnionWith(priorTerminalTaskKeys);
                    throw;
                }
            }
        }
    }

    /// <summary>Materialize the current journal state before an offline import.</summary>
    public void CheckpointForMigration()
    {
        if (_path is null) return;
        lock (_gate)
        {
            if (_journalRecoveryIncomplete) RestoreAfterFailedWrite();
            _writer.WriteJson(_path, _state, JsonOptions);
            if (_useJournal) CheckpointJournalFile();
            // The checkpoint has the same records as the last durable delta.
        }
    }

    /// <summary>
    /// UTC time a ReviewAttempt was most recently claimed by an executor, not
    /// counting claims the server deferred before delivery. In-memory only.
    /// </summary>
    public DateTime? LastReviewClaimAtUtc
    {
        get { lock (_gate) return LastReviewClaimLocked(); }
    }

    public AttemptWriteResult AcquireRun(
        string taskKey,
        string repositoryId,
        string? sourceAttemptId,
        string executorId,
        string hostId,
        int? requestedTtlSeconds,
        string idempotencyKey,
        string? executorDisplayName = null,
        string? backendName = null,
        int processId = 0,
        string? clientId = null,
        string? leaseInstanceId = null,
        string? briefVersion = null,
        RunnerProcessInventory? inventory = null,
        string? signInPool = null,
        ProviderLeaseUse? providerUse = null,
        SelectionRoute? admittedRoute = null,
        AgentStudio.TaskServer.Contracts.SessionRouteOrigin? routeOrigin = null)
    {
        if (Blank(taskKey) || Blank(repositoryId) || Blank(executorId) || Blank(hostId) || Blank(idempotencyKey))
            return InvalidRun("TaskKey, RepositoryId, ExecutorId, HostId, and IdempotencyKey are required.");

        var claudeLimit = ClaudeLimit(providerUse);
        // A new lease supersedes the reviewed delivery, so it is ordered against
        // a review-driven publication the same way successor review creation is
        // (AGT-3091): strictly before (the push is refused) or after.
        lock (ContinuationGate(taskKey))
        lock (_gate)
        {
            var deliveryKey = DeliveryKey("acquire", idempotencyKey);
            var duplicate = FindIdempotentRun(taskKey, deliveryKey);
            if (duplicate is not null)
                return ClassifyRunAcquireReplay(duplicate, executorId);

            var now = _utcNow();
            var current = CurrentRun(taskKey);
            if (current is { CompletionPending: true }
                || (current is { State: AttemptLifecycleState.Leased, Lease: not null }
                    && current.Lease.ExpiresAt > now))
            {
                return new AttemptWriteResult(
                    AttemptWriteStatus.InvalidState,
                    current.AttemptId,
                    current.CompletionPending
                        ? "The current attempt owns pending completion."
                        : $"Task '{Normalize(taskKey)}' is leased by '{current.Lease!.ExecutorId}' until {current.Lease.ExpiresAt:o}.",
                    RunAttempt: ToDto(current));
            }
            if (providerUse is not null && ClaudeRefusalLocked(providerUse, claudeLimit, now) is { } claudeRefusal)
                return new AttemptWriteResult(
                    AttemptWriteStatus.ClaudeParallelCap, string.Empty, claudeRefusal);

            if (current is not null && !Terminal(current.State))
            {
                current.State = AttemptLifecycleState.Superseded;
                current.TerminalAt = now;
                current.TerminalOutcome = "superseded";
                current.TerminalReason = current.AuthorityEpoch != _state.AuthorityEpoch
                    ? "draining authority epoch lease expired and a new executor took authority"
                    : "lease expired and a new executor took authority";
            }

            var fence = NextFenceLocked(taskKey);
            var attempt = new RunAttemptRecord
            {
                AttemptId = NewId("run"),
                TaskKey = Normalize(taskKey),
                RepositoryId = Normalize(repositoryId),
                SourceAttemptId = NormalizeNull(sourceAttemptId),
                State = AttemptLifecycleState.Leased,
                LastFence = fence,
                AuthorityEpoch = _state.AuthorityEpoch,
                BriefVersion = NormalizeNull(briefVersion),
                AdmittedRoute = admittedRoute,
                RouteOrigin = routeOrigin,
                CreatedAt = now,
                Lease = NewLease(executorId, hostId, fence, requestedTtlSeconds, now,
                    executorDisplayName, backendName, processId, clientId, leaseInstanceId, inventory,
                    signInPool, providerUse),
                IdempotencyKeys = [deliveryKey],
            };
            _state.RunAttempts.Add(attempt);
            _state.CurrentRunByTask[Normalize(taskKey)] = attempt.AttemptId;
            PersistLocked();
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, attempt.AttemptId, RunAttempt: ToDto(attempt));
        }
    }

    public long CurrentFence(string taskKey)
    {
        lock (_gate)
            return _state.LastFenceByTask.GetValueOrDefault(Normalize(taskKey));
    }

    /// <summary>
    /// Looks up a previously successful acquire delivery without requiring the
    /// caller to know which task the server selected. Daemon claim replay uses
    /// this before scanning Ready tasks, because the original card is already
    /// in Progress by then. This is read-only and can never mint authority.
    /// </summary>
    public AttemptWriteResult ReplayRunAcquire(string executorId, string idempotencyKey)
        => ReplayRunAcquire(executorId, idempotencyKey, out _);

    internal AttemptWriteResult ReplayRunAcquire(string executorId, string idempotencyKey,
        out SelectionRoute? admittedRoute)
    {
        admittedRoute = null;
        if (Blank(executorId) || Blank(idempotencyKey))
            return InvalidRun("ExecutorId and IdempotencyKey are required.");

        lock (_gate)
        {
            var deliveryKey = DeliveryKey("acquire", idempotencyKey);
            var matches = _state.RunAttempts
                .Where(run => run.IdempotencyKeys.Contains(deliveryKey)
                              && Same(run.Lease?.ExecutorId, executorId))
                .Take(2)
                .ToList();
            if (matches.Count == 0)
                return new AttemptWriteResult(AttemptWriteStatus.NotFound, string.Empty);
            if (matches.Count > 1)
                return InvalidRun("The acquire idempotency key is ambiguous for this executor.");

            var replay = ClassifyRunAcquireReplay(matches[0], executorId);
            if (replay.Status == AttemptWriteStatus.Duplicate)
                admittedRoute = matches[0].AdmittedRoute;
            return replay;
        }
    }

    public AttemptWriteResult RenewRun(
        AttemptWriteReference write,
        string executorId,
        int? requestedTtlSeconds,
        string? leaseId = null,
        Func<string?>? beforeRenew = null,
        string? expectedTaskKey = null,
        bool finalizing = false,
        RunnerProcessInventory? inventory = null,
        RunCapacityWaitDto? capacityWait = null)
    {
        lock (_gate)
        {
            var replayed = FindRun(write.AttemptId);
            if (replayed is not null
                && replayed.IdempotencyKeys.Contains(DeliveryKey("renew", write.IdempotencyKey)))
            {
                var replay = ClassifyRunLeaseReplay(replayed, write, executorId, leaseId);
                if (replay.Status != AttemptWriteStatus.Duplicate) return replay;
                var replayRejection = beforeRenew?.Invoke();
                return replayRejection is null
                    ? replay
                    : new AttemptWriteResult(AttemptWriteStatus.Invalid, replayed.AttemptId,
                        replayRejection, RunAttempt: ToDto(replayed));
            }
            var validation = ValidateRunWriteLocked(
                write, executorId, recordIdempotency: false, idempotencyScope: "renew", leaseId: leaseId,
                expectedTaskKey: expectedTaskKey, allowExpired: finalizing);
            if (validation.Status != AttemptWriteStatus.Accepted) return validation;
            var run = FindRun(write.AttemptId)!;
            // A worker-start receipt must be durable before this heartbeat can
            // extend authority. Keep validation, receipt, and renewal ordered
            // under the same authority lock.
            var rejection = beforeRenew?.Invoke();
            if (rejection is not null)
                return new AttemptWriteResult(AttemptWriteStatus.Invalid, run.AttemptId,
                    rejection, RunAttempt: ToDto(run));
            var now = _utcNow();
            run.Lease!.ExpiresAt = now.Add(NormalizeTtl(requestedTtlSeconds));
            run.Lease.LastHeartbeat = now;
            if (inventory is not null) run.Lease.Inventory = inventory;
            run.Lease.CapacityWait = capacityWait;
            MarkCompletionPending(run, finalizing, now);
            run.IdempotencyKeys.Add(DeliveryKey("renew", write.IdempotencyKey));
            PersistLocked(branchRetentionFactsUnchanged: !finalizing);
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, run.AttemptId, RunAttempt: ToDto(run));
        }
    }

    public AttemptWriteResult ReleaseRun(
        AttemptWriteReference write,
        string executorId,
        string? leaseId = null,
        string? expectedTaskKey = null,
        Action? beforeActiveRelease = null)
    {
        lock (_gate)
        {
            var existing = FindRun(write.AttemptId);
            if (existing is not null && expectedTaskKey is not null && !Same(existing.TaskKey, expectedTaskKey))
                return new AttemptWriteResult(AttemptWriteStatus.SubjectMismatch, existing.AttemptId,
                    "RunAttempt does not belong to the requested task.", RunAttempt: ToDto(existing));
            var deliveryKey = DeliveryKey("release", write.IdempotencyKey);
            if (existing is not null && existing.IdempotencyKeys.Contains(deliveryKey))
            {
                var duplicateStatus = IsCurrentRun(existing)
                    ? AttemptWriteStatus.Duplicate
                    : AttemptWriteStatus.Superseded;
                return new AttemptWriteResult(duplicateStatus, existing.AttemptId, RunAttempt: ToDto(existing));
            }

            // Completion revokes authority through state, but the final cleanup
            // delivery is still acknowledged and the historical lease facts are
            // retained for audit and restart reconstruction.
            if (existing is not null && Terminal(existing.State))
            {
                if (!MatchesAttemptEpoch(write.AuthorityEpoch, existing.AuthorityEpoch))
                    return new AttemptWriteResult(AttemptWriteStatus.AuthorityEpochMismatch, existing.AttemptId, RunAttempt: ToDto(existing));
                if (!IsCurrentRun(existing) || existing.State == AttemptLifecycleState.Superseded)
                    return new AttemptWriteResult(AttemptWriteStatus.Superseded, existing.AttemptId, RunAttempt: ToDto(existing));
                if (write.Fence != existing.LastFence)
                    return new AttemptWriteResult(AttemptWriteStatus.StaleFence, existing.AttemptId, RunAttempt: ToDto(existing));
                if (existing.Lease is null || !Same(existing.Lease.ExecutorId, executorId))
                    return new AttemptWriteResult(AttemptWriteStatus.StaleFence, existing.AttemptId,
                        "Executor does not own this attempt's terminal cleanup.", RunAttempt: ToDto(existing));
                if (!Blank(leaseId) && !Same(existing.Lease.LeaseId, leaseId))
                    return new AttemptWriteResult(AttemptWriteStatus.StaleFence, existing.AttemptId,
                        "Lease ID does not own this attempt's terminal cleanup.", RunAttempt: ToDto(existing));

                existing.IdempotencyKeys.Add(deliveryKey);
                PersistLocked();
                return new AttemptWriteResult(AttemptWriteStatus.Accepted, existing.AttemptId, RunAttempt: ToDto(existing));
            }

            var validation = ValidateRunWriteLocked(
                write, executorId, recordIdempotency: false, idempotencyScope: "release", leaseId: leaseId);
            if (validation.Status != AttemptWriteStatus.Accepted) return validation;
            var run = FindRun(write.AttemptId)!;
            if (run.CompletionPending)
                return new AttemptWriteResult(AttemptWriteStatus.InvalidState, run.AttemptId,
                    "The current attempt owns pending completion.", RunAttempt: ToDto(run));
            beforeActiveRelease?.Invoke();
            run.IdempotencyKeys.Add(deliveryKey);
            if (!Terminal(run.State)) run.State = AttemptLifecycleState.Pending;
            PersistLocked();
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, run.AttemptId, RunAttempt: ToDto(run));
        }
    }

    public AttemptWriteResult AcceptRunWrite(AttemptWriteReference write)
        => ExecuteRunWrite(write, "write", expectedTaskKey: null, static () => { }, branchRetentionFactsUnchanged: true);

    public AttemptWriteResult RecordEvidenceDigest(AttemptWriteReference write, string digest)
    {
        if (Blank(digest)) return InvalidRun("Evidence digest is required.");
        return ExecuteRunWrite(
            write, "evidence", expectedTaskKey: null, static () => { }, digest, branchRetentionFactsUnchanged: true);
    }

    /// <summary>
    /// Validates one fenced delivery and performs its Task Server side effect
    /// inside the same authority critical section. The idempotency key is
    /// persisted after the side effect succeeds. Side effects that can become
    /// durable independently of the authority store must therefore deduplicate
    /// on this delivery identity as well; log ingestion embeds such a receipt
    /// in the same durable append. Only side effects that leave branch retention
    /// facts unchanged, such as a CLI log append, may preserve the retention version.
    /// </summary>
    public AttemptWriteResult ExecuteRunWrite(
        AttemptWriteReference write,
        string operation,
        string? expectedTaskKey,
        Action sideEffect,
        string? evidenceDigest = null,
        bool branchRetentionFactsUnchanged = false)
    {
        if (Blank(operation)) return InvalidRun("Write operation is required.");
        ArgumentNullException.ThrowIfNull(sideEffect);

        lock (_gate)
        {
            var result = ValidateRunWriteLocked(
                write,
                null,
                recordIdempotency: false,
                idempotencyScope: operation,
                expectedTaskKey: expectedTaskKey);
            if (result.Status != AttemptWriteStatus.Accepted) return result;

            sideEffect();
            var run = FindRun(write.AttemptId)!;
            run.IdempotencyKeys.Add(DeliveryKey(operation, write.IdempotencyKey));
            if (!Blank(evidenceDigest)
                && !run.EvidenceDigests.Contains(evidenceDigest!, StringComparer.Ordinal))
            {
                run.EvidenceDigests.Add(evidenceDigest!);
            }
            PersistLocked(branchRetentionFactsUnchanged: branchRetentionFactsUnchanged);
            return new AttemptWriteResult(
                AttemptWriteStatus.Accepted, run.AttemptId, RunAttempt: ToDto(run));
        }
    }

    private static void MarkCompletionPending(RunAttemptRecord run, bool pending, DateTime now)
    {
        if (!pending || run.CompletionPending) return;
        run.CompletionPending = true;
        run.CompletionPendingSince = now;
    }

    /// <summary>
    /// Message of the duplicate answer to a completion replay whose settle key
    /// is gone but whose facts match the recorded settlement (AGT-4790).
    /// </summary>
    internal const string SettleReplayRecovered =
        "The completion replay matches the recorded settlement; its settle key was trimmed before AGT-4774.";

    /// <summary>
    /// True when a completion replay is the settlement the attempt already
    /// recorded: the same current attempt, fence, epoch, lease, executor and
    /// task, the same outcome and result SHA, and the same result envelope. The
    /// completion must still wait for its receipt, or hold one the replay gets
    /// back; any difference keeps the write-authority refusal.
    /// </summary>
    private bool IsRecordedSettlementReplay(RunAttemptRecord run, SettleRunAttemptRequest request)
    {
        if (!request.RequiresCompletionReceipt || !(run.CompletionPending || run.CompletionReceipt is not null)
            || !IsCurrentRun(run)
            || run.State is not (AttemptLifecycleState.Completed or AttemptLifecycleState.Failed
                or AttemptLifecycleState.Cancelled)
            || run.Lease is null || Blank(request.ExecutorId) || Blank(request.LeaseId)
            || !Same(run.Lease.ExecutorId, request.ExecutorId) || !Same(run.Lease.LeaseId, request.LeaseId)
            || !MatchesAttemptEpoch(request.Write.AuthorityEpoch, run.AuthorityEpoch)
            || request.Write.Fence != run.LastFence
            || (request.ExpectedTaskKey is not null && !Same(run.TaskKey, request.ExpectedTaskKey))
            || !string.Equals(Normalize(request.Outcome).ToLowerInvariant(), run.TerminalOutcome, StringComparison.Ordinal)
            || !string.Equals(NormalizeNull(request.ResultSha)?.ToLowerInvariant(), run.ResultSha, StringComparison.Ordinal))
            return false;
        if (request.ResultEnvelope is null) return run.ResultEnvelope is null;
        try
        {
            return run.ResultEnvelopeDigest is not null && Same(
                AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Compute(request.ResultEnvelope),
                run.ResultEnvelopeDigest);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return false;
        }
    }

    internal void RecordRemoteCompletionReceipt(string attemptId, RemoteRunCompletionResponse response)
    {
        lock (_gate)
        {
            var run = FindRun(attemptId)!;
            RecordCompletionReceiptLocked(run, response);
        }
    }

    private void RecordCompletionReceiptLocked(RunAttemptRecord run, RemoteRunCompletionResponse response)
    {
        var attemptId = run.AttemptId;
        var previousReceipt = run.CompletionReceipt;
        var wasPending = run.CompletionPending;
        var pendingSince = run.CompletionPendingSince;
        SetCompletionReceipt(run, response);
        try
        {
            PersistLocked(flushJournalDirectory: true);
        }
        catch
        {
            // A failed write can leave the new receipt readable during
            // reload, even though the write never confirmed durability.
            var restored = FindRun(attemptId) ?? run;
            restored.CompletionReceipt = previousReceipt;
            restored.CompletionPending = wasPending;
            restored.CompletionPendingSince = pendingSince;
            _recordHashes.Remove("r:" + restored.AttemptId);
            _recordSnapshots.Remove("r:" + restored.AttemptId);
            throw;
        }
    }

    /// <summary>Current run attempts whose completion the server has not acknowledged (AGT-4790).</summary>
    internal IReadOnlyList<RunAttemptDto> PendingCompletions()
    {
        lock (_gate)
            return _state.RunAttempts
                .Where(run => run.CompletionPending && IsCurrentRun(run))
                .Select(ToDto)
                .ToList();
    }

    /// <summary>
    /// AGT-4790: settles a pending completion from the evidence the authority
    /// holds, decided by <see cref="PendingCompletionRecoveryPolicy"/> under the
    /// authority lock. A terminal attempt keeps its outcome, result and
    /// envelope and only gains the receipt <paramref name="receipt"/> builds.
    /// A leased attempt whose lease expired is closed without a result, and the
    /// fence advances so a late write of its holder is stale.
    /// </summary>
    internal PendingCompletionRecoveryResult RecoverPendingCompletion(
        string attemptId,
        TimeSpan minimumPendingAge,
        ResultRefObservation remote,
        Func<RunAttemptDto, RemoteRunCompletionResponse> receipt,
        string abandonedOutcome,
        string reason)
    {
        lock (_gate)
        {
            var run = FindRun(attemptId);
            if (run is null)
                return new PendingCompletionRecoveryResult(PendingCompletionRecoveryAction.Refuse,
                    PendingCompletionRecoveryCodes.NotFound, $"Run {attemptId} was not found.");
            var now = _utcNow();
            var decision = PendingCompletionRecoveryPolicy.Decide(
                ToDto(run), IsCurrentRun(run), now, minimumPendingAge, remote);
            switch (decision.Action)
            {
                case PendingCompletionRecoveryAction.Settle:
                {
                    var response = receipt(ToDto(run));
                    RecordCompletionReceiptLocked(run, response);
                    return new PendingCompletionRecoveryResult(decision.Action, decision.Code, decision.Message,
                        ToDto(run), response);
                }
                case PendingCompletionRecoveryAction.Abandon:
                {
                    var before = (run.State, run.TerminalAt, run.TerminalOutcome, run.TerminalReason,
                        run.CompletionPending, run.CompletionPendingSince);
                    var key = Normalize(run.TaskKey);
                    var hadFence = _state.LastFenceByTask.TryGetValue(key, out var fence);
                    run.State = AttemptLifecycleState.Superseded;
                    run.TerminalAt = now;
                    run.TerminalOutcome = abandonedOutcome;
                    run.TerminalReason = reason;
                    run.CompletionPending = false;
                    run.CompletionPendingSince = null;
                    NextFenceLocked(run.TaskKey);
                    try
                    {
                        PersistLocked(flushJournalDirectory: true);
                    }
                    catch
                    {
                        // As for a receipt: the reload after a failed write may
                        // read the unconfirmed change, so restore the prior facts.
                        var restored = FindRun(attemptId) ?? run;
                        (restored.State, restored.TerminalAt, restored.TerminalOutcome, restored.TerminalReason,
                            restored.CompletionPending, restored.CompletionPendingSince) = before;
                        if (hadFence) _state.LastFenceByTask[key] = fence;
                        else _state.LastFenceByTask.Remove(key);
                        _recordHashes.Remove("r:" + restored.AttemptId);
                        _recordSnapshots.Remove("r:" + restored.AttemptId);
                        throw;
                    }
                    return new PendingCompletionRecoveryResult(decision.Action, decision.Code, decision.Message,
                        ToDto(run));
                }
                default:
                    return new PendingCompletionRecoveryResult(decision.Action, decision.Code, decision.Message,
                        ToDto(run));
            }
        }
    }

    public AttemptWriteResult CreateReviewAttempt(CreateReviewAttemptRequest request)
    {
        if (Blank(request.TaskKey) || Blank(request.RepositoryId) || Blank(request.ExpectedResultSha)
            || Blank(request.SourceRunAttemptId) || Blank(request.TaskRequirementsHash)
            || Blank(request.ReviewPolicyHash) || Blank(request.IdempotencyKey))
            return new AttemptWriteResult(AttemptWriteStatus.Invalid, string.Empty, "Complete immutable ReviewSubject identity and IdempotencyKey are required.");

        AgentStudio.TaskServer.Contracts.ReviewPlanDto? sealedPlan;
        try
        {
            sealedPlan = SealReviewPlan(request.Plan, Normalize(request.ExpectedResultSha).ToLowerInvariant());
        }
        catch (ArgumentException exception)
        {
            return new AttemptWriteResult(AttemptWriteStatus.Invalid, string.Empty, exception.Message);
        }

        lock (ContinuationGate(request.TaskKey))
        lock (_gate)
        {
            var deliveryKey = DeliveryKey("create", request.IdempotencyKey);
            var duplicate = FindIdempotentReview(request.TaskKey, deliveryKey);
            if (duplicate is not null)
            {
                if (!IsCurrentReview(duplicate) || duplicate.State == AttemptLifecycleState.Superseded)
                    return new AttemptWriteResult(AttemptWriteStatus.Superseded, duplicate.AttemptId, ReviewAttempt: ToDto(duplicate));
                if (!KnownAttemptEpoch(duplicate.AuthorityEpoch))
                    return new AttemptWriteResult(AttemptWriteStatus.AuthorityEpochMismatch, duplicate.AttemptId, ReviewAttempt: ToDto(duplicate));
                return new AttemptWriteResult(AttemptWriteStatus.Duplicate, duplicate.AttemptId, ReviewAttempt: ToDto(duplicate));
            }

            if (request.ExpectedScheduledRetryAttemptId is { } predecessor
                && (CurrentReview(request.TaskKey) is not { PendingInfrastructureRetryAt: not null } scheduled
                    || !Same(scheduled.AttemptId, predecessor)))
                return new AttemptWriteResult(AttemptWriteStatus.Superseded, predecessor,
                    "The scheduled review retry no longer owns this delivery.");

            var run = FindRun(request.SourceRunAttemptId);
            var expectedSha = Normalize(request.ExpectedResultSha).ToLowerInvariant();
            if (run is null || run.State != AttemptLifecycleState.Completed
                || !Same(run.TaskKey, request.TaskKey)
                || !Same(run.RepositoryId, request.RepositoryId)
                || !Same(run.ResultSha, expectedSha))
            {
                return new AttemptWriteResult(
                    AttemptWriteStatus.SubjectMismatch,
                    string.Empty,
                    "ReviewAttempt source must be the completed RunAttempt for the same task, repository, and exact Result-SHA.");
            }
            if (!IsCurrentRun(run))
            {
                return new AttemptWriteResult(
                    AttemptWriteStatus.Superseded,
                    run.AttemptId,
                    "ReviewAttempt source is no longer the current RunAttempt for this task.",
                    RunAttempt: ToDto(run));
            }

            var current = CurrentReview(request.TaskKey);
            var recovery = current is not null && Same(run.AttemptId, current.SourceRunAttemptId)
                ? current.LeaseExpiryRecovery
                : null;
            if (current is not null && recovery is not null
                && (recovery.Held || !Terminal(current.State)
                    || !Blank(request.SourceReviewAttemptId) && !Same(request.SourceReviewAttemptId, current.AttemptId)))
                return new AttemptWriteResult(AttemptWriteStatus.InvalidState, current.AttemptId,
                    recovery.Held ? "The review lease recovery hold requires a new delivery."
                        : "The current review owns lease recovery for this delivery.",
                    ReviewAttempt: ToDto(current));

            ReviewAttemptRecord? sourceReview = null;
            if (!Blank(request.SourceReviewAttemptId))
            {
                sourceReview = FindReview(request.SourceReviewAttemptId!);
                if (sourceReview is null
                    || sourceReview.Outcome is not (ReviewTerminalOutcome.InfrastructureFailure or ReviewTerminalOutcome.Inconclusive or ReviewTerminalOutcome.Cancellation)
                    || !Same(sourceReview.Subject.ExpectedResultSha, expectedSha))
                {
                    return new AttemptWriteResult(AttemptWriteStatus.InvalidState, string.Empty,
                        "A review retry must link a terminal infrastructure, inconclusive, or cancelled ReviewAttempt for the same subject.");
                }
            }

            var now = _utcNow();
            var evidence = (request.EvidenceDigestInputs ?? [])
                .Select(Normalize)
                .Where(x => x.Length > 0)
                .Order(StringComparer.Ordinal)
                .ToList();
            var subjectId = SubjectId(request.RepositoryId, expectedSha, request.SourceRunAttemptId,
                request.TaskRequirementsHash, request.ReviewPolicyHash, evidence);
            if (sourceReview is not null && !Same(sourceReview.Subject.SubjectId, subjectId))
            {
                return new AttemptWriteResult(AttemptWriteStatus.SubjectMismatch, sourceReview.AttemptId,
                    "A review infrastructure retry must retain the exact immutable ReviewSubject identity.",
                    ReviewAttempt: ToDto(sourceReview));
            }
            ReviewSubjectRecord subject;
            if (sourceReview is null)
            {
                subject = new ReviewSubjectRecord
                {
                    SubjectId = subjectId,
                    RepositoryId = Normalize(request.RepositoryId),
                    ExpectedResultSha = expectedSha,
                    SourceRunAttemptId = run.AttemptId,
                    TaskRequirementsHash = Normalize(request.TaskRequirementsHash),
                    ReviewPolicyHash = Normalize(request.ReviewPolicyHash),
                    EvidenceDigestInputs = evidence,
                    RepositoryUrl = NormalizeNull(request.RepositoryUrl),
                    ResultRef = NormalizeNull(request.ResultRef),
                    CodingHostId = run.Lease?.HostId,
                    Plan = sealedPlan,
                    CreatedAt = now,
                };
            }
            else if (request.Plan is not null)
            {
                // AGT-W57: a retry carries a plan freshly built from the current
                // project settings, whatever the failure class was. Freezing the
                // plan per attempt kept a withdrawn review model in every retry.
                subject = CopySubjectWithPlan(sourceReview.Subject, sealedPlan);
            }
            else
            {
                subject = sourceReview.Subject;
            }

            if (current is not null && !Terminal(current.State))
            {
                current.State = AttemptLifecycleState.Superseded;
                current.Outcome = ReviewTerminalOutcome.Superseded;
                current.TerminalAt = now;
                current.TerminalReason = Same(current.Subject.SubjectId, subjectId)
                    ? "replaced by review retry"
                    : "a newer immutable result became current";
            }

            var attemptId = NewId("review");
            var attempt = new ReviewAttemptRecord
            {
                AttemptId = attemptId,
                TaskKey = Normalize(request.TaskKey),
                RepositoryId = Normalize(request.RepositoryId),
                SourceRunAttemptId = run.AttemptId,
                SourceReviewAttemptId = sourceReview?.AttemptId,
                Priority = sourceReview?.Priority
                    ?? _state.ReviewPrioritiesByTask.GetValueOrDefault(Normalize(request.TaskKey))
                    ?? "normal",
                Subject = subject,
                State = AttemptLifecycleState.Pending,
                AuthorityEpoch = _state.AuthorityEpoch,
                CreatedAt = now,
                IdempotencyKeys = [deliveryKey],
                LeaseExpiryRecovery = recovery is null ? null : recovery with
                {
                    AttemptChain = recovery.AttemptChain.Add(attemptId),
                    RetrySlotsSpent = recovery.RetrySlotsSpent
                        + (sourceReview is not null && ChargesReviewInfrastructureRetry(sourceReview) ? 1 : 0),
                },
            };
            _state.ReviewAttempts.Add(attempt);
            _state.CurrentReviewByTask[attempt.TaskKey] = attempt.AttemptId;
            _state.CurrentSubjectByTask[attempt.TaskKey] = subject;
            if (request.ExpectedScheduledRetryAttemptId is not null)
                ClearReviewInfrastructureRetryLocked(current!);
            PersistLocked();
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, attempt.AttemptId, ReviewAttempt: ToDto(attempt));
        }
    }

    public AttemptWriteResult RenewReview(AttemptWriteReference write, string executorId, int? requestedTtlSeconds,
        int? codexSteps = null, int? codexWaitingSteps = null)
    {
        lock (_gate)
        {
            var review = FindReview(write.AttemptId);
            if (review is null) return new AttemptWriteResult(AttemptWriteStatus.NotFound, write.AttemptId);
            var deliveryKey = DeliveryKey("renew", write.IdempotencyKey);
            if (review.IdempotencyKeys.Contains(deliveryKey))
                return ClassifyReviewLeaseReplay(review, executorId, write: write);
            var validation = ValidateReviewWriteLocked(write, "renew");
            if (validation.Status != AttemptWriteStatus.Accepted) return validation;
            if (!Same(review.Lease!.ExecutorId, executorId))
                return new AttemptWriteResult(AttemptWriteStatus.StaleFence, review.AttemptId,
                    "Executor does not own this ReviewAttempt lease.", ReviewAttempt: ToDto(review));

            var now = _utcNow();
            var requestedExpiry = now.Add(NormalizeTtl(requestedTtlSeconds));
            if (requestedExpiry > review.Lease.ExpiresAt)
                review.Lease.ExpiresAt = requestedExpiry;
            review.Lease.LastHeartbeat = now;
            review.Lease.LastSuccessfulReviewHeartbeatAt = now;
            review.Lease.CodexSteps = codexSteps;
            review.Lease.CodexWaitingSteps = codexWaitingSteps;
            review.IdempotencyKeys.Add(deliveryKey);
            PersistLocked(branchRetentionFactsUnchanged: true);
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, review.AttemptId, ReviewAttempt: ToDto(review));
        }
    }

    public AttemptWriteResult ClaimReview(
        string attemptId,
        string executorId,
        string hostId,
        int? requestedTtlSeconds,
        string idempotencyKey,
        string? instanceId = null)
    {
        if (Blank(attemptId) || Blank(executorId) || Blank(hostId) || Blank(idempotencyKey))
            return new AttemptWriteResult(
                AttemptWriteStatus.Invalid,
                Normalize(attemptId),
                "AttemptId, ExecutorId, HostId, and IdempotencyKey are required.");

        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is not null)
                return ClaimReviewLocked(review, executorId, hostId, requestedTtlSeconds, idempotencyKey, instanceId);
        }
        // A claim must never wait for the archive warmup. The live authority
        // has already answered whether this attempt can be claimed.
        var archived = FindArchivedReview(attemptId, allowBuild: false);
        return archived is null
            ? new AttemptWriteResult(AttemptWriteStatus.NotFound, Normalize(attemptId))
            : new AttemptWriteResult(AttemptWriteStatus.Superseded, archived.AttemptId,
                ReviewAttempt: archived);
    }

    private AttemptWriteResult ClaimReviewLocked(
        ReviewAttemptRecord review,
        string executorId,
        string hostId,
        int? requestedTtlSeconds,
        string idempotencyKey,
        string? instanceId,
        bool allowPlanReaderProbe = false)
    {
        if (_reviewRestartFences.Contains("*") || _reviewRestartFences.Contains(hostId))
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId,
                "Review host is drained for a service restart.", ReviewAttempt: ToDto(review));
        var deliveryKey = DeliveryKey("claim", idempotencyKey);
        if (review.IdempotencyKeys.Contains(deliveryKey))
        {
            var replay = ClassifyReviewLeaseReplay(review, executorId, claimDeliveryKey: deliveryKey);
            if (replay.Status == AttemptWriteStatus.Duplicate && review.Lease is { } lease
                && (!Same(lease.HostId, Normalize(hostId)) || !Same(lease.ClientId, NormalizeNull(instanceId))))
                return replay with { Status = AttemptWriteStatus.StaleFence };
            // A crash-restarted executor re-claims with the same identity and
            // therefore the same delivery key. Once the recorded lease is dead
            // there is no surviving authority to replay - this is a takeover
            // request, so fall through and mint a fresh lease instead of
            // bouncing the claim poll with LeaseExpired (which crash-looped
            // the review daemon: claim -> run -> lease dies -> 409 -> restart).
            if (replay.Status != AttemptWriteStatus.LeaseExpired)
                return replay;
            // BUT: if the dead lease was claimed with exactly this delivery
            // key, the claiming PROCESS is still alive (a restart changes the
            // instance id and thus the key) and its executor may still be
            // running - minting a fresh fence here would double-execute the
            // review and discard the first run as StaleFence. Keep answering
            // LeaseExpired; the daemon's in-flight dedup skips the re-claim.
            if (Same(review.CurrentClaimDeliveryKey, deliveryKey))
                return replay;
        }
        if (!IsCurrentReview(review) || Terminal(review.State))
            return new AttemptWriteResult(AttemptWriteStatus.Superseded, review.AttemptId, ReviewAttempt: ToDto(review));
        if (review.PlanReaderHold is not null && (!allowPlanReaderProbe || !IsReviewedDeliveryCurrentLocked(review)))
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId,
                "The Task Server review plan reader is on hold.", ReviewAttempt: ToDto(review));
        var now = _utcNow();
        if (!ReviewRecoveryEligible(review, now))
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId,
                "Review lease recovery is waiting for its backoff.", ReviewAttempt: ToDto(review));
        var deferredUntil = review.DeferredUntilFor(executorId);
        if (deferredUntil > now)
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId,
                $"Review claim deferred until {deferredUntil:O}.", ReviewAttempt: ToDto(review));
        if (review.Lease is { } live && live.ExpiresAt > now)
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId, $"ReviewAttempt is leased by '{live.ExecutorId}'.", ReviewAttempt: ToDto(review));

        var fence = NextFenceLocked(review.TaskKey);
        review.LastFence = fence;
        review.AuthorityEpoch = _state.AuthorityEpoch;
        review.State = AttemptLifecycleState.Leased;
        review.Lease = NewLease(
            executorId,
            hostId,
            fence,
            requestedTtlSeconds,
            now,
            clientId: NormalizeNull(instanceId));
        SetReviewLeaseIsolation(review, fence);
        review.CurrentClaimDeliveryKey = deliveryKey;
        review.IdempotencyKeys.Add(deliveryKey);
        PersistLocked();
        SettleReviewClaimsLocked();
        _deferrableReviewClaims[(review.AttemptId, fence)] = now;
        return new AttemptWriteResult(AttemptWriteStatus.Accepted, review.AttemptId, ReviewAttempt: ToDto(review));
    }

    /// <summary>
    /// Re-fences one ReviewAttempt for the executor that still owns its running
    /// detached review worker. This is the planned-restart path: the replacement
    /// daemon adopted a durable slot, proved the worker alive, and had its
    /// handed-off lease refused. The previous lease identity is the continuity
    /// proof, so authority moves between generations of one executor and never
    /// to a stranger. A superseded or terminal attempt is still refused - a
    /// deliberate supersede must not be undone by a restart.
    /// </summary>
    public AttemptWriteResult ReClaimReview(
        string attemptId,
        string executorId,
        string hostId,
        string instanceId,
        string previousLeaseId,
        long previousFence,
        int? requestedTtlSeconds,
        string idempotencyKey)
    {
        if (Blank(attemptId) || Blank(executorId) || Blank(hostId) || Blank(instanceId)
            || Blank(previousLeaseId) || previousFence <= 0 || Blank(idempotencyKey))
        {
            return new AttemptWriteResult(
                AttemptWriteStatus.Invalid,
                Normalize(attemptId),
                "AttemptId, ExecutorId, HostId, InstanceId, previous lease identity, and IdempotencyKey are required.");
        }

        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is null) return new AttemptWriteResult(AttemptWriteStatus.NotFound, Normalize(attemptId));
            if (_reviewRestartFences.Contains("*") || _reviewRestartFences.Contains(hostId))
                return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId,
                    "Review host is drained for a service restart.", ReviewAttempt: ToDto(review));
            var deliveryKey = DeliveryKey("reclaim", idempotencyKey);
            var payloadHash = ReviewReClaimPayloadHash(
                executorId,
                instanceId,
                previousLeaseId,
                previousFence,
                idempotencyKey,
                requestedTtlSeconds);
            var replay = FindReviewReClaimDelivery(review, idempotencyKey);
            if (replay is not null)
            {
                if (!string.Equals(replay.PayloadHash, payloadHash, StringComparison.Ordinal))
                {
                    return new AttemptWriteResult(
                        AttemptWriteStatus.InvalidState,
                        review.AttemptId,
                        "Review reclaim idempotency key is bound to a different payload.",
                        ReviewAttempt: ToDto(review));
                }

                return new AttemptWriteResult(
                    AttemptWriteStatus.Duplicate,
                    review.AttemptId,
                    ReviewAttempt: ResolveReceipt(replay));
            }
            if (!IsCurrentReview(review) || Terminal(review.State))
                return new AttemptWriteResult(AttemptWriteStatus.Superseded, review.AttemptId, ReviewAttempt: ToDto(review));
            if (review.Lease is not { } previous
                || !Same(previous.LeaseId, previousLeaseId)
                || review.LastFence != previousFence
                || !Same(previous.ExecutorId, executorId)
                || !Same(previous.HostId, hostId))
            {
                return new AttemptWriteResult(
                    AttemptWriteStatus.StaleFence,
                    review.AttemptId,
                    "ReviewAttempt authority does not match the handed-off review lease.",
                    ReviewAttempt: ToDto(review));
            }

            var now = _utcNow();
            // Nothing may take over an unexpired lease. The current instance
            // gets an idempotent answer; a different generation must keep
            // renewing or wait for expiry instead of invalidating live work.
            if (review.State == AttemptLifecycleState.Leased
                && previous.ExpiresAt > now)
            {
                return Same(previous.ClientId, instanceId)
                    ? new AttemptWriteResult(
                        AttemptWriteStatus.Duplicate,
                        review.AttemptId,
                        ReviewAttempt: ToDto(review))
                    : new AttemptWriteResult(
                        AttemptWriteStatus.InvalidState,
                        review.AttemptId,
                        "A different executor instance still holds an unexpired review lease.",
                        ReviewAttempt: ToDto(review));
            }

            var fence = NextFenceLocked(review.TaskKey);
            var isolation = ReviewLeaseIsolationFor(review, previous);
            review.LastFence = fence;
            review.AuthorityEpoch = _state.AuthorityEpoch;
            review.State = AttemptLifecycleState.Leased;
            review.Lease = NewLease(
                executorId,
                hostId,
                fence,
                requestedTtlSeconds,
                now,
                clientId: NormalizeNull(instanceId),
                providerUse: previous.ProviderUse);
            review.ResourceNamespace = isolation.ResourceNamespace;
            review.PortBase = isolation.PortBase;
            review.CurrentClaimDeliveryKey = deliveryKey;
            review.IdempotencyKeys.Add(deliveryKey);
            var response = ToDto(review);
            review.ReClaimDeliveries.Add(new ReviewReClaimDeliveryRecord
            {
                IdempotencyKey = Normalize(idempotencyKey),
                PayloadHash = payloadHash,
                ReviewAttempt = response,
                ResourceNamespace = isolation.ResourceNamespace,
                PortBase = isolation.PortBase,
            });
            PersistLocked();
            _logger.LogInformation(
                "review-attempt-re-claimed attempt={AttemptId} task={TaskKey} executor={ExecutorId} "
                + "instance={InstanceId} previousFence={PreviousFence} fence={Fence}",
                review.AttemptId,
                review.TaskKey,
                executorId,
                instanceId,
                previousFence,
                fence);
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, review.AttemptId, ReviewAttempt: response);
        }
    }

    /// <summary>
    /// Atomically selects the highest-priority current unleased ReviewAttempt and claims it.
    /// The versioned review plane uses this operation so selection and fencing
    /// cannot race across concurrent review executors.
    /// </summary>
    public AttemptWriteResult ClaimNextReview(
        string executorId,
        string hostId,
        string instanceId,
        int? requestedTtlSeconds,
        IReadOnlySet<string>? capabilities = null,
        IReadOnlySet<string>? heldTaskKeys = null,
        Func<ReviewAttemptDto, bool>? admission = null,
        IReadOnlyDictionary<string, ReviewClaimRepositoryFact>? repositoryFacts = null, bool routeAgentProviders = false)
    {
        if (Blank(executorId) || Blank(hostId) || Blank(instanceId))
            return new AttemptWriteResult(
                AttemptWriteStatus.Invalid,
                string.Empty,
                "ExecutorId, HostId, and InstanceId are required.");

        lock (_gate)
        {
            var now = _utcNow();
            // Bounded by the review-attempt count at entry: every iteration
            // either claims (returns) or settles exactly one stale-leased
            // attempt into a terminal state, so the "leased and expired" set
            // strictly shrinks and the loop cannot spin forever.
            var guard = _state.ReviewAttempts.Count + 1;
            while (guard-- > 0)
            {
                var candidate = _state.ReviewAttempts
                    .Where(review => IsCurrentReview(review) && !Terminal(review.State))
                    .Where(review => review.PlanReaderHold is null
                        || (admission is not null && IsReviewedDeliveryCurrentLocked(review)))
                    .Where(review => review.PlanFailure?.Waits(now) != true)
                    .Where(review => review.Lease is null || review.Lease.ExpiresAt <= now)
                    .Where(review => ReviewRecoveryEligible(review, now))
                    .Where(review => review.DeferredUntilFor(executorId).GetValueOrDefault() <= now)
                    // A subject whose source run carries no Result-Envelope cannot be
                    // materialized by any executor. Inside the terminalization grace it
                    // is not yet evidence of a pre-plane completion either (the
                    // completion ingest may still be in flight), so it is neither killed
                    // nor handed out - it waits for its envelope or for the grace to run
                    // out. Handing it out would burn a fenced attempt on a subject the
                    // executor provably cannot check out.
                    .Where(review => !IsUnmaterializableWithinGrace(review, now))
                    // AGT-W57: a card parked behind an open cause breaker keeps
                    // its pending attempt but is not handed out until released.
                    .Where(review => heldTaskKeys is null || !heldTaskKeys.Contains(review.TaskKey))
                    .Where(review => capabilities is null
                        || ((review.Subject.Plan is null
                                || AgentStudio.TaskServer.Contracts.ReviewLibraryStepPolicy.Supports(
                                    review.Subject.Plan, capabilities, routePending: routeAgentProviders))
                            // AGT-3077: a private repository needs this host's read
                            // credential. A plan-less attempt is judged from its
                            // project, so it is skipped here instead of being
                            // leased and deferred at the head of the queue.
                            && MissingRepositoryAccess(review, repositoryFacts, capabilities).Count == 0))
                    .Where(review => admission is null || admission(ToDto(review)))
                    .OrderByDescending(review => review.Priority == "urgent")
                    .ThenBy(review => review.CreatedAt)
                    .ThenBy(review => review.AttemptId)
                    .FirstOrDefault();
                if (candidate is null)
                    return new AttemptWriteResult(AttemptWriteStatus.NotFound, string.Empty);

                if (candidate.Lease is { } expiredLease && expiredLease.ExpiresAt <= now)
                {
                    if (candidate.PlanReaderHold is null)
                    {
                        RecoverExpiredReviewLeaseLocked(candidate, expiredLease, now);
                        continue;
                    }
                    ReleaseUndeliveredReviewClaimLocked(candidate);
                }

                _dirtyRecordIds.Add("v:" + candidate.AttemptId);
                return ClaimReviewLocked(
                    candidate,
                    executorId,
                    hostId,
                    requestedTtlSeconds,
                    $"v1-review-claim:{executorId}:{instanceId}:{candidate.AttemptId}",
                    instanceId, allowPlanReaderProbe: true);
            }
            return new AttemptWriteResult(AttemptWriteStatus.NotFound, string.Empty);
        }
    }

    /// <summary>
    /// AGT-2987: the claimable queue <see cref="ClaimNextReview"/> would have
    /// offered, restricted to attempts whose sealed plan requires capabilities
    /// the executor did not register. The claim endpoint turns a non-empty
    /// answer into the typed <c>unclaimable-plan-requirements</c> reason
    /// instead of a silent "nothing queued".
    /// </summary>
    public IReadOnlyList<AgentStudio.TaskServer.Contracts.ReviewUnclaimableAttemptDto> ListUnclaimableReviews(
        IReadOnlySet<string> capabilities,
        IReadOnlyDictionary<string, ReviewClaimRepositoryFact>? repositoryFacts = null)
        => ListReviewClaimRefusals(capabilities, repositoryFacts).Select(item => item.Refusal).ToArray();

    internal IReadOnlyList<(AgentStudio.TaskServer.Contracts.ReviewUnclaimableAttemptDto Refusal,
        AgentStudio.TaskServer.Contracts.ReviewPlanDto? Plan)> ListReviewClaimRefusals(
        IReadOnlySet<string> capabilities,
        IReadOnlyDictionary<string, ReviewClaimRepositoryFact>? repositoryFacts)
    {
        lock (_gate)
        {
            var now = _utcNow();
            return _state.ReviewAttempts
                .Where(review => IsCurrentReview(review) && !Terminal(review.State))
                .Where(review => review.Lease is null || review.Lease.ExpiresAt <= now)
                .Where(review => ReviewRecoveryEligible(review, now))
                .Where(review => !IsUnmaterializableWithinGrace(review, now))
                .Select(review => (Review: review, Missing: (IReadOnlyList<string>)(review.Subject.Plan is null
                        ? []
                        : AgentStudio.TaskServer.Contracts.ReviewLibraryStepPolicy
                            .MissingCapabilities(review.Subject.Plan, capabilities))
                    .Concat(MissingRepositoryAccess(review, repositoryFacts, capabilities))
                    .ToArray()))
                .Where(item => item.Missing.Count > 0)
                .OrderByDescending(item => item.Review.Priority == "urgent")
                .ThenBy(item => item.Review.CreatedAt)
                .ThenBy(item => item.Review.AttemptId)
                .Select(item => (new AgentStudio.TaskServer.Contracts.ReviewUnclaimableAttemptDto(
                    item.Review.AttemptId,
                    item.Review.TaskKey,
                    item.Review.CreatedAt,
                    item.Missing), item.Review.Subject.Plan))
                .ToArray();
        }
    }

    private static IReadOnlyList<string> MissingRepositoryAccess(
        ReviewAttemptRecord review,
        IReadOnlyDictionary<string, ReviewClaimRepositoryFact>? repositoryFacts,
        IReadOnlySet<string> capabilities)
        => ReviewClaimRepositoryAccessPolicy.MissingCapabilities(
            review.Subject.Plan,
            review.Subject.RepositoryUrl,
            repositoryFacts is not null && repositoryFacts.TryGetValue(review.TaskKey, out var fact) ? fact : null,
            capabilities);

    /// <summary>
    /// AGT-3077: task keys of every current, non-terminal ReviewAttempt - the
    /// tasks whose repository facts the claim endpoint resolves before it asks
    /// <see cref="ClaimNextReview"/> to select.
    /// </summary>
    public IReadOnlyList<string> ListOpenReviewTaskKeys()
    {
        lock (_gate)
        {
            return _state.ReviewAttempts
                .Where(review => IsCurrentReview(review) && !Terminal(review.State))
                .Select(review => review.TaskKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>
    /// AGT-2987: the facts the review-claim stagnation policy needs. The last
    /// claim is the later of the in-memory claim time and every persisted lease
    /// acquisition, so a backend restart does not restart the stagnation clock.
    /// </summary>
    public ReviewClaimActivity ReadReviewClaimActivity()
    {
        lock (_gate)
        {
            var now = _utcNow();
            var pending = _state.ReviewAttempts
                .Where(IsCurrentReview)
                .Where(review => review.State == AttemptLifecycleState.Pending
                    && review.PlanReaderHold is null
                    && ReviewRecoveryEligible(review, now))
                .OrderByDescending(review => review.Priority == "urgent")
                .ThenBy(review => review.CreatedAt)
                .ThenBy(review => review.AttemptId)
                .ToArray();
            DateTime? persistedClaim = _state.ReviewAttempts
                .Where(review => review.Lease is not null)
                .Select(review => (DateTime?)review.Lease!.AcquiredAt)
                .Max();
            var lastClaim = Later(LastReviewClaimLocked(), persistedClaim);
            var oldest = pending.FirstOrDefault();
            return new ReviewClaimActivity(
                pending.Length,
                oldest?.AttemptId,
                oldest?.TaskKey,
                pending.Length == 0 ? null : pending.Min(review => review.CreatedAt),
                lastClaim);
        }
    }

    private DateTime? LastReviewClaimLocked()
    {
        SettleReviewClaimsLocked();
        var last = _settledReviewClaimAtUtc;
        foreach (var claimedAt in _deferrableReviewClaims.Values)
            last = Later(last, claimedAt);
        return last;
    }

    /// <summary>
    /// Folds every tracked claim whose lease is no longer the live lease of its
    /// attempt into <see cref="_settledReviewClaimAtUtc"/>. Deferral removes its
    /// entry before clearing the lease, so only claims that reached an executor
    /// are folded here.
    /// </summary>
    private void SettleReviewClaimsLocked()
    {
        foreach (var ((attemptId, fence), claimedAt) in _deferrableReviewClaims.ToArray())
        {
            var review = FindReview(attemptId);
            if (review is { State: AttemptLifecycleState.Leased, Lease: { } lease } && lease.Fence == fence)
                continue;
            _deferrableReviewClaims.Remove((attemptId, fence));
            _settledReviewClaimAtUtc = Later(_settledReviewClaimAtUtc, claimedAt);
        }
    }

    private static DateTime? Later(DateTime? left, DateTime? right) =>
        left is null ? right : right is null || left >= right ? left : right;

    private static bool ReviewRecoveryEligible(ReviewAttemptRecord review, DateTime now)
        => review.LeaseExpiryRecovery?.NextEligibleAt is not { } eligibleAt || eligibleAt <= now;

    /// <summary>
    /// Settles an expired lease and records its recovery decision with the
    /// successor, if any, in one authority write. Caller must hold <see cref="_gate"/>.
    /// </summary>
    private void RecoverExpiredReviewLeaseLocked(
        ReviewAttemptRecord expired,
        AttemptLeaseRecord expiredLease,
        DateTime now)
    {
        var previous = expired.LeaseExpiryRecovery;
        var chain = previous is null ? ReviewInfrastructureChain(expired.AttemptId) : [];
        var retriesSpent = ReviewInfrastructureRetryCountLocked(expired);
        var delay = MonolithTransitionAdapter.ReviewLeaseRecoveryDelay(
            retriesSpent, ReviewInfrastructureRetryBudget,
            previous is not null || chain.Any(attempt => attempt.Classification == ReviewLeaseExpired),
            ReviewInfrastructureRetryBackoff);

        var successorId = delay is null ? null : NewId("review");
        var attemptIds = previous?.AttemptChain ?? chain.Select(attempt => attempt.AttemptId).ToImmutableArray();
        var recovery = new ReviewLeaseExpiryRecovery(
            expiredLease.ExecutorId, expiredLease.HostId,
            expiredLease.LastSuccessfulReviewHeartbeatAt
                ?? (expiredLease.LastHeartbeat > expiredLease.AcquiredAt ? expiredLease.LastHeartbeat : null),
            successorId is null ? attemptIds : attemptIds.Add(successorId),
            delay is { } wait ? now.Add(wait) : null,
            successorId is null ? "operator" : "review authority",
            retriesSpent + (successorId is null ? 0 : 1));

        _dirtyRecordIds.Add("v:" + expired.AttemptId);
        expired.State = AttemptLifecycleState.Failed;
        expired.Outcome = ReviewTerminalOutcome.InfrastructureFailure;
        expired.FailureClassification = ReviewLeaseExpired;
        expired.TerminalReason =
            $"Lease held by '{expiredLease.ExecutorId}' on '{expiredLease.HostId}' expired at "
            + $"{expiredLease.ExpiresAt:O} before a report was delivered. "
            + (successorId is null ? "The review infrastructure retry budget is exhausted."
                : $"Successor {successorId} is eligible at {recovery.NextEligibleAt:O}.");
        expired.TerminalAt = now;
        expired.LeaseExpiryRecovery = recovery;

        if (successorId is not null)
        {
            var successor = new ReviewAttemptRecord
            {
                AttemptId = successorId,
                TaskKey = expired.TaskKey,
                RepositoryId = expired.RepositoryId,
                SourceRunAttemptId = expired.SourceRunAttemptId,
                SourceReviewAttemptId = expired.AttemptId,
                Priority = expired.Priority,
                Subject = CopySubjectWithPlan(expired.Subject, plan: null),
                State = AttemptLifecycleState.Pending,
                AuthorityEpoch = _state.AuthorityEpoch,
                CreatedAt = now,
                LeaseExpiryRecovery = recovery,
            };
            _state.ReviewAttempts.Add(successor);
            _state.CurrentReviewByTask[successor.TaskKey] = successor.AttemptId;
            _state.CurrentSubjectByTask[successor.TaskKey] = successor.Subject;
        }

        PersistLocked();
        _logger.LogInformation(
            "review-attempt-lease-expired-recovery attempt={AttemptId} successor={SuccessorId} "
            + "task={TaskKey} executor={ExecutorId} eligibleAt={NextEligibleAt} owner={Owner}",
            expired.AttemptId, successorId, expired.TaskKey, expiredLease.ExecutorId,
            recovery.NextEligibleAt, recovery.Owner);
    }

    /// <summary>
    /// Relinquishes a review lease that was selected internally but must not be
    /// handed to the executor, for example when quota admission says to wait.
    /// The fence remains consumed, while the undelivered claim key is removed
    /// so the same executor instance can claim the attempt after recovery.
    /// </summary>
    public bool DeferReviewClaim(string attemptId, string executorId, string instanceId,
        long? fence = null, string? planError = null)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is null
                || review.State != AttemptLifecycleState.Leased
                || review.Lease is null
                || !Same(review.Lease.ExecutorId, executorId)
                || !Same(review.Lease.ClientId, instanceId)
                || (fence.HasValue && review.Lease.Fence != fence))
            {
                return false;
            }

            if (!Blank(review.CurrentClaimDeliveryKey))
                review.IdempotencyKeys.Remove(review.CurrentClaimDeliveryKey!);
            var now = _utcNow();
            var claim = (review.AttemptId, review.Lease.Fence);
            if (planError is null)
            {
                review.ExecutorDeferrals.RemoveAll(entry => entry.Until <= now);
                review.ExecutorDeferrals.Add(new(review.Lease.ExecutorId, now.AddMinutes(1)));
                review.ClaimDeferredUntil = now.AddSeconds(5);
            }
            else
            {
                review.PlanFailure = NextPlanFailure(review.PlanFailure, planError, ReviewPlanFailure.HandOutStage);
            }
            review.CurrentClaimDeliveryKey = null;
            review.Lease = null;
            review.State = AttemptLifecycleState.Pending;
            PersistLocked();
            _deferrableReviewClaims.Remove(claim);
            return true;
        }
    }

    /// <summary>
    /// Revokes every non-terminal ReviewAttempt whose owning task is no longer
    /// eligible for Remote Review. The resolver returns <c>null</c> for an
    /// eligible task and a durable terminal reason for a task that must be
    /// rejected. A single authority-store write covers the whole sweep.
    /// </summary>
    public IReadOnlyList<ReviewAttemptDto> SupersedeOpenReviewAttempts(
        Func<string, string?> rejectionReason)
    {
        ArgumentNullException.ThrowIfNull(rejectionReason);

        lock (_gate)
        {
            var now = _utcNow();
            var changed = new List<ReviewAttemptRecord>();
            foreach (var review in _state.ReviewAttempts.Where(review => !Terminal(review.State)))
            {
                var reason = NormalizeNull(rejectionReason(review.TaskKey));
                if (reason is null)
                    continue;

                review.State = AttemptLifecycleState.Superseded;
                review.Outcome = ReviewTerminalOutcome.Superseded;
                review.TerminalAt = now;
                review.TerminalReason = reason;
                _dirtyRecordIds.Add("v:" + review.AttemptId);
                changed.Add(review);
            }

            if (changed.Count == 0)
                return [];

            PersistLocked();
            foreach (var review in changed)
            {
                _logger.LogInformation(
                    "review-attempt-superseded attempt={AttemptId} task={TaskKey} reason={Reason}",
                    review.AttemptId,
                    review.TaskKey,
                    review.TerminalReason);
            }
            return changed.Select(ToDto).ToList();
        }
    }

    /// <summary>
    /// True while a ReviewAttempt has no materializable subject (its source run
    /// carries no Result-Envelope) but is still young enough that the missing
    /// envelope may simply be an in-flight completion ingest. Caller must hold
    /// <see cref="_gate"/>.
    /// </summary>
    private bool IsUnmaterializableWithinGrace(ReviewAttemptRecord review, DateTime now)
        => FindRun(review.SourceRunAttemptId)?.ResultEnvelope is null
           && now - review.CreatedAt < LegacyEnvelopeTerminalizeGrace;

    /// <summary>
    /// Returns whether another infrastructure retry may be created for the
    /// immutable subject owned by <paramref name="attemptId"/>. The initial
    /// ReviewAttempt is not a retry; at most two linked retry attempts may be
    /// scheduled after it.
    /// </summary>
    public bool HasReviewInfrastructureRetryBudget(string attemptId)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            return review is not null && review.LeaseExpiryRecovery is not { Held: true }
                && NextReviewInfrastructureRetryNumberLocked(review) is not null;
        }
    }

    /// <summary>
    /// Applies a review continuation only while the settled review is its task's
    /// current generation. Successor creation takes the same per-task gate, so
    /// it is ordered strictly before (the effect is refused) or after (the
    /// effect applied while current) - never in between. <paramref name="apply"/>
    /// runs outside the global authority gate, so its I/O stalls only a
    /// successor for the same task. The lease-expiry successor needs no gate: it
    /// replaces only a non-terminal review, which never has a continuation.
    /// </summary>
    public bool TryApplyForCurrentReview(string attemptId, Action apply)
        => TryApplyForCurrentReview(attemptId, apply, requireReviewedDelivery: false);

    /// <summary>
    /// The publication fence of a review-driven integration (AGT-3091). Like
    /// <see cref="TryApplyForCurrentReview(string, Action)"/>, and the reviewed
    /// delivery must also still be the task's current settled RunAttempt
    /// (<see cref="IsReviewedDeliveryCurrent"/>). A concern or finding reissue
    /// creates no new review generation, only a new RunAttempt;
    /// <see cref="AcquireRun"/> takes the same per-task gate, so a new lease is
    /// ordered strictly before (the push is refused) or after the push enqueue.
    /// </summary>
    public bool TryApplyForCurrentReviewedDelivery(string attemptId, Action apply)
        => TryApplyForCurrentReview(attemptId, apply, requireReviewedDelivery: true);

    private bool TryApplyForCurrentReview(string attemptId, Action apply, bool requireReviewedDelivery)
    {
        string taskKey;
        lock (_gate)
        {
            if (FindReview(attemptId) is not { } review) return false;
            taskKey = review.TaskKey;
        }
        lock (ContinuationGate(taskKey))
        {
            lock (_gate)
            {
                var review = FindReview(attemptId);
                if (review is null || !IsCurrentReview(review) || !Terminal(review.State)) return false;
                if (requireReviewedDelivery && !IsReviewedDeliveryCurrentLocked(review)) return false;
            }
            apply();
            return true;
        }
    }

    /// <summary>
    /// True while the delivery a ReviewAttempt reviewed is still the task's
    /// current settled RunAttempt: the review's source RunAttempt is current,
    /// <see cref="AttemptLifecycleState.Completed"/>, and its Result-SHA is the
    /// reviewed one. A reissued card leases a new RunAttempt without creating a
    /// new review generation, so only this tells the reviewed delivery from
    /// the work that replaced it (AGT-3091).
    /// </summary>
    public bool IsReviewedDeliveryCurrent(string reviewAttemptId)
    {
        lock (_gate)
            return FindReview(reviewAttemptId) is { } review && IsReviewedDeliveryCurrentLocked(review);
    }

    // Missing authority is common for legacy or externally owned reviews.
    // Only a known replacement proves that the queued generation lost ownership.
    internal bool HasSupersededReviewedDelivery(string taskKey, string reviewAttemptId, string resultSha)
    {
        lock (_gate)
            return FindReview(reviewAttemptId) is { } review && Same(taskKey, review.TaskKey)
                && Same(resultSha, review.Subject.ExpectedResultSha)
                && (review.State == AttemptLifecycleState.Superseded
                    || CurrentReview(review.TaskKey) is { } current && !Same(current.AttemptId, review.AttemptId)
                    || CurrentRun(review.TaskKey) is { } run && !Same(run.AttemptId, review.SourceRunAttemptId));
    }

    private bool IsReviewedDeliveryCurrentLocked(ReviewAttemptRecord review)
        => CurrentRun(review.TaskKey) is { State: AttemptLifecycleState.Completed } run
           && Same(run.AttemptId, review.SourceRunAttemptId)
           && Same(run.ResultSha, review.Subject.ExpectedResultSha);

    private object ContinuationGate(string taskKey)
        => _continuationGates.GetOrAdd(Normalize(taskKey), _ => new object());

    public bool HasScheduledReviewInfrastructureRetry(string attemptId)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            return review is not null && IsCurrentReview(review)
                   && review.PendingInfrastructureRetryAt is not null;
        }
    }

    /// <summary>
    /// Time since the scheduled infrastructure retry of the current
    /// <paramref name="attemptId"/> came due on the authority clock, negative
    /// while its backoff runs, or null when no retry is scheduled.
    /// </summary>
    public TimeSpan? ScheduledReviewInfrastructureRetryOverdue(string attemptId)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            return review is not null && IsCurrentReview(review)
                   && review.PendingInfrastructureRetryAt is { } dueAt
                   && review.PlanReaderHold is null
                ? _utcNow() - dueAt
                : null;
        }
    }

    /// <summary>
    /// Number of linked infrastructure retries already spent in the chain
    /// ending at <paramref name="review"/> (the review itself is not counted -
    /// only its <see cref="ReviewAttemptRecord.SourceReviewAttemptId"/>
    /// ancestors are). Caller must hold <see cref="_gate"/>.
    /// </summary>
    private int ReviewInfrastructureRetryCountLocked(ReviewAttemptRecord review)
    {
        if (review.LeaseExpiryRecovery is { } recovery)
            return recovery.RetrySlotsSpent;

        var retryCount = 0;
        var cursor = review;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            cursor.AttemptId,
        };
        while (!Blank(cursor.SourceReviewAttemptId)
               && retryCount < ReviewInfrastructureRetryBudget)
        {
            var source = FindReview(cursor.SourceReviewAttemptId!);
            if (source is null || !visited.Add(source.AttemptId))
            {
                retryCount++;
                break;
            }
            // Disk recovery waits for host admission, not the card's retry budget.
            if (ChargesReviewInfrastructureRetry(source))
                retryCount++;
            cursor = source;
        }
        return retryCount;
    }

    private static bool ChargesReviewInfrastructureRetry(ReviewAttemptRecord failed)
        => !Same(failed.FailureClassification, "DiskFull");

    private int? NextReviewInfrastructureRetryNumberLocked(ReviewAttemptRecord review)
    {
        // A terminal diagnosis vetoes a retry. An unmatched grade follows the
        // ordinary budget, including when a stored grade explicitly allowed retry.
        if (review.DiagnosisRetryAllowed == false) return null;
        if (!ChargesReviewInfrastructureRetry(review)) return 1;
        var retryCount = ReviewInfrastructureRetryCountLocked(review);
        return retryCount < ReviewInfrastructureRetryBudget ? retryCount + 1 : null;
    }

    /// <summary>
    /// Schedules the next linked infrastructure retry for the terminal,
    /// current, InfrastructureFailure <paramref name="attemptId"/> after its
    /// bounded backoff (<see cref="ReviewInfrastructureRetryBackoff"/>). Returns
    /// <c>InvalidState</c> when the attempt is not eligible (not current, not a
    /// terminal infrastructure failure, or its retry budget is already spent) -
    /// the caller keeps its own <see cref="HasReviewInfrastructureRetryBudget"/>
    /// gate, this is the second, authoritative check taken under the same lock
    /// as the schedule write.
    /// </summary>
    public ReviewInfrastructureRetryScheduleResult ScheduleReviewInfrastructureRetry(string attemptId, string? reason)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is null)
                return new ReviewInfrastructureRetryScheduleResult(AttemptWriteStatus.NotFound, attemptId);
            if (!IsCurrentReview(review)
                || review.State != AttemptLifecycleState.Failed
                || review.Outcome != ReviewTerminalOutcome.InfrastructureFailure
                || review.LeaseExpiryRecovery is { Held: true })
                return new ReviewInfrastructureRetryScheduleResult(
                    AttemptWriteStatus.InvalidState, attemptId, ReviewAttempt: ToDto(review));

            if (NextReviewInfrastructureRetryNumberLocked(review) is not { } retryNumber)
                return new ReviewInfrastructureRetryScheduleResult(
                    AttemptWriteStatus.InvalidState, attemptId,
                    "Review infrastructure retry budget is exhausted.", ToDto(review));

            var backoff = ReviewInfrastructureRetryBackoff[
                Math.Min(retryNumber, ReviewInfrastructureRetryBackoff.Count) - 1];
            var now = _utcNow();
            var dueAt = now.Add(backoff);
            var resolvedReason = Blank(reason)
                ? review.TerminalReason ?? review.FailureClassification ?? "review infrastructure failure"
                : reason!;

            if (review.PendingInfrastructureRetryAt is null) review.PlanFailure = null;
            review.PendingInfrastructureRetryAt = dueAt;
            review.PendingInfrastructureRetryNumber = retryNumber;
            review.PendingInfrastructureRetryReason = resolvedReason;
            PersistLocked();

            return new ReviewInfrastructureRetryScheduleResult(
                AttemptWriteStatus.Accepted,
                attemptId,
                ReviewAttempt: ToDto(review),
                RetryNumber: retryNumber,
                RetryBudget: ReviewInfrastructureRetryBudget,
                DueAtUtc: dueAt,
                Delay: backoff,
                Reason: resolvedReason);
        }
    }

    private ReviewPlanFailure NextPlanFailure(ReviewPlanFailure? prior, string reason,
        string stage = ReviewPlanFailure.PreparationStage)
        => ReviewPlanFailure.Next(prior, reason, _utcNow(), ReviewInfrastructureRetryBudget, ReviewInfrastructureRetryBackoff,
            stage);

    internal ReviewPlanFailure? PlanFailure(string attemptId)
    {
        lock (_gate) return FindReview(attemptId) is { } review ? review.PlanFailure : FindRun(attemptId)?.PlanFailure;
    }

    internal ReviewPlanFailure? DeferredPlanFailure(string attemptId)
        => PlanFailure(attemptId) is { } failure && failure.Waits(_utcNow()) ? failure : null;

    internal ReviewPlanFailure? RecordPlanFailure(string attemptId, string reason)
    {
        lock (_gate)
        {
            ReviewPlanFailure failure;
            if (FindReview(attemptId) is { } review && IsCurrentReview(review)
                && (review.State == AttemptLifecycleState.Pending || review.PendingInfrastructureRetryAt is not null))
            {
                if (review.PlanFailure?.Waits(_utcNow()) == true) return review.PlanFailure;
                failure = review.PlanFailure = NextPlanFailure(review.PlanFailure, reason);
                if (review.PendingInfrastructureRetryAt is not null && failure.RetryAtUtc is { } next)
                {
                    review.PendingInfrastructureRetryAt = next;
                    review.PendingInfrastructureRetryReason = reason;
                }
            }
            else if (FindRun(attemptId) is { } run && IsCurrentRun(run) && CurrentReview(run.TaskKey) is null)
            {
                if (run.PlanFailure?.Waits(_utcNow()) == true) return run.PlanFailure;
                failure = run.PlanFailure = NextPlanFailure(run.PlanFailure, reason);
            }
            else return null;
            PersistLocked();
            return failure;
        }
    }

    // Called inside the lane mutex, immediately before the synchronous lane write.
    // A replan, replacement attempt or cancelled schedule must win entirely before or after it.
    internal IDisposable? TryGuardExhaustedPlan(string attemptId, ReviewPlanFailure observed)
    {
        Monitor.Enter(_gate);
        try
        {
            var current = FindReview(attemptId) is { } review && IsCurrentReview(review)
                && IsReviewedDeliveryCurrentLocked(review)
                && (review.State == AttemptLifecycleState.Pending || review.PendingInfrastructureRetryAt is not null)
                ? review.PlanFailure
                : FindRun(attemptId) is { } run && IsCurrentRun(run) && CurrentReview(run.TaskKey) is null
                    ? run.PlanFailure : null;
            if (current is { RetryAtUtc: null } && ReferenceEquals(current, observed))
                return new PlanFailureGuard(_gate);
        }
        catch
        {
            Monitor.Exit(_gate);
            throw;
        }
        Monitor.Exit(_gate);
        return null;
    }

    private sealed class PlanFailureGuard(object gate) : IDisposable
    {
        public void Dispose() => Monitor.Exit(gate);
    }

    internal IReadOnlyList<ReviewAttemptDto> PendingReviewsWithExhaustedPlans()
    {
        lock (_gate) return _state.ReviewAttempts.Where(review => review.State == AttemptLifecycleState.Pending
            && review.PlanFailure is { RetryAtUtc: null } && IsCurrentReview(review)).Select(ToDto).ToArray();
    }

    /// <summary>
    /// Every current review attempt whose scheduled infrastructure retry is now
    /// due. A retry stops being due once its successor is created (the failed
    /// attempt is no longer current) or once <see cref="ClearScheduledReviewInfrastructureRetry"/>
    /// abandons it, so a tick can never fire the same due retry twice.
    /// </summary>
    public IReadOnlyList<ReviewInfrastructureRetryDue> DueReviewInfrastructureRetries()
        => ScheduledReviewInfrastructureRetries().Where(retry => retry.DueAtUtc <= _utcNow()).ToList();

    /// <summary>Current scheduled retries, including those still in backoff.</summary>
    public IReadOnlyList<ReviewInfrastructureRetryDue> ScheduledReviewInfrastructureRetries()
    {
        lock (_gate)
        {
            return _state.ReviewAttempts
                .Where(review => review.PendingInfrastructureRetryAt is not null)
                .Where(IsCurrentReview)
                .OrderBy(review => review.PendingInfrastructureRetryAt)
                .Select(review => new ReviewInfrastructureRetryDue(
                    review.AttemptId,
                    review.TaskKey,
                    review.PendingInfrastructureRetryNumber ?? 0,
                    ReviewInfrastructureRetryBudget,
                    review.PendingInfrastructureRetryReason ?? string.Empty,
                    review.PendingInfrastructureRetryAt!.Value))
                .ToList();
        }
    }

    /// <summary>
    /// Clears a scheduled retry without creating a successor - either because
    /// the successor was just created (it is no longer current, so it would
    /// never surface from <see cref="DueReviewInfrastructureRetries"/> again
    /// anyway) or because the owning card left Auto Review before the retry
    /// came due and the schedule is now moot.
    /// </summary>
    public void ClearScheduledReviewInfrastructureRetry(string attemptId)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is null) return;
            ClearReviewInfrastructureRetryLocked(review);
            PersistLocked();
        }
    }

    private static void ClearReviewInfrastructureRetryLocked(ReviewAttemptRecord review)
    {
        review.PendingInfrastructureRetryAt = null;
        review.PendingInfrastructureRetryNumber = null;
        review.PendingInfrastructureRetryReason = null;
    }

    /// <summary>
    /// When an earlier attempt in this retry chain last failed a checkout read
    /// on <paramref name="hostId"/>, or null when none did. A failed attempt
    /// without a terminal time cannot establish an ordering with a probe.
    /// </summary>
    internal DateTime? LastReviewCheckoutFailureOnHost(string attemptId, string hostId)
    {
        lock (_gate)
        {
            DateTime? last = null;
            var cursor = FindReview(attemptId);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (cursor?.SourceReviewAttemptId is { Length: > 0 } source && visited.Add(source))
            {
                cursor = FindReview(source);
                if (cursor is not null
                    && MonolithTransitionAdapter.ReviewCheckoutFailedOnHost(cursor.FailureClassification, cursor.Lease?.HostId, hostId))
                {
                    var failedAt = cursor.TerminalAt ?? DateTime.MaxValue;
                    if (last is null || failedAt > last) last = failedAt;
                }
            }
            return last;
        }
    }

    /// <summary>
    /// Returns the infrastructure retry chain that ends at
    /// <paramref name="attemptId"/>, oldest attempt first, with each attempt's
    /// terminal classification and reason. Retries are only ever linked after an
    /// infrastructure failure, so this is the evidence a repeat diagnosis needs
    /// (AGT-2220: four linked attempts, one identical cause, no named diagnosis).
    /// </summary>
    public IReadOnlyList<ReviewInfrastructureAttemptFact> ReviewInfrastructureChain(string attemptId)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is null) return [];

            var chain = new List<ReviewInfrastructureAttemptFact>();
            var cursor = review;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (cursor is not null && visited.Add(cursor.AttemptId))
            {
                chain.Insert(0, new ReviewInfrastructureAttemptFact(
                    cursor.AttemptId,
                    cursor.FailureClassification,
                    cursor.TerminalReason));
                cursor = Blank(cursor.SourceReviewAttemptId)
                    ? null
                    : FindReview(cursor.SourceReviewAttemptId!);
            }
            return chain;
        }
    }

    /// <summary>
    /// Terminalizes current ReviewSubjects created from pre-plane completions
    /// that have no immutable Result-Envelope. Returning every matching current
    /// record lets the claim endpoint retry a failed lane escalation without
    /// changing the terminal attempt a second time.
    /// </summary>
    public IReadOnlyList<ReviewAttemptDto> TerminalizeLegacyReviewSubjectsWithoutResultEnvelope()
    {
        lock (_gate)
        {
            var now = _utcNow();
            var changed = false;
            foreach (var review in _state.ReviewAttempts.Where(IsCurrentReview))
            {
                var run = FindRun(review.SourceRunAttemptId);
                if (run?.ResultEnvelope is not null)
                    continue;

                // Grace window: the claim poll races the completion ingest, and
                // during a runner rollout in-flight old-binary completions land
                // without an envelope. A fresh review must not be killed by the
                // very first poll; only reviews that stayed envelope-less past
                // the grace are terminal evidence of a pre-plane completion.
                if (now - review.CreatedAt < LegacyEnvelopeTerminalizeGrace)
                    continue;

                // Never kill a review an executor is actively holding. The live
                // lease is running work, and terminalizing under it would clear
                // the lease and flip the state while its fenced report is still
                // on the way - the executor would then lose to a Superseded /
                // fence mismatch instead of reporting its own outcome. The
                // terminalization is picked up once the lease has expired.
                if (review.Lease is { } lease && lease.ExpiresAt > now)
                    continue;

                if (!Terminal(review.State))
                {
                    review.State = AttemptLifecycleState.Failed;
                    review.Outcome = ReviewTerminalOutcome.InfrastructureFailure;
                    review.FailureClassification = "SnapshotUnavailable";
                    review.TerminalReason = UnmaterializableReviewSubjectReason;
                    review.TerminalAt = now;
                    review.Lease = null;
                    _dirtyRecordIds.Add("v:" + review.AttemptId);
                    changed = true;
                }
            }

            if (changed) PersistLocked();
            return _state.ReviewAttempts
                .Where(IsCurrentReview)
                .Where(review =>
                    review.State == AttemptLifecycleState.Failed
                    && review.Outcome == ReviewTerminalOutcome.InfrastructureFailure
                    && Same(review.FailureClassification, "SnapshotUnavailable")
                    && Same(review.TerminalReason, UnmaterializableReviewSubjectReason))
                .Select(ToDto)
                .ToList();
        }
    }

    /// <summary>
    /// Test seam: backdates a review's CreatedAt past the legacy-envelope
    /// terminalization grace so the terminalize path can be exercised without
    /// waiting out the real clock. Never called in production.
    /// </summary>
    internal void AgeReviewForTests(string reviewAttemptId, TimeSpan age)
    {
        lock (_gate)
        {
            var review = FindReview(reviewAttemptId)
                ?? throw new InvalidOperationException($"Unknown review '{reviewAttemptId}'.");
            review.CreatedAt -= age;
            PersistLocked();
        }
    }

    /// <summary>
    /// Test seam: backdates a RunAttempt's lease past its TTL so the
    /// "expired but never released" path (this backend's analogue of the
    /// standalone Task Server's <c>process-unknown</c> lease state) can be
    /// exercised without waiting out the real clock. Never called in
    /// production.
    /// </summary>
    internal void AgeRunLeaseForTests(string runAttemptId, TimeSpan age)
    {
        lock (_gate)
        {
            var run = FindRun(runAttemptId)
                ?? throw new InvalidOperationException($"Unknown run '{runAttemptId}'.");
            if (run.Lease is null)
                throw new InvalidOperationException($"Run '{runAttemptId}' has no lease.");
            run.Lease.ExpiresAt -= age;
            PersistLocked();
        }
    }

    public AttemptWriteResult SettleReview(SettleReviewAttemptRequest request)
    {
        lock (_gate)
        {
            var review = FindReview(request.Write.AttemptId);
            if (review is null) return new AttemptWriteResult(AttemptWriteStatus.NotFound, request.Write.AttemptId);
            var deliveryKey = DeliveryKey("settle", request.Write.IdempotencyKey);
            if (review.IdempotencyKeys.Contains(deliveryKey))
            {
                var delivered = review.Reports.LastOrDefault(report =>
                    DeliveryKey("settle", report.IdempotencyKey) == deliveryKey);
                if (delivered is not null
                    && (!Same(delivered.MaterializedResultSha, request.MaterializedResultSha)
                        || delivered.Outcome != request.Outcome
                        || !Same(delivered.FailureClassification, request.FailureClassification)
                        || !Same(delivered.Reason, request.Reason)))
                {
                    return new AttemptWriteResult(
                        AttemptWriteStatus.Invalid,
                        review.AttemptId,
                        "A review settlement idempotency key cannot be replayed with a different terminal payload.",
                        ReviewAttempt: ToDto(review));
                }
                var replayStatus = !MatchesAttemptEpoch(
                                       request.Write.AuthorityEpoch,
                                       review.AuthorityEpoch)
                    ? AttemptWriteStatus.AuthorityEpochMismatch
                    : !IsCurrentReview(review) || review.State == AttemptLifecycleState.Superseded
                        ? AttemptWriteStatus.Superseded
                        : request.Write.Fence != review.LastFence
                            ? AttemptWriteStatus.StaleFence
                            : AttemptWriteStatus.Duplicate;
                if (replayStatus == AttemptWriteStatus.Duplicate
                    && delivered?.AuthorityStatus == AttemptWriteStatus.SubjectMismatch)
                    return new AttemptWriteResult(AttemptWriteStatus.SubjectMismatch, review.AttemptId,
                        review.TerminalReason, ReviewAttempt: ToDto(review));
                return new AttemptWriteResult(replayStatus, review.AttemptId, ReviewAttempt: ToDto(review));
            }
            var validation = ValidateReviewWriteLocked(request.Write, "settle");
            if (validation.Status != AttemptWriteStatus.Accepted)
            {
                if (validation.Status == AttemptWriteStatus.Superseded)
                {
                    review.IdempotencyKeys.Add(deliveryKey);
                    review.Reports.Add(ToReport(request, validation.Status, _utcNow()));
                    PersistLocked();
                    return validation with { ReviewAttempt = ToDto(review) };
                }
                return validation;
            }

            review.IdempotencyKeys.Add(deliveryKey);
            review.TestedResultSha = Normalize(request.MaterializedResultSha).ToLowerInvariant();
            review.TerminalAt = _utcNow();
            if (!Same(review.TestedResultSha, review.Subject.ExpectedResultSha))
            {
                review.Reports.Add(ToReport(request, AttemptWriteStatus.SubjectMismatch, review.TerminalAt.Value));
                review.State = AttemptLifecycleState.Failed;
                review.Outcome = ReviewTerminalOutcome.InfrastructureFailure;
                review.FailureClassification = "immutable-result-mismatch";
                review.TerminalReason = $"Expected {review.Subject.ExpectedResultSha}, materialized {review.TestedResultSha}.";
                PersistLocked();
                return new AttemptWriteResult(AttemptWriteStatus.SubjectMismatch, review.AttemptId,
                    review.TerminalReason, ReviewAttempt: ToDto(review));
            }

            review.Reports.Add(ToReport(request, AttemptWriteStatus.Accepted, review.TerminalAt.Value));
            review.Outcome = request.Outcome;
            review.FailureClassification = NormalizeNull(request.FailureClassification);
            review.TerminalReason = NormalizeNull(request.Reason);
            review.DiagnosisRetryAllowed = request.DiagnosisRetryAllowed;
            review.State = request.Outcome switch
            {
                ReviewTerminalOutcome.Pass => AttemptLifecycleState.Completed,
                // AGT-2819: the review itself completed and found nothing against
                // the card; the defect it reports belongs to the integration
                // branch, so the attempt is Completed, not Failed.
                ReviewTerminalOutcome.IntegrationBranchDefect => AttemptLifecycleState.Completed,
                ReviewTerminalOutcome.DeliveryPredatesReviewPlan => AttemptLifecycleState.Completed,
                ReviewTerminalOutcome.Cancellation => AttemptLifecycleState.Cancelled,
                ReviewTerminalOutcome.Superseded => AttemptLifecycleState.Superseded,
                _ => AttemptLifecycleState.Failed,
            };
            if (request.Outcome is not (ReviewTerminalOutcome.InfrastructureFailure
                or ReviewTerminalOutcome.Inconclusive or ReviewTerminalOutcome.Cancellation))
            {
                _state.ReviewPrioritiesByTask.Remove(review.TaskKey);
                review.Priority = "normal";
            }
            PersistLocked();
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, review.AttemptId, ReviewAttempt: ToDto(review));
        }
    }

    /// <summary>
    /// Starts a new claim generation without revoking already leased attempts.
    /// Existing leases keep their own epoch and drain through renewal and
    /// settlement. Every lease minted after this call uses the new epoch.
    /// </summary>
    public long RotateAuthorityEpoch(string reason)
    {
        lock (_gate)
        {
            var previousEpoch = _state.AuthorityEpoch;
            _state.AuthorityEpoch++;
            var now = _utcNow();
            var drainingRuns = _state.RunAttempts.Count(run =>
                run.State == AttemptLifecycleState.Leased
                && run.Lease is { } lease
                && lease.ExpiresAt > now);
            var drainingReviews = _state.ReviewAttempts.Count(review =>
                review.State == AttemptLifecycleState.Leased
                && review.Lease is { } lease
                && lease.ExpiresAt > now);
            PersistLocked();
            _logger.LogWarning(
                "attempt-authority-epoch-rotated previousEpoch={PreviousEpoch} epoch={Epoch} drainingRuns={DrainingRuns} drainingReviews={DrainingReviews} reason={Reason}",
                previousEpoch,
                _state.AuthorityEpoch,
                drainingRuns,
                drainingReviews,
                reason);
            return _state.AuthorityEpoch;
        }
    }

    /// <summary>
    /// Re-opens the renewal window for exact fenced attempts reported during
    /// runner registration. Expiry alone is recoverable because the durable
    /// attempt, lease, fence, epoch, executor, host, and lease instance still
    /// have to match. A takeover or terminal transition changes at least one of
    /// those facts and therefore cannot be reversed by re-registration.
    /// </summary>
    public IReadOnlyList<AgentStudio.TaskServer.Contracts.RunnerAttemptAdoption> ReAdoptRunnerAttempts(
        string runnerId,
        string hostId,
        string instanceId,
        IReadOnlyList<AgentStudio.TaskServer.Contracts.RunnerActiveAttempt>? attempts,
        int requestedTtlSeconds)
    {
        if (attempts is null || attempts.Count == 0) return [];
        if (Blank(runnerId) || Blank(hostId) || Blank(instanceId))
            throw new ArgumentException("Runner, host, and instance ids are required for attempt re-adoption.");
        if (attempts.Count > 256)
            throw new ArgumentException("At most 256 active attempts may be reported during registration.");

        lock (_gate)
        {
            var now = _utcNow();
            var expiresAt = now.Add(NormalizeTtl(requestedTtlSeconds));
            var changed = false;
            var results = new List<AgentStudio.TaskServer.Contracts.RunnerAttemptAdoption>(attempts.Count);
            foreach (var reported in attempts)
            {
                AgentStudio.TaskServer.Contracts.RunnerAttemptAdoption result;
                if (Same(reported.Kind, AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Coding))
                {
                    result = ReAdoptRunLocked(reported, runnerId, hostId, expiresAt, now, out var adopted);
                    changed |= adopted;
                }
                else if (Same(reported.Kind, AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Review))
                {
                    result = ReAdoptReviewLocked(
                        reported, runnerId, hostId, instanceId, expiresAt, now, out var adopted);
                    changed |= adopted;
                }
                else
                {
                    result = Adoption(reported, "invalid", message: "Attempt kind must be coding or review.");
                }
                results.Add(result);
            }

            if (changed) PersistLocked();
            return results;
        }
    }

    /// <summary>
    /// AGT-2827: every current ReviewAttempt still queued (Pending, unclaimed) -
    /// the population a build-profile or pipeline-step edit must re-plan before
    /// an executor can claim a frozen, stale plan.
    /// </summary>
    public IReadOnlyList<ReviewAttemptDto> ListPendingReviewAttempts()
    {
        lock (_gate)
        {
            return _state.ReviewAttempts
                .Where(IsCurrentReview)
                .Where(review => review.State == AttemptLifecycleState.Pending)
                .Select(ToDto)
                .ToList();
        }
    }

    /// <summary>
    /// AGT-2827: rebuilds the Plan carried by a still-queued ReviewAttempt's
    /// subject. Guarded on <see cref="AttemptLifecycleState.Pending"/> under the
    /// same gate a claim uses, so a claim that wins a race with a concurrent
    /// re-plan keeps the plan its executor actually received - only a caller
    /// that observes the attempt still queued at write time can rewrite it.
    /// </summary>
    public AttemptWriteResult ReplanPendingReview(
        string attemptId,
        AgentStudio.TaskServer.Contracts.ReviewPlanDto plan)
        => ReplanPendingReview(attemptId, plan, observed: null, planReaderValidated: false);

    internal AttemptWriteResult ReplanPendingReview(
        ReviewAttemptDto observed, AgentStudio.TaskServer.Contracts.ReviewPlanDto plan,
        bool planReaderValidated = false)
        => ReplanPendingReview(observed.AttemptId, plan, observed, planReaderValidated);

    private AttemptWriteResult ReplanPendingReview(
        string attemptId, AgentStudio.TaskServer.Contracts.ReviewPlanDto plan, ReviewAttemptDto? observed,
        bool planReaderValidated)
    {
        ArgumentNullException.ThrowIfNull(plan);
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review is null)
                return new AttemptWriteResult(AttemptWriteStatus.NotFound, attemptId, "ReviewAttempt not found.");
            if (review.State != AttemptLifecycleState.Pending)
                return new AttemptWriteResult(
                    AttemptWriteStatus.InvalidState,
                    attemptId,
                    "ReviewAttempt is no longer queued; a claimed attempt keeps its frozen plan.",
                    ReviewAttempt: ToDto(review));
            if (review.PlanReaderHold is not null && !planReaderValidated)
                return new AttemptWriteResult(AttemptWriteStatus.InvalidState, attemptId,
                    "The Task Server review plan reader is on hold.", ReviewAttempt: ToDto(review));
            if (observed is not null && (!IsCurrentReview(review) || !IsReviewedDeliveryCurrentLocked(review)
                || review.LastFence != observed.LastFence || review.AuthorityEpoch != observed.AuthorityEpoch
                || review.PlanReaderHold != observed.PlanReaderHold
                || !ReferenceEquals(review.Subject.Plan, observed.Subject.Plan)))
                return new AttemptWriteResult(AttemptWriteStatus.InvalidState, attemptId,
                    "ReviewAttempt changed since capability inventory was observed.", ReviewAttempt: ToDto(review));

            AgentStudio.TaskServer.Contracts.ReviewPlanDto? sealedPlan;
            try
            {
                sealedPlan = SealReviewPlan(plan, review.Subject.ExpectedResultSha);
            }
            catch (ArgumentException exception)
            {
                return new AttemptWriteResult(AttemptWriteStatus.Invalid, attemptId,
                    exception.Message, ReviewAttempt: ToDto(review));
            }
            // AGT-4655: a rebuild that yields the plan the attempt already holds
            // is not a re-plan. It keeps the recorded plan failure, so a
            // per-poll skew rebuild or a project settings save that does not
            // touch this plan can no longer reset the hand-out hold and re-offer
            // the attempt; the caller records no re-planned event either.
            if (review.Subject.Plan is { } currentPlan
                && string.Equals(ReviewPlanDigest(currentPlan), ReviewPlanDigest(sealedPlan), StringComparison.Ordinal))
            {
                if (review.PlanReaderHold is not null)
                {
                    // Validation can resolve the reader hold without changing the plan.
                    review.PlanReaderHold = null;
                    PersistLocked();
                }
                return new AttemptWriteResult(AttemptWriteStatus.Duplicate, attemptId,
                    "The rebuilt plan has the digest of the current plan; the attempt keeps it.",
                    ReviewAttempt: ToDto(review));
            }

            try
            {
                review.Subject.Plan = sealedPlan;
                review.Subject.Digest = null;
                review.PlanReaderHold = null;
                review.PlanFailure = null;
                review.CapabilityBlockedSince = null;
                review.MissingCapabilities = null;
                if (_state.CurrentSubjectByTask.ContainsKey(review.TaskKey))
                    _state.CurrentSubjectByTask[review.TaskKey] = review.Subject;
            }
            catch (ArgumentException exception)
            {
                return new AttemptWriteResult(AttemptWriteStatus.Invalid, attemptId,
                    exception.Message, ReviewAttempt: ToDto(review));
            }
            PersistLocked();
            return new AttemptWriteResult(AttemptWriteStatus.Accepted, attemptId, ReviewAttempt: ToDto(review));
        }
    }

    public IReadOnlyList<ReviewAttemptDto> ListActiveReviewAttempts(bool includeExpired = false)
    {
        lock (_gate)
        {
            var now = _utcNow();
            return _state.ReviewAttempts
                .Where(IsCurrentReview)
                .Where(review =>
                    review.State == AttemptLifecycleState.Leased
                    && review.Lease is { } lease
                    && (includeExpired || lease.ExpiresAt > now))
                .Select(ToDto)
                .ToList();
        }
    }

    /// <summary>Claimed review work retained for release-drift operator attention.</summary>
    public IReadOnlyList<ReviewHostWork> ListReviewHostWork()
    {
        lock (_gate)
            return _state.ReviewAttempts
                .Where(review => review.Lease is not null)
                .Select(review => new ReviewHostWork(review.Lease!.ExecutorId,
                    review.Lease.HostId, review.TaskKey, review.Lease.AcquiredAt,
                    review.Reports.Count > 0 && review.State == AttemptLifecycleState.Completed,
                    review.Reports.LastOrDefault(report => report.AuthorityStatus == AttemptWriteStatus.Accepted)?.ReceivedAt))
                .ToArray();
    }

    /// <summary>
    /// AGT-3647: the run and review attempts one executor still holds under an
    /// unexpired lease. A deploy drain is complete when this is empty.
    /// </summary>
    public IReadOnlyList<ExecutorActiveAttempt> ListActiveAttemptsOfExecutor(string executorId)
    {
        lock (_gate)
        {
            var now = _utcNow();
            return ActiveExecutorLeases(now)
                .Where(attempt => string.Equals(attempt.Lease.ExecutorId, executorId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(attempt => attempt.Lease.AcquiredAt)
                .Select(attempt => new ExecutorActiveAttempt(attempt.Kind, attempt.Id, attempt.Key, attempt.Lease.AcquiredAt))
                .ToList();
        }
    }

    internal ExecutionLeaseObservation ReadExecutionLeases()
    {
        lock (_gate)
        {
            var now = _utcNow();
            var attempts = ActiveExecutorLeases(now)
                .OrderByDescending(attempt => attempt.Lease.AcquiredAt)
                .ThenBy(attempt => attempt.Id, StringComparer.Ordinal)
                .Take(ExecutionLeaseObservation.Limit + 1)
                .Select(attempt => new ExecutionAttemptLease(attempt.Kind, attempt.Id, null, null, attempt.Key,
                    attempt.Lease.ExecutorId, attempt.Lease.LeaseInstanceId, attempt.Lease.HostId,
                    attempt.Lease.AcquiredAt, attempt.Lease.ExpiresAt)).ToArray();
            return new(now, attempts.Take(ExecutionLeaseObservation.Limit).ToArray(),
                attempts.Length > ExecutionLeaseObservation.Limit);
        }
    }

    /// <summary>
    /// Coding leases reserve one place. Reviews report parallel Codex steps on renewal.
    /// </summary>
    internal IReadOnlyList<HostSignInLease> ListHostSignInLeases()
    {
        lock (_gate)
        {
            var now = _utcNow();
            bool Active(AttemptLifecycleState state, AttemptLeaseRecord? lease)
                => state == AttemptLifecycleState.Leased && lease is not null && lease.ExpiresAt > now;
            return _state.RunAttempts.Where(run => Active(run.State, run.Lease))
                .Select(run => new HostSignInLease(run.TaskKey, run.Lease!.ExecutorId, run.Lease.HostId,
                    run.Lease.AcquiredAt, run.Lease.SignInPool, WaitingForCapacity: run.Lease.CapacityWait is not null))
                .Concat(_state.ReviewAttempts.Where(review => Active(review.State, review.Lease))
                    .Select(review => new HostSignInLease(review.TaskKey, review.Lease!.ExecutorId, review.Lease.HostId,
                        review.Lease.AcquiredAt, CliTypes.Codex, ReviewPlaces: ReviewCodexPlaces(review),
                        WaitingReviewPlaces: review.Lease.CodexWaitingSteps ?? 0))
                    .Where(lease => lease.ReviewPlaces > 0))
                .ToArray();
        }
    }

    private static int ReviewCodexPlaces(ReviewAttemptRecord review)
    {
        if (review.Lease?.CodexSteps is { } count) return count;
        // An older worker or a lost observation leaves the plan as the only evidence.
        var planned = review.Subject.Plan?.Commands.Any(command =>
            AgentStudio.TaskServer.Contracts.ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && CliTypes.Normalize(command.CliType) == CliTypes.Codex);
        return planned == true ? 1 : 0;
    }

    private IEnumerable<(string Kind, string Id, string Key, AttemptLeaseRecord Lease)> ActiveExecutorLeases(DateTime now)
    {
        foreach (var run in _state.RunAttempts)
            if (run.State == AttemptLifecycleState.Leased && run.Lease is { } lease && lease.ExpiresAt > now)
                yield return ("coding", run.AttemptId, run.TaskKey, lease);
        // A superseded review can still run under its lease until it reports.
        foreach (var review in _state.ReviewAttempts)
            if (review.State == AttemptLifecycleState.Leased && review.Lease is { } lease && lease.ExpiresAt > now)
                yield return ("review", review.AttemptId, review.TaskKey, lease);
    }

    internal IReadOnlyList<ReviewAttemptDto> ListReviewAttemptsOwnedByExecutorHost(
        string executorId,
        string hostId)
    {
        lock (_gate)
        {
            return _state.ReviewAttempts
                .Where(review =>
                    review.State == AttemptLifecycleState.Leased
                    && review.Lease is { } lease
                    && Same(lease.ExecutorId, executorId)
                    && Same(lease.HostId, hostId))
                .Select(ToDto)
                .ToList();
        }
    }

    internal void RecordReviewDaemonRestart(
        string runnerId,
        string hostId,
        string instanceId,
        DateTime restartedAt,
        int reviewsLost,
        IReadOnlyList<AgentStudio.TaskServer.Contracts.ReviewRestartLostAttemptDto>? lostAttempts = null)
    {
        if (Blank(runnerId) || Blank(hostId) || Blank(instanceId) || reviewsLost < 0)
            throw new ArgumentException(
                "Runner, host, instance, and a non-negative lost-review count are required.");
        lock (_gate)
        {
            var key = Normalize(runnerId);
            var entry = new ReviewDaemonRestartHistoryRecord
            {
                HostId = Normalize(hostId),
                InstanceId = Normalize(instanceId),
                RestartedAt = restartedAt.ToUniversalTime(),
                ReviewsLost = reviewsLost,
                LostAttempts = (lostAttempts ?? [])
                    .Select(lost => new ReviewRestartLostAttemptRecord
                    {
                        AttemptId = lost.AttemptId,
                        TaskKey = lost.TaskKey,
                        Status = lost.Status,
                    })
                    .ToList(),
            };
            // AGT-3690: the newest restart still answers the snapshot, but an
            // earlier one that lost a review stays in the history instead of
            // being overwritten by the next clean restart.
            var history = (_state.ReviewDaemonRestarts.GetValueOrDefault(key)?.History ?? [])
                .Where(previous => !(Same(previous.InstanceId, entry.InstanceId)
                                     && previous.RestartedAt == entry.RestartedAt))
                .Prepend(entry)
                .Take(ReviewDaemonRestartHistoryLimit)
                .ToList();
            _state.ReviewDaemonRestarts[key] = new ReviewDaemonRestartRecord
            {
                RunnerId = key,
                HostId = entry.HostId,
                InstanceId = entry.InstanceId,
                RestartedAt = entry.RestartedAt,
                ReviewsLost = reviewsLost,
                History = history,
            };
            PersistLocked();
        }
    }

    /// <summary>
    /// AGT-3690: the restart history of one review runner identity, newest
    /// first. A record written before the history existed yields its single
    /// newest restart without lost-attempt detail.
    /// </summary>
    internal IReadOnlyList<AgentStudio.TaskServer.Contracts.ReviewDaemonRestartDto> ListReviewDaemonRestarts(
        string runnerId)
    {
        lock (_gate)
        {
            if (!_state.ReviewDaemonRestarts.TryGetValue(Normalize(runnerId), out var restart)) return [];
            var history = restart.History is { Count: > 0 }
                ? restart.History
                :
                [
                    new ReviewDaemonRestartHistoryRecord
                    {
                        HostId = restart.HostId,
                        InstanceId = restart.InstanceId,
                        RestartedAt = restart.RestartedAt,
                        ReviewsLost = restart.ReviewsLost,
                    },
                ];
            return history
                .Select(entry => new AgentStudio.TaskServer.Contracts.ReviewDaemonRestartDto(
                    entry.RestartedAt,
                    entry.HostId,
                    entry.InstanceId,
                    entry.ReviewsLost,
                    entry.LostAttempts
                        .Select(lost => new AgentStudio.TaskServer.Contracts.ReviewRestartLostAttemptDto(
                            lost.AttemptId, lost.TaskKey, lost.Status))
                        .ToList()))
                .ToList();
        }
    }

    internal ReviewDaemonRestartObservation? GetReviewDaemonRestart(
        string runnerId,
        string instanceId)
    {
        lock (_gate)
        {
            if (!_state.ReviewDaemonRestarts.TryGetValue(Normalize(runnerId), out var restart)
                || !Same(restart.InstanceId, instanceId))
            {
                return null;
            }
            return new ReviewDaemonRestartObservation(
                restart.RunnerId,
                restart.HostId,
                restart.InstanceId,
                restart.RestartedAt,
                restart.ReviewsLost);
        }
    }

    internal ReviewLeaseIsolation? GetReviewLeaseIsolation(
        string attemptId,
        string leaseId)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            if (review?.Lease is not { } lease
                || !Same(lease.LeaseId, leaseId))
            {
                return null;
            }

            return ValidReviewLeaseIsolation(review)
                ? new ReviewLeaseIsolation(review.ResourceNamespace!, review.PortBase)
                : null;
        }
    }

    /// <summary>
    /// Looks up the immutable response for an already committed review
    /// reclaim. Callers may use an exact replay before checking whether the
    /// request's daemon generation is still the registered one. A missing
    /// delivery grants no authority and must continue through normal current
    /// instance validation before any mutation is attempted.
    /// </summary>
    internal ReviewReClaimReplayLookup LookupReviewReClaimReplay(
        string attemptId,
        string executorId,
        string instanceId,
        string previousLeaseId,
        long previousFence,
        string idempotencyKey,
        int? requestedTtlSeconds)
    {
        lock (_gate)
        {
            var review = FindReview(attemptId);
            var delivery = review is null
                ? null
                : FindReviewReClaimDelivery(review, idempotencyKey);
            if (delivery is null)
                return new ReviewReClaimReplayLookup(ReviewReClaimReplayStatus.Missing);

            var payloadHash = ReviewReClaimPayloadHash(
                executorId,
                instanceId,
                previousLeaseId,
                previousFence,
                idempotencyKey,
                requestedTtlSeconds);
            if (!string.Equals(delivery.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                return new ReviewReClaimReplayLookup(
                    ReviewReClaimReplayStatus.Conflict,
                    Message: "Review reclaim idempotency key is bound to a different payload.");
            }

            var replayedAttempt = ResolveReceipt(delivery);
            if (replayedAttempt is null
                || Blank(delivery.ResourceNamespace)
                || delivery.PortBase <= 0
                || delivery.PortBase > ushort.MaxValue - 7)
            {
                return new ReviewReClaimReplayLookup(
                    ReviewReClaimReplayStatus.Conflict,
                    Message: "Review reclaim delivery has no complete durable response.");
            }

            return new ReviewReClaimReplayLookup(
                ReviewReClaimReplayStatus.Replayed,
                replayedAttempt,
                new ReviewLeaseIsolation(delivery.ResourceNamespace, delivery.PortBase));
        }
    }

    public RunAttemptDto? GetRun(string attemptId)
    {
        lock (_gate)
            if (FindRun(attemptId) is { } run) return ToDto(run);
        return FindArchivedRun(attemptId);
    }

    private AgentStudio.TaskServer.Contracts.RunnerAttemptAdoption ReAdoptRunLocked(
        AgentStudio.TaskServer.Contracts.RunnerActiveAttempt reported,
        string runnerId,
        string hostId,
        DateTime expiresAt,
        DateTime now,
        out bool adopted)
    {
        adopted = false;
        var run = FindRun(reported.AttemptId);
        if (run is null) return Adoption(reported, "not-found", message: "RunAttempt was not found.");
        if (!IsCurrentRun(run) || run.State == AttemptLifecycleState.Superseded)
            return Adoption(reported, "superseded", message: "RunAttempt is no longer current.");
        if (run.State != AttemptLifecycleState.Leased || run.Lease is null)
            return Adoption(reported, "invalid-state", message: $"RunAttempt is {run.State}.");
        if (!Same(run.TaskKey, reported.TaskKey)
            || !Same(run.Lease.ExecutorId, runnerId)
            || !Same(run.Lease.HostId, hostId)
            || !Same(run.Lease.LeaseId, reported.LeaseId)
            || run.LastFence != reported.Fence
            || run.AuthorityEpoch != reported.AuthorityEpoch
            || !Same(run.Lease.LeaseInstanceId, reported.LeaseInstanceId))
        {
            return Adoption(reported, "stale-authority", message: "RunAttempt authority does not match the durable server record.");
        }

        run.Lease.ExpiresAt = expiresAt;
        run.Lease.LastHeartbeat = now;
        adopted = true;
        return Adoption(reported, "adopted", expiresAt);
    }

    private AgentStudio.TaskServer.Contracts.RunnerAttemptAdoption ReAdoptReviewLocked(
        AgentStudio.TaskServer.Contracts.RunnerActiveAttempt reported,
        string runnerId,
        string hostId,
        string instanceId,
        DateTime expiresAt,
        DateTime now,
        out bool adopted)
    {
        adopted = false;
        var review = FindReview(reported.AttemptId);
        if (review is null) return Adoption(reported, "not-found", message: "ReviewAttempt was not found.");
        if (!IsCurrentReview(review) || review.State == AttemptLifecycleState.Superseded)
            return Adoption(reported, "superseded", message: "ReviewAttempt is no longer current.");
        if (review.State != AttemptLifecycleState.Leased || review.Lease is null)
            return Adoption(reported, "invalid-state", message: $"ReviewAttempt is {review.State}.");
        if (!Same(review.TaskKey, reported.TaskKey)
            || !Same(review.Lease.ExecutorId, runnerId)
            || !Same(review.Lease.HostId, hostId)
            || !Same(review.Lease.LeaseId, reported.LeaseId)
            || review.LastFence != reported.Fence
            || review.AuthorityEpoch != reported.AuthorityEpoch
            || !Same(review.Lease.ClientId, reported.LeaseInstanceId))
        {
            return Adoption(reported, "stale-authority", message: "ReviewAttempt authority does not match the durable server record.");
        }

        var adoptedExpiresAt = review.Lease.ExpiresAt > expiresAt
            ? review.Lease.ExpiresAt
            : expiresAt;
        review.Lease.ExpiresAt = adoptedExpiresAt;
        review.Lease.LastHeartbeat = now;
        // AGT-4805: the lease keeps the handing-off instance as its authority
        // identity, so it also names who drives the worker now and which
        // release that worker runs. The runtime compatibility cohort resolves
        // the worker through these facts instead of an unknown reader. A
        // reporter without the worker release clears an older record rather
        // than leaving a release it cannot vouch for.
        review.Lease.AdoptedByInstanceId = Same(review.Lease.ClientId, instanceId) ? null : instanceId;
        review.Lease.WorkerRelease = ValidWorkerRelease(reported.WorkerRelease);
        adopted = true;
        return Adoption(reported, "adopted", adoptedExpiresAt);
    }

    private static AgentStudio.TaskServer.Contracts.RunnerReleaseIdentityDto? ValidWorkerRelease(
        AgentStudio.TaskServer.Contracts.RunnerReleaseIdentityDto? release)
        => release is null || !AgentStudio.TaskServer.Contracts.ReviewWorkerProvenancePolicy.IsKnown(release.ReleaseId)
            ? null
            : release with
            {
                ReleaseId = release.ReleaseId.Trim(),
                Version = string.IsNullOrWhiteSpace(release.Version) ? "unknown" : release.Version.Trim(),
                Commit = NormalizeNull(release.Commit),
                ImageRef = NormalizeNull(release.ImageRef),
            };

    private static AgentStudio.TaskServer.Contracts.RunnerAttemptAdoption Adoption(
        AgentStudio.TaskServer.Contracts.RunnerActiveAttempt reported,
        string status,
        DateTime? expiresAt = null,
        string? message = null)
        => new(reported.Kind, reported.AttemptId, reported.TaskKey, status, expiresAt, message);

    public AgentStudio.TaskServer.Contracts.ResultHandoffDto? GetResultHandoff(string attemptId)
    {
        lock (_gate)
        {
            var run = FindRun(attemptId);
            if (run?.ResultEnvelope is null || Blank(run.ResultEnvelopeDigest)) return null;
            var acknowledgedAt = run.TerminalAt ?? run.CreatedAt;
            return new AgentStudio.TaskServer.Contracts.ResultHandoffDto(
                run.AttemptId,
                run.ResultEnvelope,
                run.ResultEnvelopeDigest!,
                1,
                acknowledgedAt,
                acknowledgedAt.AddDays(30));
        }
    }

    // Keep the live-lease read and the receiving card write in the same fence as AcquireRun.
    internal T WithRoutingFence<T>(string taskKey, Func<RunAttemptDto?, bool, T> action)
    {
        lock (_gate)
        {
            var run = CurrentRun(taskKey);
            var review = CurrentReview(taskKey);
            var now = _utcNow();
            var leased = run is { State: AttemptLifecycleState.Leased, Lease: { } runLease } && runLease.ExpiresAt > now
                || review is { State: AttemptLifecycleState.Leased, Lease: { } reviewLease } && reviewLease.ExpiresAt > now;
            return action(run is null ? null : ToDto(run), leased);
        }
    }

    public ReviewAttemptDto? GetReview(string attemptId)
    {
        lock (_gate)
            if (FindReview(attemptId) is { } review) return ToDto(review);
        return FindArchivedReview(attemptId);
    }

    // Display-only committed state. A log receipt can persist a large authority
    // file while board readers keep using this small immutable projection.
    internal ImmutableDictionary<string, BoardReviewActivity> ReadBoardReviewActivity()
        => Volatile.Read(ref _boardSnapshot).Reviews;

    /// <summary>
    /// The review activity together with the set of task keys the authority
    /// knows, read as one consistent snapshot. Lock-free, like
    /// <see cref="ReadBoardReviewActivity"/>.
    /// </summary>
    internal BoardAuthoritySnapshot ReadBoardAuthoritySnapshot() => Volatile.Read(ref _boardSnapshot);

    private BoardAuthoritySnapshot BuildBoardSnapshotLocked(bool branchRetentionFactsUnchanged = false)
    {
        var known = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        var runs = ImmutableDictionary.CreateBuilder<string, BoardRunActivity>(StringComparer.OrdinalIgnoreCase);
        var verdicts = ImmutableDictionary.CreateBuilder<string, DeliveryVerdictInput>(StringComparer.OrdinalIgnoreCase);
        foreach (var (taskKey, runId) in _state.CurrentRunByTask)
        {
            known.Add(taskKey);
            if (_state.CurrentReviewByTask.TryGetValue(taskKey, out var reviewId))
                verdicts[taskKey] = new DeliveryVerdictInput(
                    new(runId, null, null, false), new(reviewId, null, null, null, null, null));
        }
        foreach (var run in _state.RunAttempts)
        {
            known.Add(run.TaskKey);
            if (!IsCurrentRun(run)) continue;
            if (run.Lease is { } lease)
                runs[run.TaskKey] = new BoardRunActivity(
                    run.TaskKey, run.AttemptId, run.AuthorityEpoch, run.State, ToDto(lease)!);
            if (verdicts.TryGetValue(run.TaskKey, out var input))
                verdicts[run.TaskKey] = input with
                {
                    Run = new(run.AttemptId, run.State, run.ResultSha, run.ResultEnvelope is not null),
                };
        }
        foreach (var review in _state.ReviewAttempts)
        {
            known.Add(review.TaskKey);
            if (IsCurrentReview(review) && verdicts.TryGetValue(review.TaskKey, out var input))
                verdicts[review.TaskKey] = input with
                {
                    Review = new(review.AttemptId, review.State, review.SourceRunAttemptId,
                        review.Subject.SourceRunAttemptId, review.Subject.ExpectedResultSha, review.TestedResultSha),
                };
        }
        foreach (var taskKey in _state.CurrentReviewByTask.Keys) known.Add(taskKey);
        return new BoardAuthoritySnapshot(BuildBoardReviewActivityLocked(), known.ToImmutable(), runs.ToImmutable(),
            verdicts.ToImmutable())
        {
            BranchRetentionVersion = _boardSnapshot.BranchRetentionVersion + (branchRetentionFactsUnchanged ? 0 : 1),
        };
    }

    private ImmutableDictionary<string, BoardReviewActivity> BuildBoardReviewActivityLocked()
    {
        var builder = ImmutableDictionary.CreateBuilder<string, BoardReviewActivity>(StringComparer.OrdinalIgnoreCase);
        foreach (var (taskKey, priority) in _state.ReviewPrioritiesByTask)
            builder[taskKey] = new BoardReviewActivity(AttemptLifecycleState.Completed, null, priority);
        var runsWithEnvelope = _state.RunAttempts
            .Where(run => run.ResultEnvelope is not null)
            .Select(run => run.AttemptId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var review in _state.ReviewAttempts
            .Where(IsCurrentReview)
            .ToArray())
            builder[review.TaskKey] = new BoardReviewActivity(
                review.State, review.Lease?.ExpiresAt, review.Priority, review.CreatedAt,
                review.AttemptId, !runsWithEnvelope.Contains(review.SourceRunAttemptId),
                review.Lease?.ExecutorId, review.Lease?.AcquiredAt, review.Outcome,
                review.PendingInfrastructureRetryAt, review.FailureClassification,
                NormalizeNull(review.Lease?.HostId), review.TerminalAt,
                review.PendingInfrastructureRetryNumber,
                _state.CurrentRunByTask.TryGetValue(review.TaskKey, out var runId)
                    && Same(runId, review.SourceRunAttemptId) ? review.LeaseExpiryRecovery : null,
                review.State == AttemptLifecycleState.Leased
                    ? ReviewCodexPlaces(review) - (review.Lease?.CodexWaitingSteps ?? 0) : 0);
        return builder.ToImmutable();
    }

    /// <summary>
    /// Run attempts in a terminal state, including archived attempts, and
    /// live attempts whose lease expired before <paramref name="leaseExpiredBeforeUtc"/>.
    /// Used to recover usage receipts after missed completions (AGT-4660).
    /// </summary>
    public IReadOnlyList<(string TaskKey, string AttemptId)> EndedRunAttempts(
        DateTime leaseExpiredBeforeUtc)
    {
        List<(string TaskKey, string AttemptId)> live;
        lock (_gate)
            live = _state.RunAttempts
                .Where(run => Terminal(run.State)
                    || (run.Lease is { } lease && lease.ExpiresAt < leaseExpiredBeforeUtc))
                .Select(run => (run.TaskKey, run.AttemptId))
                .ToList();

        // Take the live snapshot first so a concurrent compaction can only
        // duplicate an attempt across the snapshots, never hide it.
        return live.Concat(ArchiveIndex("run-receipt-sweep").Values
                .SelectMany(entry => entry.RunTaskKeys.Select(run => (run.Value, run.Key))))
            .Distinct()
            .ToList();
    }

    /// <summary>One pass over the run records for a read of card quota waits.</summary>
    internal IReadOnlyDictionary<string, DateTime> LatestRunStarts()
    {
        lock (_gate)
            return _state.RunAttempts.GroupBy(run => run.TaskKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Max(run => run.CreatedAt), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Maps live and archived run IDs to owners without loading archived history.</summary>
    internal IReadOnlyDictionary<string, string> GetIndexedRunTaskKeys()
    {
        Dictionary<string, string> owners;
        lock (_gate)
            owners = _state.RunAttempts.ToDictionary(run => run.AttemptId, run => run.TaskKey,
                StringComparer.OrdinalIgnoreCase);

        // Take live records first so compaction cannot move an attempt out of both reads.
        foreach (var entry in ArchiveIndex().Values)
        foreach (var (runId, taskKey) in entry.RunTaskKeys)
            owners.TryAdd(runId, taskKey);

        return owners;
    }

    /// <summary>Returns the current review ID, including when its record has been archived.</summary>
    internal string? GetCurrentReviewAttemptId(string taskKey)
    {
        lock (_gate)
            return _state.CurrentReviewByTask.GetValueOrDefault(Normalize(taskKey));
    }

    public AttemptAuthorityProjection GetTaskProjection(string taskKey, bool includeArchived = false)
    {
        var key = Normalize(taskKey);
        long authorityEpoch;
        RunAttemptDto? currentRun;
        ReviewAttemptDto? currentReview;
        ReviewSubjectDto? currentSubject;
        List<RunAttemptDto> runs;
        List<ReviewAttemptDto> reviews;
        string? archivedCurrentRunId;
        string? archivedCurrentReviewId;
        lock (_gate)
        {
            authorityEpoch = _state.AuthorityEpoch;
            currentRun = CurrentRun(key) is { } run ? ToDto(run) : null;
            currentReview = CurrentReview(key) is { } review ? ToDto(review) : null;
            currentSubject = _state.CurrentSubjectByTask.TryGetValue(key, out var subject)
                ? ToDto(ResolveSubject(subject))
                : null;
            runs = _state.RunAttempts
                .Where(x => Same(x.TaskKey, key))
                .Select(ToDto)
                .ToList();
            reviews = _state.ReviewAttempts
                .Where(x => Same(x.TaskKey, key))
                .Select(ToDto)
                .ToList();
            archivedCurrentRunId = currentRun is null ? _state.CurrentRunByTask.GetValueOrDefault(key) : null;
            archivedCurrentReviewId = currentReview is null ? _state.CurrentReviewByTask.GetValueOrDefault(key) : null;
        }

        // Archive I/O is an explicit history operation and must never hold the
        // authority gate needed by claim, lease, and report traffic. Taking the
        // live snapshot first also prevents a concurrent compaction from
        // disappearing between an earlier archive read and the live snapshot.
        if (includeArchived || archivedCurrentRunId is not null || archivedCurrentReviewId is not null)
        {
            var history = ArchivedHistory(key, ArchiveIndex());
            currentRun ??= history.Runs.FirstOrDefault(run => Same(run.AttemptId, archivedCurrentRunId));
            currentReview ??= history.Reviews.FirstOrDefault(review => Same(review.AttemptId, archivedCurrentReviewId));
            if (includeArchived)
            {
                runs = runs
                .Concat(history.Runs)
                .DistinctBy(x => x.AttemptId, StringComparer.OrdinalIgnoreCase)
                .ToList();
                reviews = reviews
                .Concat(history.Reviews)
                .DistinctBy(x => x.AttemptId, StringComparer.OrdinalIgnoreCase)
                .ToList();
            }
            else
            {
                // Only a current attempt resolved from the archive is missing
                // from the live lists. When just the current review was
                // compacted, the live current run is listed already, and a
                // repeated attempt id breaks every projection keyed by it.
                if (archivedCurrentRunId is not null && currentRun is { AttemptId: var runId }
                    && !runs.Any(run => Same(run.AttemptId, runId)))
                    runs.Add(currentRun);
                if (archivedCurrentReviewId is not null && currentReview is { AttemptId: var reviewId }
                    && !reviews.Any(review => Same(review.AttemptId, reviewId)))
                    reviews.Add(currentReview);
            }
        }

        runs = runs.OrderBy(x => x.CreatedAt).ToList();
        reviews = reviews.OrderBy(x => x.CreatedAt).ToList();
        return new AttemptAuthorityProjection(
            key,
            authorityEpoch,
            currentRun,
            currentSubject,
            currentReview,
            runs,
            reviews,
            runs.Count == 0 && reviews.Count == 0
                && archivedCurrentRunId is null && archivedCurrentReviewId is null);
    }

    /// <summary>
    /// Returns delivery refs already known by attempt authority without
    /// consulting Git. Archived refs come from the in-memory archive index, so
    /// no archive shard is deserialized per call.
    /// </summary>
    public IReadOnlyList<AttemptIndexedDeliveryRef> GetIndexedDeliveryRefs(
        IEnumerable<string> taskKeys,
        bool includeArchived)
    {
        var keys = taskKeys.Select(Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (keys.Count == 0) return [];
        List<AttemptIndexedDeliveryRef> refs;
        lock (_gate)
        {
            refs = DeliveryRefs(
                    _state.RunAttempts.Where(attempt => keys.Contains(attempt.TaskKey)),
                    _state.ReviewAttempts.Where(attempt => keys.Contains(attempt.TaskKey)))
                .ToList();
        }

        if (includeArchived)
        {
            refs.AddRange(ArchiveIndex().Values
                .SelectMany(entry => entry.DeliveryRefs)
                .Where(item => keys.Contains(item.TaskKey)));
        }

        return refs
            .OrderByDescending(item => item.RecordedAt)
            .DistinctBy(item => $"{item.TaskKey}\0{item.Ref}\0{item.ResultSha}",
                StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<AttemptIndexedDeliveryRef> DeliveryRefs(
        IEnumerable<RunAttemptRecord> runs,
        IEnumerable<ReviewAttemptRecord> reviews)
        => runs
            .Where(run => run.ResultEnvelope?.ImmutableRemoteRef is { Length: > 0 })
            .Select(ToDto)
            .Select(run => new AttemptIndexedDeliveryRef(
                run.TaskKey,
                run.ResultEnvelope!.ImmutableRemoteRef!,
                run.ResultEnvelope.ResultSha,
                run.TerminalAt ?? run.CreatedAt))
            .Concat(reviews
                .Where(review => !string.IsNullOrWhiteSpace(review.Subject.ResultRef))
                .Select(ToDto)
                .Select(review => new AttemptIndexedDeliveryRef(
                    review.TaskKey,
                    review.Subject.ResultRef!,
                    review.Subject.ExpectedResultSha,
                    review.Subject.CreatedAt)))
            .Where(item => ReviewSubjectStore.IsValidResultSha(item.ResultSha));

    private AttemptWriteResult ValidateRunWriteLocked(
        AttemptWriteReference write,
        string? executorId,
        bool recordIdempotency,
        string idempotencyScope,
        string? leaseId = null,
        string? expectedTaskKey = null,
        bool allowExpired = false)
    {
        if (Blank(write.AttemptId) || write.Fence <= 0 || write.AuthorityEpoch <= 0 || Blank(write.IdempotencyKey))
            return InvalidRun("AttemptId, Fence, AuthorityEpoch, and IdempotencyKey are required.");
        var run = FindRun(write.AttemptId);
        if (run is null) return new AttemptWriteResult(AttemptWriteStatus.NotFound, write.AttemptId);
        var deliveryKey = DeliveryKey(idempotencyScope, write.IdempotencyKey);
        if (run.IdempotencyKeys.Contains(deliveryKey))
            return new AttemptWriteResult(AttemptWriteStatus.Duplicate, run.AttemptId, RunAttempt: ToDto(run));
        if (!MatchesAttemptEpoch(write.AuthorityEpoch, run.AuthorityEpoch))
            return new AttemptWriteResult(AttemptWriteStatus.AuthorityEpochMismatch, run.AttemptId, RunAttempt: ToDto(run));
        if (!IsCurrentRun(run) || run.State == AttemptLifecycleState.Superseded)
            return new AttemptWriteResult(AttemptWriteStatus.Superseded, run.AttemptId, RunAttempt: ToDto(run));
        if (write.Fence != run.LastFence)
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, run.AttemptId, RunAttempt: ToDto(run));
        if (run.State != AttemptLifecycleState.Leased)
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, run.AttemptId,
                $"RunAttempt is {run.State} and no longer has write authority.", RunAttempt: ToDto(run));
        if (run.Lease is null || (!allowExpired && run.Lease.ExpiresAt <= _utcNow()))
            return new AttemptWriteResult(AttemptWriteStatus.LeaseExpired, run.AttemptId, RunAttempt: ToDto(run));
        if (!Blank(executorId) && !Same(run.Lease.ExecutorId, executorId))
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, run.AttemptId, "Executor does not own this lease.", RunAttempt: ToDto(run));
        if (!Blank(leaseId) && !Same(run.Lease.LeaseId, leaseId))
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, run.AttemptId, "Lease ID does not own this attempt.", RunAttempt: ToDto(run));
        if (!Blank(expectedTaskKey) && !Same(run.TaskKey, expectedTaskKey))
            return new AttemptWriteResult(AttemptWriteStatus.SubjectMismatch, run.AttemptId, "RunAttempt does not belong to the requested task.", RunAttempt: ToDto(run));
        if (recordIdempotency) run.IdempotencyKeys.Add(deliveryKey);
        return new AttemptWriteResult(AttemptWriteStatus.Accepted, run.AttemptId, RunAttempt: ToDto(run));
    }

    private AttemptWriteResult ClassifyRunLeaseReplay(
        RunAttemptRecord run,
        AttemptWriteReference write,
        string executorId,
        string? leaseId)
    {
        if (!MatchesAttemptEpoch(write.AuthorityEpoch, run.AuthorityEpoch))
            return new AttemptWriteResult(AttemptWriteStatus.AuthorityEpochMismatch, run.AttemptId, RunAttempt: ToDto(run));
        if (!IsCurrentRun(run) || run.State == AttemptLifecycleState.Superseded)
            return new AttemptWriteResult(AttemptWriteStatus.Superseded, run.AttemptId, RunAttempt: ToDto(run));
        if (write.Fence != run.LastFence)
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, run.AttemptId, RunAttempt: ToDto(run));
        if (run.State != AttemptLifecycleState.Leased)
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, run.AttemptId, RunAttempt: ToDto(run));
        if (run.Lease is null || run.Lease.ExpiresAt <= _utcNow())
            return new AttemptWriteResult(AttemptWriteStatus.LeaseExpired, run.AttemptId, RunAttempt: ToDto(run));
        if (!Same(run.Lease.ExecutorId, executorId)
            || (!Blank(leaseId) && !Same(run.Lease.LeaseId, leaseId)))
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, run.AttemptId, RunAttempt: ToDto(run));
        return new AttemptWriteResult(AttemptWriteStatus.Duplicate, run.AttemptId, RunAttempt: ToDto(run));
    }

    private AttemptWriteResult ClassifyRunAcquireReplay(
        RunAttemptRecord run,
        string executorId)
    {
        var replayedAt = _utcNow();
        if (!IsCurrentRun(run) || run.State == AttemptLifecycleState.Superseded)
            return new AttemptWriteResult(
                AttemptWriteStatus.Superseded, run.AttemptId, RunAttempt: ToDto(run));
        if (!KnownAttemptEpoch(run.AuthorityEpoch))
            return new AttemptWriteResult(
                AttemptWriteStatus.AuthorityEpochMismatch, run.AttemptId, RunAttempt: ToDto(run));
        if (run.State != AttemptLifecycleState.Leased)
            return new AttemptWriteResult(
                AttemptWriteStatus.InvalidState,
                run.AttemptId,
                $"RunAttempt is {run.State} and cannot be reacquired by replaying an old delivery.",
                RunAttempt: ToDto(run));
        if (run.Lease is null || run.Lease.ExpiresAt <= replayedAt)
            return new AttemptWriteResult(
                AttemptWriteStatus.LeaseExpired, run.AttemptId, RunAttempt: ToDto(run));
        if (!Same(run.Lease.ExecutorId, executorId))
            return new AttemptWriteResult(
                AttemptWriteStatus.StaleFence,
                run.AttemptId,
                "The acquire delivery belongs to another executor.",
                RunAttempt: ToDto(run));
        return new AttemptWriteResult(
            AttemptWriteStatus.Duplicate, run.AttemptId, RunAttempt: ToDto(run));
    }

    private AttemptWriteResult ClassifyReviewLeaseReplay(
        ReviewAttemptRecord review,
        string executorId,
        AttemptWriteReference? write = null,
        string? claimDeliveryKey = null)
    {
        if (!KnownAttemptEpoch(review.AuthorityEpoch)
            || (write is not null
                && !MatchesAttemptEpoch(write.AuthorityEpoch, review.AuthorityEpoch)))
            return new AttemptWriteResult(AttemptWriteStatus.AuthorityEpochMismatch, review.AttemptId, ReviewAttempt: ToDto(review));
        if (!IsCurrentReview(review) || review.State == AttemptLifecycleState.Superseded)
            return new AttemptWriteResult(AttemptWriteStatus.Superseded, review.AttemptId, ReviewAttempt: ToDto(review));
        if (write is not null && write.Fence != review.LastFence)
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, review.AttemptId, ReviewAttempt: ToDto(review));
        if (review.State != AttemptLifecycleState.Leased)
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId, ReviewAttempt: ToDto(review));
        if (review.Lease is null || review.Lease.ExpiresAt <= _utcNow())
            return new AttemptWriteResult(AttemptWriteStatus.LeaseExpired, review.AttemptId, ReviewAttempt: ToDto(review));
        if (!Same(review.Lease.ExecutorId, executorId))
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, review.AttemptId, ReviewAttempt: ToDto(review));
        if (!Blank(claimDeliveryKey) && !Same(review.CurrentClaimDeliveryKey, claimDeliveryKey))
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, review.AttemptId,
                "The claim delivery belongs to an older review lease.", ReviewAttempt: ToDto(review));
        return new AttemptWriteResult(AttemptWriteStatus.Duplicate, review.AttemptId, ReviewAttempt: ToDto(review));
    }

    private AttemptWriteResult ValidateReviewWriteLocked(AttemptWriteReference write, string idempotencyScope)
    {
        if (Blank(write.AttemptId) || write.Fence <= 0 || write.AuthorityEpoch <= 0 || Blank(write.IdempotencyKey))
            return new AttemptWriteResult(
                AttemptWriteStatus.Invalid,
                Normalize(write.AttemptId),
                "AttemptId, Fence, AuthorityEpoch, and IdempotencyKey are required.");
        var review = FindReview(write.AttemptId);
        if (review is null) return new AttemptWriteResult(AttemptWriteStatus.NotFound, write.AttemptId);
        if (review.IdempotencyKeys.Contains(DeliveryKey(idempotencyScope, write.IdempotencyKey)))
            return new AttemptWriteResult(AttemptWriteStatus.Duplicate, review.AttemptId, ReviewAttempt: ToDto(review));
        if (!MatchesAttemptEpoch(write.AuthorityEpoch, review.AuthorityEpoch))
            return new AttemptWriteResult(AttemptWriteStatus.AuthorityEpochMismatch, review.AttemptId, ReviewAttempt: ToDto(review));
        if (!IsCurrentReview(review) || review.State == AttemptLifecycleState.Superseded)
            return new AttemptWriteResult(AttemptWriteStatus.Superseded, review.AttemptId, ReviewAttempt: ToDto(review));
        if (write.Fence != review.LastFence)
            return new AttemptWriteResult(AttemptWriteStatus.StaleFence, review.AttemptId, ReviewAttempt: ToDto(review));
        if (review.State != AttemptLifecycleState.Leased)
            return new AttemptWriteResult(AttemptWriteStatus.InvalidState, review.AttemptId,
                $"ReviewAttempt is {review.State} and no longer has write authority.", ReviewAttempt: ToDto(review));
        if (review.Lease is null || review.Lease.ExpiresAt <= _utcNow())
            return new AttemptWriteResult(AttemptWriteStatus.LeaseExpired, review.AttemptId, ReviewAttempt: ToDto(review));
        return new AttemptWriteResult(AttemptWriteStatus.Accepted, review.AttemptId, ReviewAttempt: ToDto(review));
    }

    private AttemptLeaseRecord NewLease(
        string executorId,
        string hostId,
        long fence,
        int? ttlSeconds,
        DateTime now,
        string? executorDisplayName = null,
        string? backendName = null,
        int processId = 0,
        string? clientId = null,
        string? leaseInstanceId = null,
        RunnerProcessInventory? inventory = null,
        string? signInPool = null,
        ProviderLeaseUse? providerUse = null) => new()
    {
        LeaseId = Guid.NewGuid().ToString("N"),
        Fence = fence,
        AuthorityEpoch = _state.AuthorityEpoch,
        ExecutorId = Normalize(executorId),
        HostId = Normalize(hostId),
        AcquiredAt = now,
        ExpiresAt = now.Add(NormalizeTtl(ttlSeconds)),
        LastHeartbeat = now,
        Inventory = inventory,
        ExecutorDisplayName = NormalizeNull(executorDisplayName),
        BackendName = NormalizeNull(backendName),
        ProcessId = processId,
        ClientId = NormalizeNull(clientId),
        LeaseInstanceId = NormalizeNull(leaseInstanceId),
        SignInPool = NormalizeNull(signInPool),
        ProviderUse = providerUse,
    };

    private long NextFenceLocked(string taskKey)
    {
        var key = Normalize(taskKey);
        var last = _state.LastFenceByTask.TryGetValue(key, out var value) ? value : 0;
        _state.LastFenceByTask[key] = last + 1;
        return last + 1;
    }

    private bool IsCurrentRun(RunAttemptRecord run)
        => _state.CurrentRunByTask.TryGetValue(run.TaskKey, out var id) && Same(id, run.AttemptId);

    private bool IsCurrentReview(ReviewAttemptRecord review)
        => _state.CurrentReviewByTask.TryGetValue(review.TaskKey, out var id) && Same(id, review.AttemptId);

    private RunAttemptRecord? CurrentRun(string taskKey)
        => _state.CurrentRunByTask.TryGetValue(Normalize(taskKey), out var id) ? FindRun(id) : null;

    private ReviewAttemptRecord? CurrentReview(string taskKey)
        => _state.CurrentReviewByTask.TryGetValue(Normalize(taskKey), out var id) ? FindReview(id) : null;

    private RunAttemptRecord? FindRun(string id)
    {
        var record = _state.RunAttempts.FirstOrDefault(x => Same(x.AttemptId, id));
        if (record is not null) _dirtyRecordIds.Add("r:" + record.AttemptId);
        return record;
    }
    private ReviewAttemptRecord? FindReview(string id)
    {
        var record = _state.ReviewAttempts.FirstOrDefault(x => Same(x.AttemptId, id));
        if (record is not null) _dirtyRecordIds.Add("v:" + record.AttemptId);
        return record;
    }
    private RunAttemptRecord? FindIdempotentRun(string taskKey, string key) => _state.RunAttempts.FirstOrDefault(
        x => Same(x.TaskKey, taskKey) && x.IdempotencyKeys.Contains(key));
    private ReviewAttemptRecord? FindIdempotentReview(string taskKey, string key) => _state.ReviewAttempts.FirstOrDefault(
        x => Same(x.TaskKey, taskKey) && x.IdempotencyKeys.Contains(key));

    private AuthorityState Load(out JournalRecoveryIntent? recovery, out JournalRecoveryIntent? pending,
        bool compatibilityProbe = false)
    {
        pending = _useJournal && _path is not null ? ReadJournalRecoveryIntent() : null;
        var state = LoadSnapshot(pending, out recovery, compatibilityProbe);
        if (recovery is not null)
        {
            // Fence after replay. A later delta can carry the old epoch and live leases.
            state.AuthorityEpoch = Math.Max(state.AuthorityEpoch, recovery.TargetEpoch);
            FenceRecoveredAttempts(state);
        }
        return state;
    }

    private static AuthorityState ReadSnapshot(string text)
    {
        // Check the schema before binding the full snapshot: a newer schema may
        // change field types, and that JSON failure must not look like corruption
        // that backup recovery could paper over with an older snapshot.
        var declaredSchema = ReadDeclaredSchemaVersion(text);
        if (declaredSchema is { } schema && (schema < 0 || schema > CurrentSchemaVersion))
            throw new UnsupportedAuthoritySchemaException(schema);
        var state = JsonSerializer.Deserialize<AuthorityState>(text, JsonOptions)
            ?? throw new InvalidDataException("Attempt authority snapshot contained null.");
        if (state.SchemaVersion < 0 || state.SchemaVersion > CurrentSchemaVersion)
            throw new UnsupportedAuthoritySchemaException(state.SchemaVersion);
        return state;
    }

    private static int? ReadDeclaredSchemaVersion(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            // The serializer binds the last duplicate property, so the probe must judge the same one.
            JsonElement? declared = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
                    declared = property.Value;
            }
            if (declared is not { ValueKind: JsonValueKind.Number } number) return null;
            if (number.TryGetInt64(out var value)) return (int)Math.Clamp(value, int.MinValue, int.MaxValue);
            // Only an integer literal beyond Int64 is a (future) schema; fractions and exponents are corruption.
            var raw = number.GetRawText();
            return raw.TrimStart('-').All(char.IsAsciiDigit)
                ? (raw.StartsWith('-') ? int.MinValue : int.MaxValue)
                : null;
        }
        catch (JsonException)
        {
            // Malformed text: let full deserialization report the corruption.
            return null;
        }
    }

    private sealed class UnsupportedAuthoritySchemaException(int schemaVersion)
        : NotSupportedException($"Attempt authority schema {schemaVersion} is incompatible.");

    private AuthorityState LoadSnapshot(JournalRecoveryIntent? pending, out JournalRecoveryIntent? recovery,
        bool compatibilityProbe)
    {
        recovery = null;
        if (_path is null) return new AuthorityState();
        if (!File.Exists(_path))
        {
            if (!File.Exists(_path + ".bak"))
            {
                if (pending is not null || (compatibilityProbe
                    && (File.Exists(JournalPath) || File.Exists(JournalPath + ".bak"))))
                    throw new InvalidDataException("Attempt authority journal recovery requires a snapshot.");
                return new AuthorityState();
            }
            var backup = ReadSnapshot(File.ReadAllText(_path + ".bak"));
            recovery = ReplayJournal(backup, pending);
            backup.AuthorityEpoch++;
            FenceRecoveredAttempts(backup);
            _recoverySource = _path + ".bak";
            _logger.LogCritical("attempt-authority-recovered missing-primary source={RecoverySource} epoch={Epoch}",
                _recoverySource, backup.AuthorityEpoch);
            return backup;
        }
        string? primaryText = null;
        AuthorityState state;
        try
        {
            primaryText = File.ReadAllText(_path);
            state = ReadSnapshot(primaryText);
            recovery = ReplayJournal(state, pending);
        }
        catch (Exception ex) when (ex is not UnsupportedAuthoritySchemaException)
        {
            var backupPath = _path + ".bak";
            try
            {
                var backup = ReadSnapshot(File.ReadAllText(backupPath));
                var corruptText = primaryText ?? File.ReadAllText(_path);
                recovery = ReplayJournal(backup, pending);
                backup.LastFenceByTask = new Dictionary<string, long>(
                    backup.LastFenceByTask ?? [], StringComparer.OrdinalIgnoreCase);
                foreach (var (task, fence) in ReadRecoverableFences(corruptText))
                    backup.LastFenceByTask[task] = Math.Max(backup.LastFenceByTask.GetValueOrDefault(task), fence);
                backup.AuthorityEpoch = Math.Max(backup.AuthorityEpoch, ReadRecoverableEpoch(corruptText)) + 1;
                // A recovered epoch uses a new numeric fence range as well, so
                // a lease whose last write was lost cannot reuse its old fence.
                FenceRecoveredAttempts(backup);
                if (compatibilityProbe) return backup;

                var quarantinedPath = _path + $".corrupt-{_utcNow():yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json";
                // Journal recovery may still need the epoch and fences readable from this
                // file if interrupted before it publishes the replacement snapshot.
                if (recovery is not null) File.Copy(_path, quarantinedPath);
                else File.Move(_path, quarantinedPath);
                _recoverySource = backupPath;
                _logger.LogCritical(ex,
                    "attempt-authority-recovered source={RecoverySource} corrupt={CorruptPath} epoch={Epoch}",
                    backupPath, quarantinedPath, backup.AuthorityEpoch);
                return backup;
            }
            catch (Exception backupFailure)
            {
                throw new InvalidDataException(
                    $"Attempt authority store '{_path}' and backup '{backupPath}' could not be loaded; refusing to reset fences.",
                    new AggregateException(ex, backupFailure));
            }
        }
        if (compatibilityProbe && File.Exists(_path + ".bak"))
        {
            try
            {
                _ = ReadSnapshot(File.ReadAllText(_path + ".bak"));
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException
                or UnauthorizedAccessException)
            {
                // The primary and journal replayed successfully, as normal startup
                // would. Keep rejecting recognizable unsupported schemas, but
                // tolerate a malformed or unreadable spare.
                _logger.LogDebug(ex, "Ignoring malformed attempt authority backup after primary replay.");
            }
        }
        return state;
    }

    private static Dictionary<string, long> ReadRecoverableFences(string text)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var marker = text.IndexOf("\"lastFenceByTask\"", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return result;
        var start = text.IndexOf('{', marker);
        if (start < 0) return result;
        var end = text.IndexOf('}', start);
        if (end < 0) return result;
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, long>>(text[(start)..(end + 1)], JsonOptions)
                ?? result;
        }
        catch (JsonException) { return result; }
    }

    private static long ReadRecoverableEpoch(string text)
    {
        var marker = text.IndexOf("\"authorityEpoch\"", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return 0;
        var colon = text.IndexOf(':', marker);
        if (colon < 0) return 0;
        var end = colon + 1;
        while (end < text.Length && (char.IsWhiteSpace(text[end]) || char.IsDigit(text[end]))) end++;
        return long.TryParse(text[(colon + 1)..end], out var epoch) ? epoch : 0;
    }

    private static long RecoveryFenceFloor(long epoch) => checked(epoch * 1_000_000_000L);

    private void FenceRecoveredAttempts(AuthorityState state)
    {
        var now = _utcNow();
        var floor = RecoveryFenceFloor(state.AuthorityEpoch);
        state.LastFenceByTask = new Dictionary<string, long>(
            state.LastFenceByTask ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var task in state.LastFenceByTask.Keys.ToArray())
            state.LastFenceByTask[task] = Math.Max(state.LastFenceByTask[task], floor);
        state.RunAttempts ??= [];
        state.ReviewAttempts ??= [];
        foreach (var attempt in state.RunAttempts.Select(run => (run.TaskKey, run.LastFence))
                     .Concat(state.ReviewAttempts.Select(review => (review.TaskKey, review.LastFence))))
            state.LastFenceByTask[attempt.TaskKey] = Math.Max(
                Math.Max(state.LastFenceByTask.GetValueOrDefault(attempt.TaskKey), attempt.LastFence),
                floor);
        foreach (var run in state.RunAttempts.Where(run => !Terminal(run.State)))
        {
            run.State = AttemptLifecycleState.Superseded;
            run.TerminalAt = now;
            run.TerminalOutcome = "authority-recovered";
            run.TerminalReason = "Authority recovered from backup; prior lease cannot be trusted.";
            run.Lease = null;
        }
        foreach (var review in state.ReviewAttempts.Where(review => !Terminal(review.State)))
        {
            review.State = AttemptLifecycleState.Superseded;
            review.TerminalAt = now;
            review.TerminalReason = "Authority recovered from backup; prior lease cannot be trusted.";
            review.Lease = null;
            review.CurrentClaimDeliveryKey = null;
        }
    }

    private void CleanupStaleTemporaryFiles()
    {
        if (_path is null) return;
        var directory = Path.GetDirectoryName(_path)!;
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, "attempt-authority.json.*.tmp"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < _utcNow().AddHours(-1)) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _logger.LogWarning(ex, "attempt-authority-temp-cleanup-failed path={Path}", file); }
        }
    }

    private void NormalizeLoadedState()
    {
        var migrateUnscopedIdempotency = _state.SchemaVersion < 2;
        _state.LastFenceByTask = new Dictionary<string, long>(
            _state.LastFenceByTask ?? [], StringComparer.OrdinalIgnoreCase);
        _state.CurrentRunByTask = new Dictionary<string, string>(
            _state.CurrentRunByTask ?? [], StringComparer.OrdinalIgnoreCase);
        _state.CurrentReviewByTask = new Dictionary<string, string>(
            _state.CurrentReviewByTask ?? [], StringComparer.OrdinalIgnoreCase);
        _state.ReviewPrioritiesByTask = new Dictionary<string, string>(
            _state.ReviewPrioritiesByTask ?? [], StringComparer.OrdinalIgnoreCase);
        _state.CurrentSubjectByTask = new Dictionary<string, ReviewSubjectRecord>(
            _state.CurrentSubjectByTask ?? [], StringComparer.OrdinalIgnoreCase);
        _state.ReviewDaemonRestarts = new Dictionary<string, ReviewDaemonRestartRecord>(
            _state.ReviewDaemonRestarts ?? [], StringComparer.OrdinalIgnoreCase);
        _state.RunAttempts ??= [];
        _state.ReviewAttempts ??= [];
        NormalizeRecords(_state.RunAttempts, _state.ReviewAttempts, migrateUnscopedIdempotency);
        foreach (var review in _state.ReviewAttempts)
        {
            if (review.Lease is { } lease && !ValidReviewLeaseIsolation(review))
                SetReviewLeaseIsolation(review, lease.Fence);
            if (Blank(review.CurrentClaimDeliveryKey)
                && review.State == AttemptLifecycleState.Leased)
            {
                var historicalClaims = review.IdempotencyKeys
                    .Where(key => key.StartsWith("claim:", StringComparison.Ordinal))
                    .Take(2)
                    .ToList();
                // A single historical claim is unambiguous and can retain
                // restart idempotency. Multiple claims imply a takeover chain;
                // leave it unset so any old replay fails closed.
                if (historicalClaims.Count == 1)
                    review.CurrentClaimDeliveryKey = historicalClaims[0];
            }
        }
        _state.SchemaVersion = CurrentSchemaVersion;
    }

    private static HashSet<string> ExpandLegacyDeliveryKeys(
        IEnumerable<string> keys,
        IReadOnlyList<string> scopes) => keys
        .SelectMany(key => scopes.Select(scope => DeliveryKey(scope, key)))
        .ToHashSet(StringComparer.Ordinal);

    // Retention reads leased attempt identities and states (regardless of lease
    // expiry), pending/retrying review subjects, run owners and delivery history.
    // Heartbeats and receipt-only writes leave these facts unchanged. All other
    // writes invalidate the collection by default, including compaction during
    // a heartbeat or receipt. The board still receives every committed snapshot.
    private void PersistLocked(bool forceCompaction = false, bool flushJournalDirectory = false,
        bool branchRetentionFactsUnchanged = false)
    {
        if (_path is null)
        {
            Volatile.Write(ref _boardSnapshot, BuildBoardSnapshotLocked(branchRetentionFactsUnchanged));
            return;
        }
        try
        {
            // The catch below discards this mutation and retries the repair.
            if (_journalRecoveryIncomplete)
                throw new IOException("Attempt authority journal recovery is incomplete. Retry the write.");
            ExternalizeSubjects();
            var archiveVersion = Interlocked.Read(ref _archiveWritesVersion);
            CompactTerminalAttemptsLocked(forceCompaction);
            var boardSnapshot = BuildBoardSnapshotLocked(branchRetentionFactsUnchanged
                && !_branchRetentionWriteFailed
                && archiveVersion == Interlocked.Read(ref _archiveWritesVersion));
            if (_useJournal && !forceCompaction && File.Exists(_path))
            {
                if (AppendJournalDelta(flushJournalDirectory)
                    && (_journalEntries >= 256 || new FileInfo(JournalPath).Length >= 8 * 1024 * 1024))
                    CheckpointJournal();
            }
            else
            {
                _writer.WriteJson(_path, _state, JsonOptions);
                if (_useJournal) CheckpointJournalFile();
                RebuildRecordHashes();
            }
            // Publish only after the atomic write succeeds. Failed writes must
            // not expose speculative review state to concurrent board readers.
            Volatile.Write(ref _boardSnapshot, boardSnapshot);
            _branchRetentionWriteFailed = false;
        }
        catch
        {
            // Reload may observe a partially confirmed mutation. The next
            // publication must invalidate retention even if it is a heartbeat.
            _branchRetentionWriteFailed = true;
            RestoreAfterFailedWrite();
            throw;
        }
    }

    private void RestoreAfterFailedWrite()
    {
        _state = Load(out var recovery, out var pending);
        NormalizeLoadedState();
        if (_state.AuthorityEpoch <= 0) _state.AuthorityEpoch = 1;
        RebuildRecordHashes();
        if (recovery is null && !_journalRecoveryIncomplete) return;

        // Revoke leases in both read paths before any repair write can fail.
        _journalRecoveryIncomplete = true;
        Volatile.Write(ref _boardSnapshot, BuildBoardSnapshotLocked());
        if (recovery is not null)
            CompleteJournalRecovery(_state, recovery, pending);
        else
            // Both snapshots are already repaired if only the intent deletion was visible.
            AtomicJsonFileWriter.FlushDirectory(JournalRecoveryPath);
        _journalRecoveryIncomplete = false;
    }

    private string JournalPath => _path + ".journal";
    private string JournalRecoveryPath => _path + ".journal-recovery.json";

    private string SubjectPath(string digest) => Path.Combine(
        Path.GetDirectoryName(_path!)!, "attempt-authority.subjects", digest + ".json");

    private string ReceiptPath(string digest) => Path.Combine(
        Path.GetDirectoryName(_path!)!, "attempt-authority.receipts", digest + ".json");

    private ReviewAttemptDto? ResolveReceipt(ReviewReClaimDeliveryRecord receipt)
    {
        if (receipt.ReviewAttempt is not null) return receipt.ReviewAttempt;
        if (receipt.LegacyReviewAttempt is not null) return receipt.LegacyReviewAttempt;
        if (receipt.ReviewAttemptDigest is null) return null;
        if (!ValidContentDigest(receipt.ReviewAttemptDigest))
            throw new InvalidDataException("Attempt authority receipt digest is invalid.");
        var path = ReceiptPath(receipt.ReviewAttemptDigest);
        var bytes = File.ReadAllBytes(path);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), receipt.ReviewAttemptDigest,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Attempt authority receipt digest mismatch: {path}");
        receipt.ReviewAttempt = JsonSerializer.Deserialize<ReviewAttemptDto>(bytes, JsonOptions)
            ?? throw new InvalidDataException($"Attempt authority receipt is null: {path}");
        return receipt.ReviewAttempt;
    }

    private ReviewSubjectRecord ResolveSubject(ReviewSubjectRecord subject)
    {
        if (subject.Digest is null || subject.SubjectId.Length != 0) return subject;
        if (!ValidContentDigest(subject.Digest))
            throw new InvalidDataException("Attempt authority subject digest is invalid.");
        // AGT-4799: the cache keeps the parsed payload, so a hit costs one
        // record copy instead of a JSON parse; a miss reads the subject file.
        if (!_subjectCache.TryGet(subject.Digest, static _ => true, out var payload))
        {
            var path = SubjectPath(subject.Digest);
            var content = File.ReadAllBytes(path);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(content)), subject.Digest,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Attempt authority subject digest mismatch: {path}");
            payload = JsonSerializer.Deserialize<ReviewSubjectPayload>(content, JsonOptions)
                ?? throw new InvalidDataException($"Attempt authority subject is null: {subject.Digest}");
            _subjectCache.Set(subject.Digest, payload, SubjectCacheBytes(content.Length));
        }
        return payload.ToRecord(subject.Digest);
    }

    private static bool ValidContentDigest(string digest)
        => digest.Length == 64 && digest.All(Uri.IsHexDigit);

    private void ExternalizeSubjects()
    {
        if (_path is null) return;
        foreach (var run in _state.RunAttempts)
            BoundIdempotencyKeys(run.IdempotencyKeys);
        foreach (var review in _state.ReviewAttempts)
            ExternalizeReviewPayloads(review);
        foreach (var subject in _state.CurrentSubjectByTask.Values)
            ExternalizeSubject(subject);
    }

    private void ExternalizeReviewPayloads(ReviewAttemptRecord review)
    {
        BoundIdempotencyKeys(review.IdempotencyKeys);
        ExternalizeSubject(review.StoredSubject);
        foreach (var receipt in review.ReClaimDeliveries)
        {
            if (receipt.ReviewAttemptDigest is not null) continue;
            var response = receipt.ReviewAttempt ?? receipt.LegacyReviewAttempt;
            if (response is null) continue;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            var path = ReceiptPath(digest);
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                _writer.Write(path, Encoding.UTF8.GetString(bytes));
            }
            receipt.ReviewAttemptDigest = digest;
            receipt.LegacyReviewAttempt = null;
        }
    }

    private void ExternalizeSubject(ReviewSubjectRecord subject)
    {
        if (subject.Digest is not null) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ReviewSubjectPayload(subject), JsonOptions);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var path = SubjectPath(digest);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _writer.Write(path, Encoding.UTF8.GetString(bytes));
        }
        _subjectCache.Set(digest, new ReviewSubjectPayload(subject)
        {
            EvidenceDigestInputs = [.. subject.EvidenceDigestInputs ?? []],
        }, SubjectCacheBytes(bytes.Length));
        subject.Digest = digest;
    }

    private void RebuildRecordHashes()
    {
        _recordHashes.Clear();
        _recordSnapshots.Clear();
        _dirtyRecordIds.Clear();
        foreach (var run in _state.RunAttempts)
            RememberRecord("r:" + run.AttemptId, run);
        foreach (var review in _state.ReviewAttempts)
            RememberRecord("v:" + review.AttemptId, review);
        _metadataHashes.Clear();
        RecordMetadataHashes();
        _journalSequence = _state.JournalSequence;
        _committedAuthorityEpoch = _state.AuthorityEpoch;
        _committedLastCompactedAt = _state.LastCompactedAt;
    }

    private void RecordMetadataHashes()
    {
        _metadataHashes["fences"] = RecordHash(_state.LastFenceByTask);
        _metadataHashes["runs"] = RecordHash(_state.CurrentRunByTask);
        _metadataHashes["reviews"] = RecordHash(_state.CurrentReviewByTask);
        _metadataHashes["subjects"] = RecordHash(_state.CurrentSubjectByTask);
        _metadataHashes["priorities"] = RecordHash(_state.ReviewPrioritiesByTask);
        _metadataHashes["daemons"] = RecordHash(_state.ReviewDaemonRestarts);
    }

    private bool MetadataChanged<T>(string name, T value)
    {
        var hash = RecordHash(value);
        if (_metadataHashes.GetValueOrDefault(name) == hash) return false;
        _metadataHashes[name] = hash;
        return true;
    }

    private static string RecordHash<T>(T record)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions)));

    private void RememberRecord<T>(string key, T record)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        _recordHashes[key] = Convert.ToHexString(SHA256.HashData(bytes));
        _recordSnapshots[key] = JsonNode.Parse(bytes)!.AsObject();
    }

    private static Dictionary<string, JsonNode?> ChangedFields(JsonObject previous, JsonObject current)
    {
        var fields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, value) in current)
        {
            if (JsonNode.DeepEquals(previous[name], value)) continue;
            if (name == "idempotencyKeys" && previous[name] is JsonArray oldKeys
                && value is JsonArray newKeys)
            {
                var before = oldKeys.Select(key => key!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                var after = newKeys.Select(key => key!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                var added = after.Except(before, StringComparer.Ordinal).ToArray();
                var removed = before.Except(after, StringComparer.Ordinal).ToArray();
                if (added.Length > 0) fields["$addIdempotencyKeys"] = JsonSerializer.SerializeToNode(added);
                if (removed.Length > 0) fields["$removeIdempotencyKeys"] = JsonSerializer.SerializeToNode(removed);
            }
            else fields[name] = value?.DeepClone();
        }
        return fields;
    }

    internal static void BoundIdempotencyKeys(HashSet<string> keys)
    {
        if (keys.Count <= 40) return;
        var retained = keys.Where(key => key.StartsWith("acquire:", StringComparison.Ordinal)
            || key.StartsWith("create:", StringComparison.Ordinal))
            .Take(2).ToHashSet(StringComparer.Ordinal);
        // AGT-4774: a dropped settle key turned every completion replay into
        // "no longer has write authority", so the completion stayed pending.
        // Terminal deliveries stay replayable like the identity keys.
        // A run settles once; cleanup releases may repeat, so keep the latest.
        retained.UnionWith(keys.Where(key => key.StartsWith("settle:", StringComparison.Ordinal)).Take(2));
        retained.UnionWith(keys.Where(key => key.StartsWith("release:", StringComparison.Ordinal)).TakeLast(2));
        foreach (var key in keys.Where(key => !retained.Contains(key)).TakeLast(40 - retained.Count))
            retained.Add(key);
        // Rebuild instead of IntersectWith: a removal leaves a free slot that
        // the next Add reuses, which put the newest key first in enumeration
        // order and let the next trim drop it.
        var ordered = keys.Where(retained.Contains).ToArray();
        keys.Clear();
        keys.UnionWith(ordered);
    }

    private bool NeedsStartupCompaction()
    {
        var terminal = _state.RunAttempts.Count(run => Terminal(run.State))
            + _state.ReviewAttempts.Count(review => Terminal(review.State));
        return terminal > _terminalRetentionCount
            || _state.RunAttempts.Any(run => Terminal(run.State)
                && _utcNow() - (run.TerminalAt ?? run.CreatedAt) >= TerminalRetentionAge)
            || _state.ReviewAttempts.Any(review => Terminal(review.State)
                && _utcNow() - (review.TerminalAt ?? review.CreatedAt) >= TerminalRetentionAge);
    }

    private bool AppendJournalDelta(bool flushJournalDirectory)
    {
        var nextHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var nextSnapshots = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var changedRuns = new List<RunAttemptRecord>();
        var changedReviews = new List<ReviewAttemptRecord>();
        var runPatches = new List<RecordPatch>();
        var reviewPatches = new List<RecordPatch>();
        foreach (var run in _state.RunAttempts)
        {
            var key = "r:" + run.AttemptId;
            if (!_dirtyRecordIds.Contains(key) && _recordHashes.TryGetValue(key, out var unchangedRunHash))
            {
                nextHashes[key] = unchangedRunHash;
                nextSnapshots[key] = _recordSnapshots[key];
                continue;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(run, JsonOptions);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            nextHashes[key] = hash;
            if (_recordHashes.GetValueOrDefault(key) == hash)
            {
                nextSnapshots[key] = _recordSnapshots[key];
                continue;
            }
            var current = JsonNode.Parse(bytes)!.AsObject();
            nextSnapshots[key] = current;
            if (_recordSnapshots.TryGetValue(key, out var previous))
                runPatches.Add(new RecordPatch(run.AttemptId, ChangedFields(previous, current)));
            else changedRuns.Add(run);
        }
        foreach (var review in _state.ReviewAttempts)
        {
            var key = "v:" + review.AttemptId;
            if (!_dirtyRecordIds.Contains(key) && _recordHashes.TryGetValue(key, out var unchangedReviewHash))
            {
                nextHashes[key] = unchangedReviewHash;
                nextSnapshots[key] = _recordSnapshots[key];
                continue;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(review, JsonOptions);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            nextHashes[key] = hash;
            if (_recordHashes.GetValueOrDefault(key) == hash)
            {
                nextSnapshots[key] = _recordSnapshots[key];
                continue;
            }
            var current = JsonNode.Parse(bytes)!.AsObject();
            nextSnapshots[key] = current;
            if (_recordSnapshots.TryGetValue(key, out var previous))
                reviewPatches.Add(new RecordPatch(review.AttemptId, ChangedFields(previous, current)));
            else changedReviews.Add(review);
        }
        var delta = new AuthorityDelta
        {
            Sequence = _journalSequence + 1,
            AuthorityEpoch = _state.AuthorityEpoch,
            LastCompactedAt = _state.LastCompactedAt,
            LastFenceByTask = MetadataChanged("fences", _state.LastFenceByTask) ? _state.LastFenceByTask : null,
            CurrentRunByTask = MetadataChanged("runs", _state.CurrentRunByTask) ? _state.CurrentRunByTask : null,
            CurrentReviewByTask = MetadataChanged("reviews", _state.CurrentReviewByTask) ? _state.CurrentReviewByTask : null,
            CurrentSubjectByTask = MetadataChanged("subjects", _state.CurrentSubjectByTask) ? _state.CurrentSubjectByTask : null,
            ReviewPrioritiesByTask = MetadataChanged("priorities", _state.ReviewPrioritiesByTask) ? _state.ReviewPrioritiesByTask : null,
            ReviewDaemonRestarts = MetadataChanged("daemons", _state.ReviewDaemonRestarts) ? _state.ReviewDaemonRestarts : null,
            ChangedRuns = changedRuns,
            ChangedReviews = changedReviews,
            RunPatches = runPatches,
            ReviewPatches = reviewPatches,
            RemovedRunIds = _recordHashes.Keys.Where(key => key.StartsWith("r:") && !nextHashes.ContainsKey(key))
                .Select(key => key[2..]).ToList(),
            RemovedReviewIds = _recordHashes.Keys.Where(key => key.StartsWith("v:") && !nextHashes.ContainsKey(key))
                .Select(key => key[2..]).ToList(),
        };
        if (changedRuns.Count == 0 && changedReviews.Count == 0
            && runPatches.Count == 0 && reviewPatches.Count == 0
            && delta.RemovedRunIds.Count == 0 && delta.RemovedReviewIds.Count == 0
            && delta.LastFenceByTask is null && delta.CurrentRunByTask is null
            && delta.CurrentReviewByTask is null && delta.CurrentSubjectByTask is null
            && delta.ReviewPrioritiesByTask is null && delta.ReviewDaemonRestarts is null
            && delta.AuthorityEpoch == _committedAuthorityEpoch
            && delta.LastCompactedAt == _committedLastCompactedAt)
        {
            _dirtyRecordIds.Clear();
            return false;
        }
        var payload = JsonSerializer.SerializeToUtf8Bytes(delta, JsonOptions);
        var firstJournalWrite = !File.Exists(JournalPath);
        using var journal = new FileStream(JournalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        journal.Seek(0, SeekOrigin.End);
        var start = journal.Position;
        try
        {
            journal.Write(BitConverter.GetBytes(payload.Length));
            journal.Write(SHA256.HashData(payload));
            journal.Write(payload);
            journal.Flush(flushToDisk: AtomicJsonFileWriter.FlushesToDisk);
            if (firstJournalWrite || flushJournalDirectory)
                AtomicJsonFileWriter.FlushDirectory(JournalPath);
        }
        catch
        {
            journal.SetLength(start);
            journal.Flush(flushToDisk: AtomicJsonFileWriter.FlushesToDisk);
            throw;
        }
        _state.JournalSequence = delta.Sequence;
        _journalSequence = delta.Sequence;
        _journalEntries++;
        _recordHashes.Clear();
        foreach (var (key, hash) in nextHashes) _recordHashes[key] = hash;
        _recordSnapshots.Clear();
        foreach (var (key, snapshot) in nextSnapshots) _recordSnapshots[key] = snapshot;
        _dirtyRecordIds.Clear();
        _committedAuthorityEpoch = _state.AuthorityEpoch;
        _committedLastCompactedAt = _state.LastCompactedAt;
        return true;
    }

    private JournalRecoveryIntent? ReadJournalRecoveryIntent()
    {
        string text;
        try { text = File.ReadAllText(JournalRecoveryPath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        var pending = JsonSerializer.Deserialize<JournalRecoveryIntent>(text, JsonOptions);
        if (pending is null || pending.TargetEpoch <= 1 || pending.JournalSequence < 0
            || pending.BackupValidBytes < 0 || pending.ActiveValidBytes < 0
            || (pending.BackupValidBytes is null && pending.ActiveValidBytes is null))
            throw new InvalidDataException("Attempt authority journal recovery intent is invalid.");
        return pending;
    }

    private JournalRecoveryIntent? ReplayJournal(AuthorityState state, JournalRecoveryIntent? pending)
    {
        if (!_useJournal) return null;
        _journalEntries = 0;
        var backupEnd = ReplayJournalFile(state, JournalPath + ".bak", pending?.BackupValidBytes);
        var activeEnd = ReplayJournalFile(state, JournalPath, pending?.ActiveValidBytes);
        if (pending is not null)
        {
            if (state.JournalSequence != pending.JournalSequence
                || backupEnd != pending.BackupValidBytes || activeEnd != pending.ActiveValidBytes)
                throw new InvalidDataException("Attempt authority journal does not match the pending recovery intent.");
            return pending;
        }
        return backupEnd is null && activeEnd is null ? null
            : new JournalRecoveryIntent(checked(Math.Max(1, state.AuthorityEpoch) + 1),
                state.JournalSequence, backupEnd, activeEnd);
    }

    private long? ReplayJournalFile(AuthorityState state, string path, long? pendingEnd)
    {
        if (!File.Exists(path) && pendingEnd.GetValueOrDefault() == 0) return pendingEnd;
        using var journal = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var end = pendingEnd ?? journal.Length;
        if (end > journal.Length)
            throw new InvalidDataException("Attempt authority journal is shorter than the pending recovery boundary.");
        long validEnd = 0;
        Span<byte> header = stackalloc byte[36];
        while (end - journal.Position >= header.Length)
        {
            journal.ReadExactly(header);
            var length = BitConverter.ToInt32(header[..4]);
            if (length <= 0 || length > 16 * 1024 * 1024 || end - journal.Position < length) break;
            var payload = new byte[length];
            journal.ReadExactly(payload);
            if (!SHA256.HashData(payload).AsSpan().SequenceEqual(header[4..])) break;
            var delta = JsonSerializer.Deserialize<AuthorityDelta>(payload, JsonOptions)
                ?? throw new InvalidDataException("Attempt authority journal contained null.");
            if (delta.Sequence > state.JournalSequence)
            {
                if (delta.Sequence != state.JournalSequence + 1)
                    throw new InvalidDataException("Attempt authority journal has a sequence gap.");
                ApplyDelta(state, delta);
            }
            validEnd = journal.Position;
            if (path == JournalPath) _journalEntries++;
        }
        if (pendingEnd is not null && validEnd != end)
            throw new InvalidDataException("Attempt authority journal prefix is damaged during pending recovery.");
        return pendingEnd ?? (validEnd < end ? validEnd : null);
    }

    private void CompleteJournalRecovery(AuthorityState state, JournalRecoveryIntent recovery, JournalRecoveryIntent? pending)
    {
        var writer = new AtomicJsonFileWriter();
        if (pending?.TargetEpoch != state.AuthorityEpoch)
        {
            writer.WriteJson(JournalRecoveryPath, recovery with { TargetEpoch = state.AuthorityEpoch }, JsonOptions);
        }
        else
        {
            // A prior atomic rename can be visible even if its directory flush failed.
            AtomicJsonFileWriter.FlushDirectory(JournalRecoveryPath);
        }

        var backupJournal = JournalPath + ".bak";
        TruncateJournal(backupJournal, recovery.BackupValidBytes);
        TruncateJournal(JournalPath, recovery.ActiveValidBytes);

        // Keep the replayable prefixes at their existing paths until both
        // snapshots carry the fence. Either snapshot can then survive alone.
        writer.WriteJson(_path!, state, JsonOptions);
        writer.WriteJson(_path + ".bak", state, JsonOptions);
        File.Delete(JournalRecoveryPath);
        AtomicJsonFileWriter.FlushDirectory(JournalRecoveryPath);

        var source = recovery.ActiveValidBytes is not null ? JournalPath : backupJournal;
        _recoverySource ??= source;
        _logger.LogCritical("attempt-authority-journal-recovered path={JournalPath} validBytes={ValidBytes} epoch={Epoch}",
            source, recovery.ActiveValidBytes ?? recovery.BackupValidBytes, state.AuthorityEpoch);
    }

    private void TruncateJournal(string path, long? validEnd)
    {
        if (validEnd is not { } end || (end == 0 && !File.Exists(path))) return;
        using var journal = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (journal.Length < end)
            throw new InvalidDataException("Attempt authority journal is shorter than the pending recovery boundary.");
        var trimmed = journal.Length > end;
        if (trimmed) journal.SetLength(end);
        // Even a file already at the boundary may have missed its last flush.
        journal.Flush(flushToDisk: true);
        if (trimmed)
            _logger.LogWarning("attempt-authority-journal-tail-truncated path={JournalPath} validBytes={ValidBytes}", path, end);
    }

    private static void ApplyDelta(AuthorityState state, AuthorityDelta delta)
    {
        state.JournalSequence = delta.Sequence;
        state.AuthorityEpoch = delta.AuthorityEpoch;
        state.LastCompactedAt = delta.LastCompactedAt;
        if (delta.LastFenceByTask is not null) state.LastFenceByTask = delta.LastFenceByTask;
        if (delta.CurrentRunByTask is not null) state.CurrentRunByTask = delta.CurrentRunByTask;
        if (delta.CurrentReviewByTask is not null) state.CurrentReviewByTask = delta.CurrentReviewByTask;
        if (delta.CurrentSubjectByTask is not null) state.CurrentSubjectByTask = delta.CurrentSubjectByTask;
        if (delta.ReviewPrioritiesByTask is not null) state.ReviewPrioritiesByTask = delta.ReviewPrioritiesByTask;
        if (delta.ReviewDaemonRestarts is not null) state.ReviewDaemonRestarts = delta.ReviewDaemonRestarts;
        var removedRuns = delta.RemovedRunIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedReviews = delta.RemovedReviewIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var run in delta.ChangedRuns) removedRuns.Add(run.AttemptId);
        foreach (var review in delta.ChangedReviews) removedReviews.Add(review.AttemptId);
        state.RunAttempts.RemoveAll(run => removedRuns.Contains(run.AttemptId));
        state.ReviewAttempts.RemoveAll(review => removedReviews.Contains(review.AttemptId));
        state.RunAttempts.AddRange(delta.ChangedRuns);
        state.ReviewAttempts.AddRange(delta.ChangedReviews);
        foreach (var patch in delta.RunPatches)
        {
            var index = state.RunAttempts.FindIndex(run => run.AttemptId == patch.AttemptId);
            if (index < 0) throw new InvalidDataException("Attempt authority run patch target is missing.");
            state.RunAttempts[index] = ApplyRecordPatch(state.RunAttempts[index], patch);
        }
        foreach (var patch in delta.ReviewPatches)
        {
            var index = state.ReviewAttempts.FindIndex(review => review.AttemptId == patch.AttemptId);
            if (index < 0) throw new InvalidDataException("Attempt authority review patch target is missing.");
            state.ReviewAttempts[index] = ApplyRecordPatch(state.ReviewAttempts[index], patch);
        }
    }

    private static T ApplyRecordPatch<T>(T record, RecordPatch patch)
    {
        var json = JsonSerializer.SerializeToNode(record, JsonOptions)!.AsObject();
        foreach (var (name, value) in patch.Fields)
        {
            if (name is "$addIdempotencyKeys" or "$removeIdempotencyKeys") continue;
            json[name] = value?.DeepClone();
        }
        if (patch.Fields.TryGetValue("$addIdempotencyKeys", out var additions)
            || patch.Fields.TryGetValue("$removeIdempotencyKeys", out _))
        {
            var keys = json["idempotencyKeys"]?.AsArray()
                .Select(key => key!.GetValue<string>()).ToHashSet(StringComparer.Ordinal)
                ?? new HashSet<string>(StringComparer.Ordinal);
            foreach (var removed in patch.Fields.GetValueOrDefault("$removeIdempotencyKeys")?.AsArray()
                         ?? new JsonArray())
                keys.Remove(removed!.GetValue<string>());
            foreach (var added in additions?.AsArray() ?? new JsonArray())
                keys.Add(added!.GetValue<string>());
            json["idempotencyKeys"] = JsonSerializer.SerializeToNode(keys);
        }
        return json.Deserialize<T>(JsonOptions)!;
    }

    private void CheckpointJournal()
    {
        try
        {
            _writer.WriteJson(_path!, _state, JsonOptions);
            CheckpointJournalFile();
            // Record hashes already describe the durable delta being checkpointed.
        }
        catch (Exception ex)
        {
            // The appended delta is already durable. Keep it and retry the
            // checkpoint on a later mutation without failing this write.
            _logger.LogWarning(ex, "attempt-authority-checkpoint-failed path={Path}", _path);
        }
    }

    private void CheckpointJournalFile()
    {
        if (!File.Exists(JournalPath) || new FileInfo(JournalPath).Length == 0) return;
        // The new primary can fail after a crash. Its .bak is the preceding
        // snapshot, so retain the just-checkpointed deltas beside it.
        File.Move(JournalPath, JournalPath + ".bak", overwrite: true);
        AtomicJsonFileWriter.FlushDirectory(JournalPath);
        _journalEntries = 0;
    }

    private void CompactTerminalAttemptsLocked(bool force)
    {
        var now = _utcNow();
        var newestTerminalAttempts = _state.RunAttempts
            .Where(run => Terminal(run.State))
            .Select(run => new TerminalAttemptReference(
                run.AttemptId,
                IsReview: false,
                run.TerminalAt ?? run.CreatedAt,
                run.CreatedAt))
            .Concat(_state.ReviewAttempts
                .Where(review => Terminal(review.State))
                .Select(review => new TerminalAttemptReference(
                    review.AttemptId,
                    IsReview: true,
                    review.TerminalAt ?? review.CreatedAt,
                    review.CreatedAt)))
            .OrderByDescending(attempt => attempt.TerminalAt)
            .ThenByDescending(attempt => attempt.CreatedAt)
            .ThenByDescending(attempt => attempt.AttemptId, StringComparer.Ordinal)
            .Take(_terminalRetentionCount)
            .ToList();
        var terminalAttemptCount = _state.RunAttempts.Count(run => Terminal(run.State))
            + _state.ReviewAttempts.Count(review => Terminal(review.State));
        var hasOldTerminal = newestTerminalAttempts.Any(attempt => now - attempt.TerminalAt >= TerminalRetentionAge);
        var hasTerminalTaskAttempts = _state.RunAttempts.Any(run => Terminal(run.State)
                && _terminalTaskKeys.Contains(run.TaskKey))
            || _state.ReviewAttempts.Any(review => Terminal(review.State)
                && _terminalTaskKeys.Contains(review.TaskKey));
        if (terminalAttemptCount <= _terminalRetentionCount && !hasOldTerminal && !hasTerminalTaskAttempts)
        {
            if (force)
                _state.LastCompactedAt = now;
            return;
        }

        var terminalRunIds = _state.RunAttempts.Where(run => _terminalTaskKeys.Contains(run.TaskKey))
            .Select(run => run.AttemptId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var terminalReviewIds = _state.ReviewAttempts.Where(review => _terminalTaskKeys.Contains(review.TaskKey))
            .Select(review => review.AttemptId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retainedRunIds = newestTerminalAttempts
            .Where(attempt => !attempt.IsReview)
            .Where(attempt => now - attempt.TerminalAt < TerminalRetentionAge)
            .Where(attempt => !terminalRunIds.Contains(attempt.AttemptId))
            .Select(attempt => attempt.AttemptId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retainedReviewIds = newestTerminalAttempts
            .Where(attempt => attempt.IsReview)
            .Where(attempt => now - attempt.TerminalAt < TerminalRetentionAge)
            .Where(attempt => !terminalReviewIds.Contains(attempt.AttemptId))
            .Select(attempt => attempt.AttemptId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var protectedReviewIds = new HashSet<string>(
            _state.CurrentReviewByTask.Where(pair => !_terminalTaskKeys.Contains(pair.Key)).Select(pair => pair.Value),
            StringComparer.OrdinalIgnoreCase);
        foreach (var review in _state.ReviewAttempts.Where(review => !Terminal(review.State)))
            protectedReviewIds.Add(review.AttemptId);

        var pendingReviewIds = new Stack<(string AttemptId, int Depth)>(
            protectedReviewIds.Select(id => (id, 0)));
        while (pendingReviewIds.TryPop(out var pending))
        {
            var review = FindReview(pending.AttemptId);
            if (review is null
                || Blank(review.SourceReviewAttemptId)
                || pending.Depth >= ReviewInfrastructureRetryBudget)
                continue;
            if (protectedReviewIds.Add(review.SourceReviewAttemptId!))
                pendingReviewIds.Push((review.SourceReviewAttemptId!, pending.Depth + 1));
        }

        var archivedReviews = _state.ReviewAttempts
            .Where(review => EligibleForArchive(
                review.State,
                retainedReviewIds.Contains(review.AttemptId),
                protectedReviewIds.Contains(review.AttemptId)))
            .ToList();
        var archivedReviewIds = archivedReviews
            .Select(review => review.AttemptId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var retainedReviews = _state.ReviewAttempts
            .Where(review => !archivedReviewIds.Contains(review.AttemptId))
            .ToList();
        var protectedRunIds = new HashSet<string>(
            _state.CurrentRunByTask.Where(pair => !_terminalTaskKeys.Contains(pair.Key)).Select(pair => pair.Value),
            StringComparer.OrdinalIgnoreCase);
        foreach (var run in _state.RunAttempts.Where(run => !Terminal(run.State) || run.CompletionPending))
            protectedRunIds.Add(run.AttemptId);
        // The result handoff endpoint promises a 30-day recovery window.
        foreach (var run in _state.RunAttempts.Where(run => _terminalTaskKeys.Contains(run.TaskKey)
            && run.ResultEnvelope is not null
            && now - (run.TerminalAt ?? run.CreatedAt) < TimeSpan.FromDays(30)))
            protectedRunIds.Add(run.AttemptId);
        foreach (var review in retainedReviews)
            protectedRunIds.Add(review.SourceRunAttemptId);

        var archivedRuns = _state.RunAttempts
            .Where(run => EligibleForArchive(
                run.State,
                retainedRunIds.Contains(run.AttemptId),
                protectedRunIds.Contains(run.AttemptId)))
            .ToList();

        // Routine passes archive at most once per CompactionInterval. A burst
        // that leaves more than one retention window of archivable records in
        // the hot document compacts early; it merges into the same hourly
        // shard. A pass with nothing to archive leaves the cadence alone.
        var archivableCount = archivedRuns.Count + archivedReviews.Count;
        if (!force
            && (archivableCount == 0
                || (_state.LastCompactedAt is { } lastCompactedAt
                    && now - lastCompactedAt < CompactionInterval
                    && archivableCount <= _terminalRetentionCount)))
            return;

        if (archivableCount > 0)
        {
            var archivePath = ArchivePath(now);
            var archive = new AuthorityArchive
            {
                SchemaVersion = ArchiveSchemaVersion,
                ArchivedAt = now,
                RunAttempts = archivedRuns,
                ReviewAttempts = archivedReviews,
            };
            // The hourly shard already exists when an earlier pass of the same
            // hour archived records, or when a rotation was interrupted before
            // its live-file update. Merging by attempt id covers both: earlier
            // records stay, and a retried record replaces its first copy.
            if (File.Exists(archivePath))
                archive = MergeArchives(LoadShardForMerge(archivePath), archive);
            archive.RunAttempts = archive.RunAttempts.OrderBy(run => run.CreatedAt).ToList();
            archive.ReviewAttempts = archive.ReviewAttempts.OrderBy(review => review.CreatedAt).ToList();
            foreach (var review in archive.ReviewAttempts)
                ExternalizeReviewPayloads(review);
            _writer.Write(archivePath, JsonSerializer.Serialize(archive, JsonOptions));
            var written = IndexArchive(archive);
            _archiveWrites[archivePath] = written;
            Interlocked.Increment(ref _archiveWritesVersion);
            InvalidateArchiveShard(archivePath, written);

            var archivedRunIds = archivedRuns
                .Select(run => run.AttemptId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _state.RunAttempts.RemoveAll(run => archivedRunIds.Contains(run.AttemptId));
            _state.ReviewAttempts.RemoveAll(review => archivedReviewIds.Contains(review.AttemptId));
            _logger.LogInformation(
                "attempt-authority-compacted archive={ArchivePath} runs={RunCount} reviews={ReviewCount} terminalRetentionCount={TerminalRetentionCount}",
                archivePath,
                archivedRuns.Count,
                archivedReviews.Count,
                _terminalRetentionCount);
        }

        _state.LastCompactedAt = now;
    }

    private static bool EligibleForArchive(
        AttemptLifecycleState state,
        bool retainedByCount,
        bool protectedRecord)
        => !protectedRecord
           && Terminal(state)
           && !retainedByCount;

    private string ArchivePath(DateTime archivedAt)
    {
        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("Attempt authority path has no parent directory.");
        return Path.Combine(
            directory,
            $"attempt-authority.archive-{archivedAt:yyyy-MM-dd-HH}.json");
    }

    /// <summary>
    /// Reads the existing hourly shard before a merge. A damaged shard is moved
    /// aside under a name the archive pattern does not match, so the merge
    /// cannot stop every later authority mutation; the operator keeps the file.
    /// </summary>
    private AuthorityArchive LoadShardForMerge(string archivePath)
    {
        try
        {
            return LoadArchive(archivePath);
        }
        catch (InvalidDataException ex)
        {
            var quarantinedPath = $"{archivePath}.corrupt-{_utcNow():yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
            File.Move(archivePath, quarantinedPath);
            _logger.LogCritical(ex,
                "attempt-authority-archive-quarantined archive={ArchivePath} quarantined={QuarantinedPath}",
                archivePath, quarantinedPath);
            return new AuthorityArchive();
        }
    }

    private static AuthorityArchive MergeArchives(AuthorityArchive existing, AuthorityArchive added)
    {
        var runIds = added.RunAttempts.Select(run => run.AttemptId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reviewIds = added.ReviewAttempts.Select(review => review.AttemptId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new AuthorityArchive
        {
            SchemaVersion = ArchiveSchemaVersion,
            ArchivedAt = added.ArchivedAt,
            RunAttempts = existing.RunAttempts.Where(run => !runIds.Contains(run.AttemptId))
                .Concat(added.RunAttempts).ToList(),
            ReviewAttempts = existing.ReviewAttempts.Where(review => !reviewIds.Contains(review.AttemptId))
                .Concat(added.ReviewAttempts).ToList(),
        };
    }

    /// <summary>
    /// Builds the archive index off the request path (AGT-3109). The card detail
    /// polls history every few seconds; without a warm index the first of those
    /// reads after a restart deserializes every shard while the others wait for
    /// it. Successful shards remain indexed when another shard fails. Only the
    /// failed shards are retried after a bounded delay.
    /// </summary>
    public int WarmArchiveIndex() => ArchiveIndex("warmup").Count;

    internal IReadOnlyList<string> GetIndexedArchiveShardPaths()
    {
        lock (_archiveIndexBuildGate)
            return ArchiveIndex("branch-retention").Keys.ToArray();
    }

    /// <summary>
    /// Expires shards together with their process-local index and read caches.
    /// Wait for a running index build before taking the authority gate, so
    /// warmup does not block unrelated lease and report writes.
    /// </summary>
    internal int DeleteExpiredArchiveShards(DateTimeOffset cutoff)
    {
        var directory = Path.GetDirectoryName(_path);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return 0;

        lock (_archiveIndexBuildGate)
        lock (_gate)
        {
            var deleted = 0;
            foreach (var path in Directory.EnumerateFiles(directory, ArchiveFilePattern))
            {
                if (File.GetLastWriteTimeUtc(path) >= cutoff.UtcDateTime) continue;

                lock (_archiveShardLoadGate)
                {
                    File.Delete(path);
                    if (_archiveIndexFromDisk is { } fromDisk && fromDisk.ContainsKey(path))
                    {
                        var remaining = new Dictionary<string, ArchiveIndexEntry>(fromDisk, FileSystemPathComparer.Instance);
                        remaining.Remove(path);
                        Volatile.Write(ref _archiveIndexFromDisk, remaining);
                    }
                    _archiveWrites.TryRemove(path, out _);
                    Interlocked.Increment(ref _archiveWritesVersion);
                    Volatile.Write(ref _mergedArchiveIndex, null);
                    _archiveIndexFailedShards.Remove(path);
                    _archiveIndexReportedShards.Remove(path);
                    UpdateArchiveIndexRetryTime();
                    InvalidateArchiveShard(path);
                    // A sweep collecting ownership across expiry must retry
                    // against the new archive contents.
                    Volatile.Write(ref _boardSnapshot, _boardSnapshot with
                    {
                        BranchRetentionVersion = _boardSnapshot.BranchRetentionVersion + 1,
                    });
                    deleted++;
                }
            }
            return deleted;
        }
    }

    private IReadOnlyDictionary<string, ArchiveIndexEntry> ArchiveIndex(
        string trigger = "history-read", bool allowBuild = true, bool waitForBuild = true)
    {
        var fromDisk = Volatile.Read(ref _archiveIndexFromDisk);
        if (allowBuild && (fromDisk is null || _utcNow().Ticks >= Volatile.Read(ref _archiveIndexNextRetryTicks)))
        {
            var entered = waitForBuild
                ? EnterArchiveIndexBuildGate()
                : Monitor.TryEnter(_archiveIndexBuildGate);
            if (entered)
            {
                try
                {
                    fromDisk = _archiveIndexFromDisk;
                    if (fromDisk is null || _utcNow().Ticks >= _archiveIndexNextRetryTicks)
                    {
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        fromDisk = BuildArchiveIndexFromDisk(fromDisk);
                        Volatile.Write(ref _archiveIndexFromDisk, fromDisk);
                        _logger.LogInformation(
                            "attempt-authority-archive-index-built trigger={Trigger} shards={ShardCount} failedShards={FailedShards} elapsedMs={ElapsedMs}",
                            trigger, fromDisk.Count, _archiveIndexFailedShards.Count,
                            (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    }
                }
                finally { Monitor.Exit(_archiveIndexBuildGate); }
            }
        }
        return MergeArchiveWrites(fromDisk);
    }

    private bool EnterArchiveIndexBuildGate()
    {
        Monitor.Enter(_archiveIndexBuildGate);
        return true;
    }

    private IReadOnlyDictionary<string, ArchiveIndexEntry> BuildArchiveIndexFromDisk(
        IReadOnlyDictionary<string, ArchiveIndexEntry>? previous)
    {
        var index = previous is null
            ? new Dictionary<string, ArchiveIndexEntry>(FileSystemPathComparer.Instance)
            : new Dictionary<string, ArchiveIndexEntry>(previous, FileSystemPathComparer.Instance);
        if (_path is null)
            return index;
        var directory = Path.GetDirectoryName(_path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return index;
        var paths = previous is null
            ? Directory.EnumerateFiles(directory, ArchiveFilePattern).ToArray()
            : _archiveIndexFailedShards.Where(item => item.Value <= _utcNow())
                .Select(item => item.Key).ToArray();
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                _archiveIndexFailedShards.Remove(path);
                index.Remove(path);
                continue;
            }
            try
            {
                index[path] = IndexArchive(LoadArchive(path));
                _archiveIndexFailedShards.Remove(path);
                _archiveIndexReportedShards.Remove(path);
            }
            catch (InvalidDataException ex)
            {
                _archiveIndexFailedShards[path] = _utcNow().Add(ArchiveIndexRetryDelay);
                if (_archiveIndexReportedShards.Add(path))
                    _logger.LogCritical(ex,
                        "attempt-authority-archive-index-shard-failed path={ArchivePath} error={Error}",
                        path, ex.Message);
            }
        }
        UpdateArchiveIndexRetryTime();
        return index;
    }

    private void UpdateArchiveIndexRetryTime()
    {
        Volatile.Write(ref _archiveIndexNextRetryTicks,
            _archiveIndexFailedShards.Count == 0
                ? long.MaxValue
                : _archiveIndexFailedShards.Values.Min().Ticks);
    }

    private static ArchiveIndexEntry IndexArchive(AuthorityArchive archive)
    {
        var runTaskKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in archive.RunAttempts)
            runTaskKeys.TryAdd(run.AttemptId, run.TaskKey);
        var reviewTaskKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var review in archive.ReviewAttempts)
            reviewTaskKeys.TryAdd(review.AttemptId, review.TaskKey);

        return new(
            archive.RunAttempts.Select(run => run.TaskKey)
                .Concat(archive.ReviewAttempts.Select(review => review.TaskKey))
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            runTaskKeys,
            reviewTaskKeys,
            DeliveryRefs(archive.RunAttempts, archive.ReviewAttempts).ToList());
    }

    private AuthorityArchive LoadArchive(string path) => LoadArchive(path, out _);

    /// <param name="textLength">Characters of the shard text, the basis of its cache size estimate.</param>
    private AuthorityArchive LoadArchive(string path, out long textLength)
    {
        try
        {
            var text = _readArchiveText(path);
            textLength = text.Length;
            var archive = JsonSerializer.Deserialize<AuthorityArchive>(
                text,
                JsonOptions) ?? new AuthorityArchive();
            if (archive.SchemaVersion < 0 || archive.SchemaVersion > ArchiveSchemaVersion)
                throw new UnsupportedAuthoritySchemaException(archive.SchemaVersion);
            archive.RunAttempts ??= [];
            archive.ReviewAttempts ??= [];
            NormalizeRecords(archive.RunAttempts, archive.ReviewAttempts, migrateUnscopedIdempotency: false);
            return archive;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                $"Attempt authority archive '{path}' could not be loaded.",
                ex);
        }
    }

    private void NormalizeRecords(
        IEnumerable<RunAttemptRecord> runs,
        IEnumerable<ReviewAttemptRecord> reviews,
        bool migrateUnscopedIdempotency)
    {
        foreach (var run in runs)
        {
            run.IdempotencyKeys ??= [];
            if (migrateUnscopedIdempotency)
                run.IdempotencyKeys = ExpandLegacyDeliveryKeys(
                    run.IdempotencyKeys, ["acquire", "renew", "release", "write", "evidence", "settle"]);
            run.EvidenceDigests ??= [];
        }
        foreach (var review in reviews)
        {
            review.IdempotencyKeys ??= [];
            if (migrateUnscopedIdempotency)
                review.IdempotencyKeys = ExpandLegacyDeliveryKeys(
                    review.IdempotencyKeys, ["create", "renew", "claim", "settle"]);
            review.Reports ??= [];
            review.ReClaimDeliveries ??= [];
            review.StoredSubject ??= new ReviewSubjectRecord();
            review.SubjectLoader = ResolveSubject;
            if (review.StoredSubject.Digest is null)
                review.StoredSubject.EvidenceDigestInputs ??= [];
        }
    }

    private static string SubjectId(string repositoryId, string sha, string runId, string requirementsHash, string policyHash, IReadOnlyList<string> evidence)
        => "subject_" + Hash(string.Join("\n", [Normalize(repositoryId), sha, Normalize(runId), Normalize(requirementsHash), Normalize(policyHash), .. evidence]))[..24];

    public static string Hash(string value)
    {
        value ??= string.Empty;
        if (value.Length <= HashChunkChars)
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        // AGT-4744: an artifact upload hashes its whole base64 content. Encode
        // it in chunks instead of one UTF-8 copy of the upload; the digest is
        // the same bytes.
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var encoder = Encoding.UTF8.GetEncoder();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(HashChunkChars));
        try
        {
            for (var offset = 0; offset < value.Length; offset += HashChunkChars)
            {
                var chunk = value.AsSpan(offset, Math.Min(HashChunkChars, value.Length - offset));
                var written = encoder.GetBytes(chunk, buffer, flush: offset + chunk.Length == value.Length);
                digest.AppendData(buffer, 0, written);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        return Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
    }

    private const int HashChunkChars = 16 * 1024;
    private static string DeliveryKey(string scope, string key) => $"{scope}:{Normalize(key)}";
    private static string NewId(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N");
    private static ReviewReClaimDeliveryRecord? FindReviewReClaimDelivery(
        ReviewAttemptRecord review,
        string idempotencyKey)
        => review.ReClaimDeliveries.FirstOrDefault(delivery =>
            string.Equals(
                delivery.IdempotencyKey,
                Normalize(idempotencyKey),
                StringComparison.Ordinal));
    private static string ReviewReClaimPayloadHash(
        string executorId,
        string instanceId,
        string previousLeaseId,
        long previousFence,
        string idempotencyKey,
        int? requestedTtlSeconds)
        => Hash(JsonSerializer.Serialize(new
        {
            ExecutorId = executorId,
            InstanceId = instanceId,
            PreviousLeaseId = previousLeaseId,
            PreviousFence = previousFence,
            IdempotencyKey = idempotencyKey,
            RequestedTtlSeconds = requestedTtlSeconds,
        }, JsonOptions));
    private static ReviewLeaseIsolation ReviewLeaseIsolationFor(
        ReviewAttemptRecord review,
        AttemptLeaseRecord lease)
        => ValidReviewLeaseIsolation(review)
            ? new ReviewLeaseIsolation(review.ResourceNamespace!, review.PortBase)
            : CreateReviewLeaseIsolation(review.AttemptId, lease.Fence);
    private static void SetReviewLeaseIsolation(ReviewAttemptRecord review, long fence)
    {
        var isolation = CreateReviewLeaseIsolation(review.AttemptId, fence);
        review.ResourceNamespace = isolation.ResourceNamespace;
        review.PortBase = isolation.PortBase;
    }
    private static bool ValidReviewLeaseIsolation(ReviewAttemptRecord review)
        => !Blank(review.ResourceNamespace)
           && review.PortBase > 0
           && review.PortBase <= ushort.MaxValue - 7;
    private static ReviewLeaseIsolation CreateReviewLeaseIsolation(string attemptId, long fence)
    {
        var safeAttemptId = new string(attemptId
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-')
            .ToArray());
        var resourceNamespace =
            $"review-{safeAttemptId.ToLowerInvariant()}-f{fence}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{attemptId}:{fence}"));
        var slot = BitConverter.ToUInt16(bytes, 0) % 4000;
        return new ReviewLeaseIsolation(resourceNamespace, 24000 + slot * 8);
    }
    private bool KnownAttemptEpoch(long attemptEpoch)
        => attemptEpoch > 0 && attemptEpoch <= _state.AuthorityEpoch;
    private bool MatchesAttemptEpoch(long writeEpoch, long attemptEpoch)
        => writeEpoch == attemptEpoch && KnownAttemptEpoch(attemptEpoch);
    private static bool Terminal(AttemptLifecycleState state) => state is AttemptLifecycleState.Completed or AttemptLifecycleState.Failed or AttemptLifecycleState.Cancelled or AttemptLifecycleState.Superseded;
    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static string Normalize(string? value) => (value ?? string.Empty).Trim();
    private static string? NormalizeNull(string? value) => Blank(value) ? null : value!.Trim();
    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    private static TimeSpan NormalizeTtl(int? seconds)
    {
        var ttl = seconds is > 0 ? TimeSpan.FromSeconds(seconds.Value) : TimeSpan.FromMinutes(2);
        return ttl < MinTtl ? MinTtl : ttl > MaxTtl ? MaxTtl : ttl;
    }

    private static AttemptWriteResult InvalidRun(string message) => new(AttemptWriteStatus.Invalid, string.Empty, message);
    private static AttemptLeaseDto? ToDto(AttemptLeaseRecord? lease) => lease is null ? null : new(
        LeaseId: lease.LeaseId,
        Fence: lease.Fence,
        AuthorityEpoch: lease.AuthorityEpoch,
        ExecutorId: lease.ExecutorId,
        HostId: lease.HostId,
        AcquiredAt: lease.AcquiredAt,
        ExpiresAt: lease.ExpiresAt,
        LastHeartbeat: lease.LastHeartbeat,
        ExecutorDisplayName: lease.ExecutorDisplayName,
        BackendName: lease.BackendName,
        ProcessId: lease.ProcessId,
        ClientId: lease.ClientId,
        LeaseInstanceId: lease.LeaseInstanceId,
        AdoptedByInstanceId: lease.AdoptedByInstanceId,
        WorkerRelease: lease.WorkerRelease,
        SignInPool: lease.SignInPool,
        CapacityWait: lease.CapacityWait);
    private static ReviewSubjectDto ToDto(ReviewSubjectRecord subject) => new(
        SubjectId: subject.SubjectId,
        RepositoryId: subject.RepositoryId,
        ExpectedResultSha: subject.ExpectedResultSha,
        SourceRunAttemptId: subject.SourceRunAttemptId,
        TaskRequirementsHash: subject.TaskRequirementsHash,
        ReviewPolicyHash: subject.ReviewPolicyHash,
        EvidenceDigestInputs: subject.EvidenceDigestInputs,
        CreatedAt: subject.CreatedAt,
        RepositoryUrl: subject.RepositoryUrl,
        ResultRef: subject.ResultRef,
        Plan: subject.Plan,
        CodingHostId: subject.CodingHostId);

    private static ReviewSubjectRecord CopySubjectWithPlan(
        ReviewSubjectRecord subject,
        AgentStudio.TaskServer.Contracts.ReviewPlanDto? plan)
        => new()
        {
            SubjectId = subject.SubjectId,
            RepositoryId = subject.RepositoryId,
            ExpectedResultSha = subject.ExpectedResultSha,
            SourceRunAttemptId = subject.SourceRunAttemptId,
            TaskRequirementsHash = subject.TaskRequirementsHash,
            ReviewPolicyHash = subject.ReviewPolicyHash,
            EvidenceDigestInputs = [.. subject.EvidenceDigestInputs],
            RepositoryUrl = subject.RepositoryUrl,
            ResultRef = subject.ResultRef,
            CodingHostId = subject.CodingHostId,
            Plan = plan,
            CreatedAt = subject.CreatedAt,
        };

    private static readonly JsonSerializerOptions PlanDigestJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// AGT-4655: content digest of a sealed review plan. Two plans with the same
    /// digest hand the executor the same commands, preparation and policy, so a
    /// re-plan between them changes nothing an executor would run.
    /// </summary>
    internal static string? ReviewPlanDigest(AgentStudio.TaskServer.Contracts.ReviewPlanDto? plan)
        => plan is null ? null : Hash(JsonSerializer.Serialize(plan, PlanDigestJsonOptions));

    private static AgentStudio.TaskServer.Contracts.ReviewPlanDto? SealReviewPlan(
        AgentStudio.TaskServer.Contracts.ReviewPlanDto? plan, string sha)
        => plan is null ? null : AgentStudio.TaskServer.Contracts.ReviewLibraryStepPolicy.Seal(
            AgentStudio.TaskServer.Contracts.ReviewPlanResourcePolicy.Apply(plan), sha);
    private static RunAttemptDto ToDto(RunAttemptRecord run) => new(
        AttemptId: run.AttemptId,
        TaskKey: run.TaskKey,
        RepositoryId: run.RepositoryId,
        SourceAttemptId: run.SourceAttemptId,
        State: run.State,
        Lease: ToDto(run.Lease),
        LastFence: run.LastFence,
        AuthorityEpoch: run.AuthorityEpoch,
        CreatedAt: run.CreatedAt,
        TerminalAt: run.TerminalAt,
        ResultSha: run.ResultSha,
        TerminalOutcome: run.TerminalOutcome,
        TerminalReason: run.TerminalReason,
        EvidenceDigests: run.EvidenceDigests,
        ResultEnvelope: run.ResultEnvelope,
        ResultEnvelopeDigest: run.ResultEnvelopeDigest,
        BriefVersion: run.BriefVersion,
        CompletionPending: run.CompletionPending,
        CompletionReceipt: run.CompletionReceipt,
        CompletionPendingSince: run.CompletionPendingSince)
    {
        RouteOrigin = run.RouteOrigin,
    };
    private static ReviewAttemptDto ToDto(ReviewAttemptRecord review) => new(
        AttemptId: review.AttemptId,
        TaskKey: review.TaskKey,
        RepositoryId: review.RepositoryId,
        SourceRunAttemptId: review.SourceRunAttemptId,
        SourceReviewAttemptId: review.SourceReviewAttemptId,
        Subject: ToDto(review.Subject),
        State: review.State,
        Lease: ToDto(review.Lease),
        LastFence: review.LastFence,
        AuthorityEpoch: review.AuthorityEpoch,
        CreatedAt: review.CreatedAt,
        TerminalAt: review.TerminalAt,
        Outcome: review.Outcome,
        FailureClassification: review.FailureClassification,
        TestedResultSha: review.TestedResultSha,
        TerminalReason: review.TerminalReason,
        Reports: review.Reports.Select(ToDto).ToList(),
        LeaseExpiryRecovery: review.LeaseExpiryRecovery) { PlanReaderHold = review.PlanReaderHold };
    private static ReviewReportDeliveryDto ToDto(ReviewReportDeliveryRecord report) => new(
        IdempotencyKey: report.IdempotencyKey,
        Fence: report.Fence,
        AuthorityEpoch: report.AuthorityEpoch,
        MaterializedResultSha: report.MaterializedResultSha,
        Outcome: report.Outcome,
        FailureClassification: report.FailureClassification,
        Reason: report.Reason,
        AuthorityStatus: report.AuthorityStatus,
        ReceivedAt: report.ReceivedAt);
    private static ReviewReportDeliveryRecord ToReport(
        SettleReviewAttemptRequest request,
        AttemptWriteStatus authorityStatus,
        DateTime receivedAt) => new()
    {
        IdempotencyKey = request.Write.IdempotencyKey,
        Fence = request.Write.Fence,
        AuthorityEpoch = request.Write.AuthorityEpoch,
        MaterializedResultSha = Normalize(request.MaterializedResultSha).ToLowerInvariant(),
        Outcome = request.Outcome,
        FailureClassification = NormalizeNull(request.FailureClassification),
        Reason = NormalizeNull(request.Reason),
        AuthorityStatus = authorityStatus,
        ReceivedAt = receivedAt,
    };

    private sealed class AuthorityState
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public long JournalSequence { get; set; }
        public long AuthorityEpoch { get; set; } = 1;
        public DateTime? LastCompactedAt { get; set; }
        public Dictionary<string, long> LastFenceByTask { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<RunAttemptRecord> RunAttempts { get; set; } = [];
        public List<ReviewAttemptRecord> ReviewAttempts { get; set; } = [];
        public Dictionary<string, string> CurrentRunByTask { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CurrentReviewByTask { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ReviewPrioritiesByTask { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ReviewSubjectRecord> CurrentSubjectByTask { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ReviewDaemonRestartRecord> ReviewDaemonRestarts { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class AuthorityDelta
    {
        public long Sequence { get; set; }
        public long AuthorityEpoch { get; set; }
        public DateTime? LastCompactedAt { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, long>? LastFenceByTask { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? CurrentRunByTask { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? CurrentReviewByTask { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, ReviewSubjectRecord>? CurrentSubjectByTask { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? ReviewPrioritiesByTask { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, ReviewDaemonRestartRecord>? ReviewDaemonRestarts { get; set; }
        public List<RunAttemptRecord> ChangedRuns { get; set; } = [];
        public List<ReviewAttemptRecord> ChangedReviews { get; set; } = [];
        public List<RecordPatch> RunPatches { get; set; } = [];
        public List<RecordPatch> ReviewPatches { get; set; } = [];
        public List<string> RemovedRunIds { get; set; } = [];
        public List<string> RemovedReviewIds { get; set; } = [];
    }

    private sealed record RecordPatch(string AttemptId, Dictionary<string, JsonNode?> Fields);

    private sealed record JournalRecoveryIntent(
        long TargetEpoch, long JournalSequence, long? BackupValidBytes, long? ActiveValidBytes);

    private sealed class ReviewDaemonRestartRecord
    {
        public string RunnerId { get; set; } = string.Empty;
        public string HostId { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public DateTime RestartedAt { get; set; }
        public int ReviewsLost { get; set; }
        /// <summary>AGT-3690: this runner's restarts, newest first and bounded by
        /// <see cref="ReviewDaemonRestartHistoryLimit"/>, the newest one included.
        /// Absent from files written before the history existed.</summary>
        public List<ReviewDaemonRestartHistoryRecord> History { get; set; } = [];
    }

    private sealed class ReviewDaemonRestartHistoryRecord
    {
        public string HostId { get; set; } = string.Empty;
        public string InstanceId { get; set; } = string.Empty;
        public DateTime RestartedAt { get; set; }
        public int ReviewsLost { get; set; }
        public List<ReviewRestartLostAttemptRecord> LostAttempts { get; set; } = [];
    }

    private sealed class ReviewRestartLostAttemptRecord
    {
        public string AttemptId { get; set; } = string.Empty;
        public string TaskKey { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }

    private sealed class AuthorityArchive
    {
        public int SchemaVersion { get; set; } = ArchiveSchemaVersion;
        public DateTime ArchivedAt { get; set; }
        public List<RunAttemptRecord> RunAttempts { get; set; } = [];
        public List<ReviewAttemptRecord> ReviewAttempts { get; set; } = [];
    }

    private sealed record ArchiveIndexEntry(
        IReadOnlySet<string> TaskKeys,
        IReadOnlyDictionary<string, string> RunTaskKeys,
        IReadOnlyDictionary<string, string> ReviewTaskKeys,
        IReadOnlyList<AttemptIndexedDeliveryRef> DeliveryRefs);

    private sealed record TerminalAttemptReference(
        string AttemptId,
        bool IsReview,
        DateTime TerminalAt,
        DateTime CreatedAt);

    private sealed class AttemptLeaseRecord
    {
        public string LeaseId { get; set; } = string.Empty;
        public long Fence { get; set; }
        public long AuthorityEpoch { get; set; }
        public string ExecutorId { get; set; } = string.Empty;
        public string HostId { get; set; } = string.Empty;
        public DateTime AcquiredAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime LastHeartbeat { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RunnerProcessInventory? Inventory { get; set; }
        public DateTime? LastSuccessfulReviewHeartbeatAt { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? CodexSteps { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? CodexWaitingSteps { get; set; }
        public string? ExecutorDisplayName { get; set; }
        public string? BackendName { get; set; }
        public int ProcessId { get; set; }
        public string? ClientId { get; set; }
        public string? LeaseInstanceId { get; set; }

        /// <summary>
        /// AGT-5225: the CLI and sign-in this lease runs on. Null on a review
        /// without a Claude step and on leases taken before the field existed.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ProviderLeaseUse? ProviderUse { get; set; }

        /// <summary>
        /// AGT-4805: the daemon instance that adopted this lease at registration
        /// after the instance named by <see cref="ClientId"/> handed it off.
        /// </summary>
        public string? AdoptedByInstanceId { get; set; }

        /// <summary>AGT-4805: release of the adopted worker process, as the adopter reported it.</summary>
        public AgentStudio.TaskServer.Contracts.RunnerReleaseIdentityDto? WorkerRelease { get; set; }

        /// <summary>AGT-5481: sign-in pool the run occupies on its host; null on leases written before it.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SignInPool { get; set; }

        /// <summary>AGT-5481: the wait for a provider sign-in that the last heartbeat reported.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RunCapacityWaitDto? CapacityWait { get; set; }
    }

    private sealed class RunAttemptRecord
    {
        public bool CompletionPending { get; set; }
        /// <summary>When <see cref="CompletionPending"/> was set; null on records written before AGT-4774.</summary>
        public DateTime? CompletionPendingSince { get; set; }
        public RemoteRunCompletionResponse? CompletionReceipt { get; set; }
        public ReviewPlanFailure? PlanFailure { get; set; }
        public string? BriefVersion { get; set; }
        // Persist the final route with the fence, before the card moves or its start event is written.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SelectionRoute? AdmittedRoute { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AgentStudio.TaskServer.Contracts.SessionRouteOrigin? RouteOrigin { get; set; }
        public string AttemptId { get; set; } = string.Empty;
        public string TaskKey { get; set; } = string.Empty;
        public string RepositoryId { get; set; } = string.Empty;
        public string? SourceAttemptId { get; set; }
        public AttemptLifecycleState State { get; set; }
        public AttemptLeaseRecord? Lease { get; set; }
        public long LastFence { get; set; }
        public long AuthorityEpoch { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? TerminalAt { get; set; }
        public string? ResultSha { get; set; }
        public string? TerminalOutcome { get; set; }
        public string? TerminalReason { get; set; }
        public List<string> EvidenceDigests { get; set; } = [];
        public AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope? ResultEnvelope { get; set; }
        public string? ResultEnvelopeDigest { get; set; }
        public HashSet<string> IdempotencyKeys { get; set; } = [];
    }

    private sealed class ReviewAttemptRecord
    {
        public ReviewPlanFailure? PlanFailure { get; set; }
        public string Priority { get; set; } = "normal";
        public string AttemptId { get; set; } = string.Empty;
        public string TaskKey { get; set; } = string.Empty;
        public string RepositoryId { get; set; } = string.Empty;
        public string SourceRunAttemptId { get; set; } = string.Empty;
        public string? SourceReviewAttemptId { get; set; }
        private ReviewSubjectRecord _subject = new();
        [JsonIgnore]
        public Func<ReviewSubjectRecord, ReviewSubjectRecord>? SubjectLoader { get; set; }
        [JsonPropertyName("subject")]
        public ReviewSubjectRecord StoredSubject
        {
            get => _subject;
            set => _subject = value;
        }
        [JsonIgnore]
        public ReviewSubjectRecord Subject
        {
            get
            {
                if (_subject.Digest is not null && _subject.SubjectId.Length == 0 && SubjectLoader is not null)
                    _subject = SubjectLoader(_subject);
                return _subject;
            }
            set => _subject = value;
        }
        public AttemptLifecycleState State { get; set; }
        public AttemptLeaseRecord? Lease { get; set; }
        public long LastFence { get; set; }
        public long AuthorityEpoch { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? TerminalAt { get; set; }
        public ReviewTerminalOutcome? Outcome { get; set; }
        public string? FailureClassification { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? DiagnosisRetryAllowed { get; set; }
        public string? TestedResultSha { get; set; }
        public string? TerminalReason { get; set; }
        public DateTime? ClaimDeferredUntil { get; set; }
        public List<ReviewExecutorDeferral> ExecutorDeferrals { get; set; } = [];
        public DateTime? DeferredUntilFor(string executorId) =>
            Later(ClaimDeferredUntil, ExecutorDeferrals.Find(entry => Same(entry.ExecutorId, executorId.Trim()))?.Until);
        public string? CurrentClaimDeliveryKey { get; set; }
        public string? ResourceNamespace { get; set; }
        public int PortBase { get; set; }
        public HashSet<string> IdempotencyKeys { get; set; } = [];
        public List<ReviewReClaimDeliveryRecord> ReClaimDeliveries { get; set; } = [];
        public List<ReviewReportDeliveryRecord> Reports { get; set; } = [];

        /// <summary>UTC time the bounded-backoff infrastructure retry becomes due, or
        /// null while none is scheduled. See <see cref="ScheduleReviewInfrastructureRetry"/>.</summary>
        public DateTime? PendingInfrastructureRetryAt { get; set; }

        public DateTime? CapabilityBlockedSince { get; set; }
        public IReadOnlyList<string>? MissingCapabilities { get; set; }

        public int? PendingInfrastructureRetryNumber { get; set; }
        public string? PendingInfrastructureRetryReason { get; set; }
        public ReviewPlanReaderHold? PlanReaderHold { get; set; }
        public ReviewLeaseExpiryRecovery? LeaseExpiryRecovery { get; set; }
    }

    private sealed record ReviewExecutorDeferral(string ExecutorId, DateTime Until);

    private sealed class ReviewReClaimDeliveryRecord
    {
        public string IdempotencyKey { get; set; } = string.Empty;
        public string PayloadHash { get; set; } = string.Empty;
        [JsonIgnore]
        public ReviewAttemptDto? ReviewAttempt { get; set; }
        [JsonPropertyName("reviewAttempt")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ReviewAttemptDto? LegacyReviewAttempt { get; set; }
        public string? ReviewAttemptDigest { get; set; }
        public string ResourceNamespace { get; set; } = string.Empty;
        public int PortBase { get; set; }
    }

    private sealed class ReviewReportDeliveryRecord
    {
        public string IdempotencyKey { get; set; } = string.Empty;
        public long Fence { get; set; }
        public long AuthorityEpoch { get; set; }
        public string MaterializedResultSha { get; set; } = string.Empty;
        public ReviewTerminalOutcome Outcome { get; set; }
        public string? FailureClassification { get; set; }
        public string? Reason { get; set; }
        public AttemptWriteStatus AuthorityStatus { get; set; }
        public DateTime ReceivedAt { get; set; }
    }

    private sealed class ReviewSubjectRecord
    {
        [JsonIgnore]
        public string? Digest { get; set; }
        public string SubjectId { get; set; } = string.Empty;
        public string RepositoryId { get; set; } = string.Empty;
        public string ExpectedResultSha { get; set; } = string.Empty;
        public string SourceRunAttemptId { get; set; } = string.Empty;
        public string TaskRequirementsHash { get; set; } = string.Empty;
        public string ReviewPolicyHash { get; set; } = string.Empty;
        public List<string> EvidenceDigestInputs { get; set; } = [];
        public string? RepositoryUrl { get; set; }
        public string? ResultRef { get; set; }
        public string? CodingHostId { get; set; }
        public AgentStudio.TaskServer.Contracts.ReviewPlanDto? Plan { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    private sealed class ReviewSubjectPayload
    {
        public ReviewSubjectPayload() { }
        public ReviewSubjectPayload(ReviewSubjectRecord subject)
        {
            SubjectId = subject.SubjectId;
            RepositoryId = subject.RepositoryId;
            ExpectedResultSha = subject.ExpectedResultSha;
            SourceRunAttemptId = subject.SourceRunAttemptId;
            TaskRequirementsHash = subject.TaskRequirementsHash;
            ReviewPolicyHash = subject.ReviewPolicyHash;
            EvidenceDigestInputs = subject.EvidenceDigestInputs;
            RepositoryUrl = subject.RepositoryUrl;
            ResultRef = subject.ResultRef;
            CodingHostId = subject.CodingHostId;
            Plan = subject.Plan;
            CreatedAt = subject.CreatedAt;
        }
        public string SubjectId { get; set; } = string.Empty;
        public string RepositoryId { get; set; } = string.Empty;
        public string ExpectedResultSha { get; set; } = string.Empty;
        public string SourceRunAttemptId { get; set; } = string.Empty;
        public string TaskRequirementsHash { get; set; } = string.Empty;
        public string ReviewPolicyHash { get; set; } = string.Empty;
        public List<string> EvidenceDigestInputs { get; set; } = [];
        public string? RepositoryUrl { get; set; }
        public string? ResultRef { get; set; }
        public string? CodingHostId { get; set; }
        public AgentStudio.TaskServer.Contracts.ReviewPlanDto? Plan { get; set; }
        public DateTime CreatedAt { get; set; }
        public ReviewSubjectRecord ToRecord(string? digest = null) => new()
        {
            Digest = digest,
            SubjectId = SubjectId,
            RepositoryId = RepositoryId,
            ExpectedResultSha = ExpectedResultSha,
            SourceRunAttemptId = SourceRunAttemptId,
            TaskRequirementsHash = TaskRequirementsHash,
            ReviewPolicyHash = ReviewPolicyHash,
            // A cached payload is shared; each record gets its own list.
            EvidenceDigestInputs = [.. EvidenceDigestInputs ?? []],
            RepositoryUrl = RepositoryUrl,
            ResultRef = ResultRef,
            CodingHostId = CodingHostId,
            Plan = Plan,
            CreatedAt = CreatedAt,
        };
    }

    private sealed class ReviewSubjectReferenceConverter : JsonConverter<ReviewSubjectRecord>
    {
        public override ReviewSubjectRecord Read(ref Utf8JsonReader reader, Type typeToConvert,
            JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.TryGetProperty("digest", out var digest))
                return new ReviewSubjectRecord { Digest = digest.GetString() };
            return (document.RootElement.Deserialize<ReviewSubjectPayload>(options)
                ?? new ReviewSubjectPayload()).ToRecord();
        }

        public override void Write(Utf8JsonWriter writer, ReviewSubjectRecord value,
            JsonSerializerOptions options)
        {
            if (value.Digest is null)
                throw new InvalidDataException("Attempt authority subject was not externalized before persistence.");
            writer.WriteStartObject();
            writer.WriteString("digest", value.Digest);
            writer.WriteEndObject();
        }
    }
}
