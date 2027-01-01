using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Tasks;

/// <summary>
/// Per-job append-mostly writer + reader for <c>logs/timeline.jsonl</c>,
/// the unified event ledger described in ADR-0049.
///
/// <para>
/// One row per event, JSONL so a torn write costs at most one event
/// rather than a corrupted document - same shape contract as
/// <see cref="TaskSessionLog"/>. Writes are best-effort: persistence is
/// observability, not a state-machine input, so a write failure logs and
/// returns false rather than throwing.
/// </para>
///
/// <para>
/// Callers pass the job folder path directly. The class deliberately does
/// not route through <see cref="TaskScannerService.FindJob"/> - many of the
/// producers (the runner, the review-decision orchestrator, the pipeline
/// step recorder) already hold the <see cref="TaskInfo"/> for the row they
/// are about to emit, and threading a scanner lookup through every call
/// site would add cost and a stale-folder failure mode that the existing
/// callers do not have today.
/// </para>
/// </summary>
public sealed class TimelineLog : IDisposable, AgentStudio.Diagnostics.IBoundedCacheOwner
{
    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Limits of the results derived per card (AGT-5681): one result per card
    /// and derivation, mostly under one kilobyte. The four derivations over
    /// about 5,600 cards keep some 22,000 results.
    /// </summary>
    internal const long DefaultDerivedBudgetBytes = 64L * 1024 * 1024;
    internal const int DefaultDerivedEntries = 131_072;

    private static readonly LogDerivation<TimelineEvent, IReadOnlyList<TimelineEvent>> IntegrationWaits =
        Selection("integration-waits", e =>
            e.Kind is TimelineEventKinds.IntegrationQuarantineWait or TimelineEventKinds.IntegrationSucceeded
            || e.Kind == TimelineEventKinds.LaneChanged && e.Details?.GetValueOrDefault("to") == TaskStates.Archive);

    /// <summary>One lane change of a card. <c>From</c> and <c>To</c> are null when the event does not name them.</summary>
    internal readonly record struct LaneMove(DateTime At, string? From, string? To);

    /// <summary>The lane changes of one card in ledger order, without the text and other details of the events.</summary>
    internal static readonly LogDerivation<TimelineEvent, IReadOnlyList<LaneMove>> LaneMoves = new("lane-moves",
        events => events.Where(e => e.Kind == TimelineEventKinds.LaneChanged)
            .Select(e => new LaneMove(e.Ts, e.Details?.GetValueOrDefault("from"), e.Details?.GetValueOrDefault("to")))
            .ToArray(),
        moves => 24 + moves.Sum(move => 80L + 2 * ((move.From?.Length ?? 0) + (move.To?.Length ?? 0))));

    private readonly LogDerivedCache _derived;

    /// <summary>The events weekly hold reporting uses, kept while the ledger is unchanged.</summary>
    internal IReadOnlyList<TimelineEvent> ReadIntegrationWaitHistory(string jobFolderPath,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
        => ReadDerived(jobFolderPath, IntegrationWaits, callerFile, callerMember);

    /// <summary>
    /// A result derived from the ledger of one card, kept until the ledger
    /// file changes (AGT-5681). It equals the derivation of a fresh
    /// <see cref="ReadAll"/>. A background pass over many cards uses this:
    /// together their parsed ledgers do not fit in the log cache.
    /// </summary>
    internal TResult ReadDerived<TResult>(string jobFolderPath, LogDerivation<TimelineEvent, TResult> derivation,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
        => string.IsNullOrWhiteSpace(jobFolderPath)
            ? derivation.Derive([])
            : _derived.Get(Path.GetFullPath(TaskPaths.TimelineLog(jobFolderPath)), derivation,
                () => ReadAll(jobFolderPath, callerFile, callerMember));

    /// <summary>A derivation that keeps the events <paramref name="matches"/> selects, in ledger order.</summary>
    internal static LogDerivation<TimelineEvent, IReadOnlyList<TimelineEvent>> Selection(
        string name, Func<TimelineEvent, bool> matches)
        => new(name, events => Array.AsReadOnly(events.Where(matches).ToArray()),
            events => events.Sum(EstimatedBytes));

    // UTF-16 text plus the headers of the event, its strings and its details.
    // A stored null overrides the non-null defaults of the record.
    private static long EstimatedBytes(TimelineEvent evt)
    {
        return 200 + 2 * (Text(evt.Kind) + Text(evt.Actor) + Text(evt.Summary) + Text(evt.RunId)
                + Text(evt.PayloadRef) + Text(evt.DelegatedBy))
            + (evt.Details?.Sum(pair => 80 + 2 * (Text(pair.Key) + Text(pair.Value))) ?? 0);

        static long Text(string? value) => value?.Length ?? 0;
    }

    public void Dispose() => _derived.Clear();

    private readonly ILogger<TimelineLog> _logger;

    private readonly AgentStudio.Management.StructureHistoryBuffer? _structure;

    private readonly AppendOnlyLogCache _logCache;

    private long _version;

    /// <summary>
    /// Advances after every append through this log and after every watched
    /// change of a timeline file. It covers all cards; a reader that needs to
    /// know which card changed compares the files.
    /// </summary>
    internal long Version => Interlocked.Read(ref _version);

    /// <summary>Watcher hook for timeline writes that do not pass <see cref="Append(string, TimelineEvent)"/>.</summary>
    internal void NotePathChanged(string path)
    {
        if (string.Equals(Path.GetFileName(path), TaskPaths.TimelineLogFileName, StringComparison.OrdinalIgnoreCase))
            Interlocked.Increment(ref _version);
    }

    public TimelineLog(ILogger<TimelineLog> logger, AgentStudio.Management.StructureHistoryBuffer? structure = null,
        AppendOnlyLogCache? logCache = null)
        : this(logger, structure, logCache, new LogDerivedCache(DefaultDerivedBudgetBytes, DefaultDerivedEntries))
    {
    }

    internal TimelineLog(ILogger<TimelineLog> logger, AgentStudio.Management.StructureHistoryBuffer? structure,
        AppendOnlyLogCache? logCache, LogDerivedCache derived)
    {
        _logger = logger;
        _structure = structure;
        _logCache = logCache ?? new AppendOnlyLogCache();
        _derived = derived;
    }

    /// <summary>
    /// The log cache for the memory monitor (AGT-5414). The host shares one
    /// cache with the orchestrator journal, so only this owner reports it.
    /// </summary>
    public IEnumerable<AgentStudio.Diagnostics.BoundedCacheReading> BoundedCaches()
    {
        var cache = _logCache.Statistics();
        yield return new AgentStudio.Diagnostics.BoundedCacheReading(nameof(AppendOnlyLogCache), "logs",
            cache.Entries, cache.UsedBytes, cache.BudgetBytes, null,
            "the append-only JSONL log, read from the start of its window",
            cache.Hits, cache.Misses, cache.Evictions).WithCallers(_logCache.Callers());
        yield return AgentStudio.Diagnostics.BoundedCacheReading.Of(nameof(TimelineLog), "derived", _derived,
            "the card's timeline through AppendOnlyLogCache");
    }

    /// <summary>
    /// Convenience overload used by most producers. Stamps <see cref="DateTime.UtcNow"/>
    /// at the call site and forwards to <see cref="Append(string, TimelineEvent)"/>.
    /// </summary>
    public bool Append(string jobFolderPath, string kind, string actor, string summary, string? runId = null, string? payloadRef = null, Dictionary<string, string>? details = null)
        => Append(jobFolderPath, new TimelineEvent
        {
            Ts = DateTime.UtcNow,
            Kind = kind,
            Actor = actor,
            Summary = summary ?? string.Empty,
            RunId = runId,
            PayloadRef = payloadRef,
            Details = details,
        });

    /// <summary>
    /// Append one event to <c>logs/timeline.jsonl</c>. The job folder is
    /// created if missing; we do **not** refuse-on-missing-folder the way
    /// <see cref="Runner.OrchestratorChatLog"/> does, because the timeline
    /// is the canonical record (ADR-0049) and silently dropping an
    /// escalation event because the folder was racing a move would defeat
    /// the point. The chat log can drop a duplicate line; the timeline
    /// must not drop the underlying event. During an operator agent session
    /// the event is attributed to that session (<see cref="OperatorActorScope"/>).
    /// </summary>
    public bool Append(string jobFolderPath, TimelineEvent evt)
        => Append(jobFolderPath, evt, null);

    internal bool Append(string jobFolderPath, TimelineEvent evt, Predicate<TimelineEvent>? matchesReceipt)
    {
        if (string.IsNullOrWhiteSpace(jobFolderPath) || evt == null) return false;
        evt = OperatorActorScope.Attribute(evt);
        try
        {
            Directory.CreateDirectory(TaskPaths.LogsDir(jobFolderPath));
            var path = TaskPaths.TimelineLog(jobFolderPath);
            if (matchesReceipt is null)
            {
                var line = JsonSerializer.Serialize(evt, WriteOpts) + Environment.NewLine;
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            else
                DurableJsonlProjection.AppendOnce(path, evt, matchesReceipt, WriteOpts, ReadOpts);
            Interlocked.Increment(ref _version);
            if (evt.Kind == TimelineEventKinds.IntegrationSucceeded)
                _structure?.Add(new(evt.Ts, "task timeline", "delivery-integrated", Path.GetFileName(jobFolderPath)));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "TimelineLog: failed to append {Kind} for {Folder}", evt.Kind, jobFolderPath);
            return false;
        }
    }

    /// <summary>
    /// Read the timeline for one job. Tolerant to torn / malformed
    /// trailing lines (skipped silently) - same contract as
    /// <see cref="TaskSessionLog.ReadSessionEvents"/>.
    /// <para>
    /// The ledger has no size cap and many callers read it per card per
    /// tick, so the read is bounded to the newest
    /// <see cref="BoundedFileRead.LedgerBytes"/> (AGT-2991). A normal
    /// timeline is a small fraction of that and is returned whole; a larger
    /// one yields its newest complete events and a warning.
    /// </para>
    /// <para>
    /// The parsed events and the read position are kept in the shared
    /// <see cref="AppendOnlyLogCache"/>, so a repeated read of an unchanged
    /// ledger reads no bytes and one after an append reads only the new bytes
    /// (AGT-4796).
    /// </para>
    /// </summary>
    public List<TimelineEvent> ReadAll(string jobFolderPath,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
        => ReadRecent(jobFolderPath, BoundedFileRead.LedgerBytes, callerFile, callerMember);

    internal List<TimelineEvent> ReadRecent(string jobFolderPath, int maxBytes,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
        => ReadRecent(jobFolderPath, maxBytes, new CacheCaller(callerFile, callerMember), out _);

    internal IEnumerable<TimelineEvent> ReadLaneHistory(string jobFolderPath,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        ReadHistory(jobFolderPath, row => row.Kind is TimelineEventKinds.PromptCreated or TimelineEventKinds.LaneChanged,
            callerFile, callerMember);

    internal IEnumerable<TimelineEvent> ReadHistory(string jobFolderPath, Func<TimelineEvent, bool> matches,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
    {

        try
        {
            var recent = ReadRecent(jobFolderPath, BoundedFileRead.LedgerBytes,
                new CacheCaller(callerFile, callerMember), out var truncated);
            return truncated ? ReadFullHistory() : recent.Where(matches);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A concurrent lane move can remove the indexed path while the report reads it.
            return [];
        }

        IEnumerable<TimelineEvent> ReadFullHistory()
        {
            using var stream = OpenTimeline();
            if (stream is null) yield break;
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
                if (ParseEvent(line) is { } row && matches(row))
                    yield return row;
        }

        FileStream? OpenTimeline()
        {
            try
            {
                return new FileStream(TaskPaths.TimelineLog(jobFolderPath), FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A concurrent lane move can remove the indexed path while the report reads it.
                return null;
            }
        }
    }

    private List<TimelineEvent> ReadRecent(string jobFolderPath, int maxBytes, CacheCaller caller, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrWhiteSpace(jobFolderPath)) return [];
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        var path = TaskPaths.TimelineLog(jobFolderPath);
        var key = "timeline:" + Path.GetFullPath(path);
        if (!File.Exists(path))
        {
            _logCache.Forget(key);
            return [];
        }
        var read = _logCache.Read(key, [new LogPart(path)], maxBytes, ParseEvent, caller);
        truncated = read.Truncated;
        if (truncated && maxBytes == BoundedFileRead.LedgerBytes)
            _logger.LogWarning(
                "TimelineLog: {Path} exceeds {MaxBytes} bytes; reading the newest events only",
                path, BoundedFileRead.LedgerBytes);
        return read.Rows;
    }

    private static TimelineEvent? ParseEvent(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<TimelineEvent>(line, ReadOpts);
        }
        catch (Exception __ex)
        {
            SilentCatch.Note(__ex, "TimelineLog: Best-effort: skip torn / malformed lines.");
            // Best-effort: skip torn / malformed lines.
            return null;
        }
    }
}
