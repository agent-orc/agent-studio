using AgentStudio.DecisionRecords;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Runner;

/// <summary>
/// The per-project chronological log of orchestrator activity. A project may
/// still have the legacy <c>.orchestrator/orchestrator.jsonl</c> until it rolls
/// over or is collected as workspace evidence. The published history is
/// <c>.orchestrator-journal/index-v1</c> and the numbered JSONL byte segments
/// it references, outside the transition batch's runtime exclusions.
/// </summary>
/// <remarks>
/// The index identifies the last published segment number (normally decimal).
/// Read <c>0000000001.jsonl</c> through that number in order as one UTF-8 byte
/// stream. A record can span segments. Indexed history takes precedence over
/// any legacy file left behind by an interrupted local migration. An artifact
/// commit leaves the preceding readable history in place if any required
/// replacement file cannot be published.
/// </remarks>
public class OrchestratorLog
{
    internal const string JournalDirectory = ".orchestrator-journal";
    internal const string LegacyRelativePath = ".orchestrator/orchestrator.jsonl";
    internal const string IndexName = "index-v1";

    /// <summary>
    /// Newest journal bytes read for <see cref="ReadLatest"/>. At the measured
    /// average of 800 bytes per entry (AGT-4821) 2 MiB hold about 2,600
    /// entries, more than the 500 the workspace feed shows.
    /// </summary>
    public const long RecentWindowBytes = 2L * 1024 * 1024;
    private const string IndexTempRelativePath = ".orchestrator/orchestrator-journal-index.tmp";
    private static readonly object[] JournalGates = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    private readonly ILogger<OrchestratorLog> _logger;
    private readonly long _maximumFileBytes;
    private readonly string? _workspaceRoot;
    private readonly AppendOnlyLogCache _logCache;
    private readonly StudioDecisionStore? _decisions;

    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public OrchestratorLog(ILogger<OrchestratorLog> logger, IConfiguration? configuration = null,
        AppendOnlyLogCache? logCache = null, StudioDecisionStore? decisions = null)
    {
        _logger = logger;
        _maximumFileBytes = MaximumArtifactFileBytes(configuration);
        _workspaceRoot = configuration?["TaskRepository"];
        _logCache = logCache ?? new AppendOnlyLogCache(configuration);
        _decisions = decisions;
    }

    internal static long MaximumArtifactFileBytes(IConfiguration? configuration) => Math.Clamp(
        configuration?.GetValue<long?>("WorkspaceArtifacts:MaximumFileBytes") ?? 5L * 1024 * 1024,
        1L, 95L * 1024 * 1024);

    /// <summary>
    /// Append a single entry. A write failure is logged and returned to the
    /// caller so the journal never terminates a runtime decision.
    /// </summary>
    public bool Append(string watchPath, OrchestratorLogEntry entry)
        => Append(watchPath, entry, null);

    internal bool Append(string watchPath, OrchestratorLogEntry entry, Predicate<OrchestratorLogEntry>? matchesReceipt,
        StudioDecisionDecider? decider = null)
    {
        if (string.IsNullOrWhiteSpace(watchPath)) return false;
        try
        {
            lock (JournalGates[GateIndex(watchPath)])
            {
                return AppendEntry(watchPath, entry, matchesReceipt, decider);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to append orchestrator log entry under {WatchPath}", watchPath);
            return false;
        }
    }

    internal string? OpenModelDecision(TaskInfo card, string correlation, string question) =>
        _decisions?.Open(StudioDecisionWriter.Source("orchestrator-model", correlation), card.ProjectName,
            question, DateTime.UtcNow, card.Key ?? card.Id);

    internal void SettleModelDecision(string? id, string choice, string? reason)
    {
        if (id is not null)
            _decisions?.Append(id, "verdict", StudioDecisionWriter.Step("orchestrator-model", DateTime.UtcNow,
                choice, reason, "Orchestrator", "engine"));
    }

    private bool AppendEntry(string watchPath, OrchestratorLogEntry entry, Predicate<OrchestratorLogEntry>? matchesReceipt,
        StudioDecisionDecider? decider)
    {
        var directory = Path.Combine(watchPath, JournalDirectory);
        var legacy = Path.Combine(watchPath, LegacyRelativePath);
        var index = ReadIndex(directory);
        var last = index.Last;
        var durable = matchesReceipt != null;
        // Replays still seal a torn tail and retry any failed durability flush.
        var alreadyPublished = matchesReceipt != null
            && ReadEntries(watchPath, directory, legacy, last, requireComplete: true,
                new CacheCaller(nameof(OrchestratorLog), nameof(Append))).Rows.Any(matchesReceipt.Invoke);
        if (alreadyPublished || entry.Kind != OrchestratorLogKinds.Decision || entry.DecisionId is not null || _decisions is null)
            return Save(entry);

        var project = _decisions.ProjectForStorage(watchPath);
        var identity = entry.ReceiptId ?? StudioDecisionWriter.Source("entry", entry.JobId, entry.Ts.ToString("O"), entry.Summary);
        var source = StudioDecisionWriter.Source("orchestrator-journal", Path.GetFullPath(watchPath), entry.Topic, identity);
        var step = StudioDecisionWriter.Step("orchestrator-journal", entry.Ts, entry.Summary, entry.Reasoning,
            "Orchestrator", "engine");
        if (decider is not null) step = step with { Deciders = [decider] };
        return _decisions.WriteChoice(source, project, entry.Summary, entry.JobId, step,
            id => Save(entry with { DecisionId = id })) is not null;

        bool Save(OrchestratorLogEntry value)
        {
            byte[] line = alreadyPublished ? [] : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, WriteOpts) + "\n");
            if (last == 0 && !IsWorkspaceProject(watchPath)
                && TryAppendWithinLimit(legacy, line, _maximumFileBytes, FileMode.OpenOrCreate, durable))
                return true;

            if (last == 0 && File.Exists(legacy))
            {
                index = PrepareForEvidence(watchPath, _maximumFileBytes, migrateSmall: true);
                last = index.Last;
            }

            if (last != 0 && TryAppendWithinLimit(SegmentPath(directory, last), line, _maximumFileBytes, FileMode.Open, durable))
                return true;

            using var pending = new MemoryStream();
            if (last != 0 && NeedsNewline(SegmentPath(directory, last))) pending.WriteByte((byte)'\n');
            pending.Write(line);
            pending.Position = 0;
            PublishSegments(watchPath, directory, index, pending, _maximumFileBytes);
            return true;
        }
    }

    /// <summary>
    /// Read all published entries, oldest first, skipping malformed lines.
    /// The parsed entries and the read position are kept in the shared
    /// <see cref="AppendOnlyLogCache"/>, so a repeated read of an unchanged
    /// journal reads no segment bytes and one after an append reads only the
    /// new bytes (AGT-4796). Callers that need the whole history, such as the
    /// duplicate checks before an append, use this read.
    /// </summary>
    public List<OrchestratorLogEntry> Read(string watchPath,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
        => Read(watchPath, long.MaxValue, new CacheCaller(callerFile, callerMember)).Rows;

    /// <summary>
    /// The newest <paramref name="count"/> entries, oldest first (AGT-4821).
    /// Reads only the newest <see cref="RecentWindowBytes"/> of the journal,
    /// or serves them from a cached whole read; when that window holds fewer
    /// entries and older content exists, the whole journal is read.
    /// </summary>
    public List<OrchestratorLogEntry> ReadLatest(string watchPath, int count,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var recent = Read(watchPath, RecentWindowBytes, new CacheCaller(callerFile, callerMember));
        var rows = recent.Rows.Count < count && recent.Truncated ? Read(watchPath, callerFile, callerMember) : recent.Rows;
        return rows.Count > count ? rows.GetRange(rows.Count - count, count) : rows;
    }

    /// <summary>
    /// Version of the published journal: its last segment number and the
    /// length and write time of the file that receives the next entry. The
    /// journal is append-only, so every published entry changes it, also one
    /// written by another process. Read it before the entries.
    /// </summary>
    internal string ReadVersion(string watchPath)
    {
        if (string.IsNullOrWhiteSpace(watchPath)) return "";
        lock (JournalGates[GateIndex(watchPath)])
        {
            var directory = Path.Combine(watchPath, JournalDirectory);
            var legacy = new FileInfo(Path.Combine(watchPath, LegacyRelativePath));
            var last = 0;
            try { last = ReadIndex(directory).Last; }
            catch (Exception ex) when (legacy.Exists && ex is FileNotFoundException or InvalidDataException)
            {
                // Read falls back to the legacy file in this case.
                SilentCatch.Note(ex, "OrchestratorLog: version of an incomplete journal index");
            }
            var file = last == 0 ? legacy : new FileInfo(SegmentPath(directory, last));
            return file.Exists
                ? string.Create(CultureInfo.InvariantCulture, $"{last}:{file.Length}:{file.LastWriteTimeUtc.Ticks}:{legacy.Exists}")
                : string.Create(CultureInfo.InvariantCulture, $"{last}:missing:{legacy.Exists}");
        }
    }

    private LogRows<OrchestratorLogEntry> Read(string watchPath, long windowBytes, CacheCaller caller)
    {
        if (string.IsNullOrWhiteSpace(watchPath)) return new([], false);
        lock (JournalGates[GateIndex(watchPath)])
        {
            var directory = Path.Combine(watchPath, JournalDirectory);
            var legacy = Path.Combine(watchPath, LegacyRelativePath);
            var hasSource = File.Exists(legacy);
            try
            {
                return ReadEntries(watchPath, directory, legacy, ReadIndex(directory).Last, requireComplete: hasSource, caller, windowBytes);
            }
            catch (Exception ex) when (hasSource && ex is FileNotFoundException or InvalidDataException)
            {
                return ReadEntries(watchPath, directory, legacy, 0, requireComplete: true, caller, windowBytes);
            }
        }
    }

    /// <summary>
    /// Reads the legacy file, or segments 1 through <paramref name="last"/> as
    /// one byte stream. Without <paramref name="requireComplete"/>, a missing
    /// segment of an artifact checkout breaks any record spanning the gap.
    /// </summary>
    private LogRows<OrchestratorLogEntry> ReadEntries(string watchPath, string directory, string legacy, int last,
        bool requireComplete, CacheCaller caller, long windowBytes = long.MaxValue)
    {
        var key = "orchestrator:" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(watchPath));
        if (last == 0)
        {
            try { return _logCache.Read(key, [new LogPart(legacy)], windowBytes, ParseEntry, caller); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                _logCache.Forget(key);
                return new([], false);
            }
        }
        var parts = new LogPart[last];
        for (var number = 1; number <= last; number++)
            parts[number - 1] = new LogPart(SegmentPath(directory, number), Optional: !requireComplete);
        return _logCache.Read(key, parts, windowBytes, ParseEntry, caller);
    }

    private static OrchestratorLogEntry? ParseEntry(string line)
    {
        try { return JsonSerializer.Deserialize<OrchestratorLogEntry>(line, ReadOpts); }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "OrchestratorLog: skip torn or malformed lines.");
            return null;
        }
    }

    /// <summary>
    /// Publish the legacy bytes as a complete set before removing their source.
    /// Callers hold the journal gate through staging and the Git commit, which
    /// may reread working-tree content for a path-scoped commit.
    /// </summary>
    internal static JournalIndex PrepareForEvidence(string watchPath, long limit, bool migrateSmall)
    {
        var directory = Path.Combine(watchPath, JournalDirectory);
        var legacy = Path.Combine(watchPath, LegacyRelativePath);
        var index = ReadIndex(directory, allowIncomplete: true);
        if (index.UnavailablePart != null) return index;
        var temporary = Path.Combine(watchPath, IndexTempRelativePath);
        if (File.Exists(temporary)) File.Delete(temporary);
        if (index.Last != 0)
        {
            RemoveUnpublishedSegments(directory, index.Last);
            if (index.Bank == null && index.Last.ToString(CultureInfo.InvariantCulture).Length > limit)
                index = PublishIndex(watchPath, directory, index, index.Last, limit);
            // A surviving source belongs to an interrupted migration. The
            // committer finalizes it only after checking the replacement.
            return index;
        }

        if (!File.Exists(legacy) || (!migrateSmall && new FileInfo(legacy).Length <= limit))
            return default;

        using (var source = File.OpenRead(legacy)) index = PublishSegments(watchPath, directory, default, source, limit);
        File.Delete(legacy);
        return index;
    }

    internal static void FinishInterruptedMigration(string directory, string legacy, int last)
    {
        // A complete set of names alone does not prove that the legacy bytes
        // survived. Later appends may extend the final migrated segment.
        using (var source = File.OpenRead(legacy))
        using (var segments = new SegmentStream(directory, last))
        {
            var original = new byte[64 * 1024];
            var replacement = new byte[original.Length];
            int count;
            while ((count = source.Read(original)) > 0)
            {
                segments.ReadExactly(replacement, 0, count);
                if (!original.AsSpan(0, count).SequenceEqual(replacement.AsSpan(0, count)))
                    throw new InvalidDataException($"Indexed journal differs from its legacy source at {legacy}");
            }
        }
        FlushPublishedIndex(directory);
        File.Delete(legacy);
    }

    private static JournalIndex PublishSegments(string watchPath, string directory, JournalIndex previous, Stream source, long limit)
    {
        Directory.CreateDirectory(directory);
        RemoveUnpublishedSegments(directory, previous.Last);
        var next = WriteSegments(directory, previous.Last, source, limit);
        return PublishIndex(watchPath, directory, previous, next, limit);
    }

    private static JournalIndex PublishIndex(string watchPath, string directory, JournalIndex previous, int next, long limit)
    {
        var value = next.ToString(CultureInfo.InvariantCulture);
        var published = new JournalIndex(next);
        if (value.Length > limit)
        {
            // Each bank holds four one-byte files. Fill the inactive bank
            // before atomically switching the one-byte selector.
            // A prior selector rename may still await its directory flush.
            // Make that switch durable before reusing the bank it retired.
            if (previous.Last != 0) FlushPublishedIndex(directory);
            value = previous.Bank == "a" ? "b" : "a";
            published = new JournalIndex(next, value);
            var bytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(bytes, next);
            for (var i = 0; i < bytes.Length; i++)
            {
                using var part = File.Create(Path.Combine(directory, published.PartName(i)));
                part.WriteByte(bytes[i]);
                part.Flush(flushToDisk: AtomicJsonFileWriter.FlushesToDisk);
            }
            AtomicJsonFileWriter.FlushDirectory(Path.Combine(directory, IndexName));
        }
        var temporary = Path.Combine(watchPath, IndexTempRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(temporary)!);
        using (var stream = File.Create(temporary))
        {
            stream.Write(Encoding.ASCII.GetBytes(value));
            stream.Flush(flushToDisk: AtomicJsonFileWriter.FlushesToDisk);
        }
        var index = Path.Combine(directory, IndexName);
        File.Move(temporary, index, overwrite: true);
        FlushPublishedIndex(directory);
        return published;
    }

    private static void FlushPublishedIndex(string directory)
    {
        // Persist both the index rename and the journal directory entry before
        // removing the legacy file. Recovery repeats both flushes after a failure.
        AtomicJsonFileWriter.FlushDirectory(Path.Combine(directory, IndexName));
        AtomicJsonFileWriter.FlushDirectory(directory);
    }

    private bool IsWorkspaceProject(string watchPath)
    {
        if (string.IsNullOrWhiteSpace(_workspaceRoot)) return false;
        var relative = Path.GetRelativePath(_workspaceRoot, watchPath);
        return relative != "." && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    internal static IDisposable LockJournals(IEnumerable<string> watchPaths) =>
        new JournalLock(watchPaths.Select(GateIndex).Distinct().Order().ToArray());

    private static int GateIndex(string watchPath) =>
        StringComparer.OrdinalIgnoreCase.GetHashCode(Path.TrimEndingDirectorySeparator(Path.GetFullPath(watchPath)))
        & (JournalGates.Length - 1);

    private sealed class JournalLock(int[] indices) : IDisposable
    {
        private readonly int _count = Enter(indices);

        private static int Enter(int[] indices)
        {
            foreach (var index in indices) Monitor.Enter(JournalGates[index]);
            return indices.Length;
        }

        public void Dispose()
        {
            for (var i = _count - 1; i >= 0; i--) Monitor.Exit(JournalGates[indices[i]]);
        }
    }

    internal readonly record struct JournalIndex(int Last, string? Bank = null, string? UnavailablePart = null)
    {
        public string PartName(int i) => $"{IndexName}-{Bank}-{i}";
    }

    private static JournalIndex ReadIndex(string directory, bool allowIncomplete = false)
    {
        var path = Path.Combine(directory, IndexName);
        if (!File.Exists(path)) return default;
        var value = ReadIndexText(path);
        if (value is "a" or "b")
        {
            var index = new JournalIndex(0, value);
            var bytes = new byte[sizeof(int)];
            for (var i = 0; i < bytes.Length; i++)
            {
                var name = index.PartName(i);
                var partPath = Path.Combine(directory, name);
                if (allowIncomplete && !File.Exists(partPath)) return index with { UnavailablePart = name };
                using var part = File.OpenRead(partPath);
                if (part.Length != 1)
                {
                    if (allowIncomplete) return index with { UnavailablePart = name };
                    throw new InvalidDataException($"Invalid orchestrator journal index part at {partPath}");
                }
                bytes[i] = checked((byte)part.ReadByte());
            }
            var number = BinaryPrimitives.ReadInt32BigEndian(bytes);
            if (number > 0) return index with { Last = number };
        }
        else if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var last) && last > 0)
            return new JournalIndex(last);
        throw new InvalidDataException($"Invalid orchestrator journal index at {path}");
    }

    /// <summary>
    /// The index holds a decimal segment number or a one-letter bank name, so
    /// it is read into a small stack buffer instead of a whole-file reader.
    /// A longer file is not a valid index.
    /// </summary>
    private static string ReadIndexText(string path)
    {
        const int MaximumIndexBytes = 32;
        using var handle = File.OpenHandle(path);
        Span<byte> bytes = stackalloc byte[MaximumIndexBytes + 1];
        var count = 0;
        int read;
        while (count < bytes.Length && (read = RandomAccess.Read(handle, bytes[count..], count)) > 0) count += read;
        if (count > MaximumIndexBytes) throw new InvalidDataException($"Invalid orchestrator journal index at {path}");
        var text = bytes[..count];
        if (text.StartsWith("\uFEFF"u8)) text = text[3..];
        return Encoding.UTF8.GetString(text);
    }

    internal static string SegmentName(int number) =>
        number.ToString("D10", CultureInfo.InvariantCulture) + ".jsonl";

    private static string SegmentPath(string directory, int number) => Path.Combine(directory, SegmentName(number));

    private static bool TryAppendWithinLimit(string path, byte[] line, long limit, FileMode mode, bool durable)
    {
        if (line.Length > limit) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.Read);
        var length = stream.Length;
        var needsNewline = NeedsNewline(stream);
        if (length + line.Length + (needsNewline ? 1 : 0) > limit) return false;
        try
        {
            if (needsNewline) stream.WriteByte((byte)'\n');
            stream.Write(line);
            stream.Flush(flushToDisk: durable && AtomicJsonFileWriter.FlushesToDisk);
        }
        catch (IOException)
        {
            stream.SetLength(length);
            throw;
        }
        if (durable)
        {
            AtomicJsonFileWriter.FlushDirectory(path);
            AtomicJsonFileWriter.FlushDirectory(Path.GetDirectoryName(path)!);
        }
        return true;
    }

    private static bool NeedsNewline(string path)
    {
        using var stream = File.OpenRead(path);
        return NeedsNewline(stream);
    }

    private static bool NeedsNewline(Stream stream)
    {
        if (stream.Length == 0) return false;
        stream.Seek(-1, SeekOrigin.End);
        var lastByte = stream.ReadByte();
        return lastByte != '\n';
    }

    private static int WriteSegments(string directory, int last, Stream source, long limit)
    {
        var buffer = new byte[(int)Math.Min(64 * 1024, limit)];
        // The first segment also represents an empty legacy journal.
        do
        {
            using var segment = File.Create(SegmentPath(directory, checked(++last)));
            var remaining = limit;
            while (remaining > 0)
            {
                var count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (count == 0) break;
                segment.Write(buffer, 0, count);
                remaining -= count;
            }
            segment.Flush(flushToDisk: AtomicJsonFileWriter.FlushesToDisk);
        } while (source.Position < source.Length);
        return last;
    }

    private static void RemoveUnpublishedSegments(string directory, int last)
    {
        while (last < int.MaxValue)
        {
            var path = SegmentPath(directory, ++last);
            if (!File.Exists(path)) break;
            File.Delete(path);
        }
    }

    private sealed class SegmentStream(string directory, int last) : Stream
    {
        private long _next = 1;
        private Stream? _segment;

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (count != 0)
            {
                if (_segment is null)
                {
                    if (_next > last) break;
                    _segment = File.OpenRead(SegmentPath(directory, (int)_next++));
                }
                var read = _segment.Read(buffer, offset, count);
                if (read != 0) return read;
                _segment.Dispose();
                _segment = null;
            }
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _segment?.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// One entry in <see cref="OrchestratorLog"/>. Schema is intentionally
/// flat; consumer rendering keys off <see cref="Kind"/> + <see cref="Topic"/>.
/// New kinds can be added without breaking older consumers - unknown
/// values render with the generic shape.
/// </summary>
public record OrchestratorLogEntry
{
    public DateTime Ts { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// One of <see cref="OrchestratorLogKinds"/>. Decision = the orchestrator
    /// chose between options. Action = it actually did something visible.
    /// Observation = it noted something without acting. Intervention = the
    /// user overruled or directed the orchestrator.
    /// </summary>
    public string Kind { get; init; } = OrchestratorLogKinds.Action;

    /// <summary>
    /// Short topic tag for grouping in the feed UI. See
    /// <see cref="OrchestratorLogTopics"/>.
    /// </summary>
    public string Topic { get; init; } = "general";

    /// <summary>One-line headline shown in the feed.</summary>
    public string Summary { get; init; } = "";

    /// <summary>Optional longer prose, rendered when the entry is expanded.</summary>
    public string? Reasoning { get; init; }
    public long? TestingUndoSequence { get; init; }

    /// <summary>Typed operational finding or resolution when this entry concerns a stall.</summary>
    public OperationalStallEvent? Stall { get; init; }

    /// <summary>AGT-3207: plain-language receipt when the AI Operator intervened on a stall.</summary>
    public StallInterventionReceiptEvent? Intervention { get; init; }

    /// <summary>Job that was the subject of this entry, when applicable.</summary>
    public string? JobId { get; init; }

    /// <summary>Identity of a durable action that may be projected again after restart.</summary>
    public string? ReceiptId { get; init; }

    public string? DecisionId { get; init; }

    public AgentStudio.TaskServer.Contracts.ResultPushReceipt? ResultPush { get; init; }
    public string? IncidentId { get; init; }

    /// <summary>
    /// Agent-message-bus participant that produced this token event, when the
    /// entry was projected from the bus. Legacy orchestrator.jsonl entries
    /// leave this null and keep their historical job-title categorisation.
    /// </summary>
    public string? ParticipantId { get; init; }

    /// <summary>
    /// Token usage for this orchestrator action, when the orchestrator
    /// itself made an LLM call. Today most entries are written by the
    /// runner without an LLM call and leave this null.
    /// </summary>
    public OrchestratorTokenUsage? TokenUsage { get; init; }

    /// <summary>
    /// Informational TokenEconomy alternatives considered beside this
    /// decision. Their presence never implies that Agent Studio switched the
    /// selected route.
    /// </summary>
    public BetterCandidateNote? BetterCandidates { get; init; }

    /// <summary>Structured route receipt when quota or a provider refusal changed the model.</summary>
    public ModelFallbackInfo? ModelFallback { get; init; }

    /// <summary>
    /// Future hook (Phase F): user override on this entry. Today always
    /// null; the data shape is forward-compatible.
    /// </summary>
    public OrchestratorIntervention? UserOverride { get; init; }
}

public sealed record OperationalStallEvent(
    string Subject, string Severity, DateTime? SinceUtc, int BlockedCount,
    IReadOnlyList<string> AffectedCards, string? SuggestedAction,
    IReadOnlyDictionary<string, string> Evidence);

/// <summary>
/// AGT-3207: what the AI Operator observed (with numbers), did, why, what it
/// changed (before and after) and how to undo it.
/// </summary>
public sealed record StallInterventionReceiptEvent(
    string Id, string Subject, string Action, string Autonomy, string Status,
    string Observed, string Done, string Why, string Before, string After, string Undo,
    string? Proposal, IReadOnlyList<string> Chain, bool Undoable, string? EffectEvidence,
    string? Outcome);

// OrchestratorTokenUsage moved to AgentTaskboard.Shared (Runner/OrchestratorTokenUsage.cs)
// so the executor-side OneShot result envelope can reference it without depending
// on the server-side orchestrator log types. Namespace preserved.

public record OrchestratorIntervention
{
    public DateTime At { get; init; }
    public string NewDirection { get; init; } = "";
}

public static class OrchestratorLogKinds
{
    public const string Alert = "alert";
    public const string Decision = "decision";
    public const string Action = "action";
    public const string Observation = "observation";
    public const string Intervention = "intervention";
}

public static class OrchestratorLogTopics
{
    public const string DecisionCard = "decision-card";
    public const string PipelineHealth = "pipeline-health";
    /// <summary>AGT-4727: a brief check failed or timed out; the card runs anyway.</summary>
    public const string BriefCheckUnavailable = "brief-check-unavailable";
    public const string FailureIntervention = "failure-intervention";
    public const string TaskQueued = "task-queued";
    public const string Watchdog = "watchdog";
    public const string Recovery = "recovery";
    public const string TaskPicked = "task-picked";
    public const string General = "general";
    /// <summary>
    /// AGT-2055: the algorithmic pre-launch quota / load-steering decisions
    /// (switch model / throttle / quiet wait / normal launch) with their
    /// burn-rate and projection numbers. These feed lines are the data source
    /// for the separate load-distribution view.
    /// </summary>
    public const string LoadDistribution = "load-distribution";
    /// <summary>IP-14: an environment health check crossed its failure threshold.</summary>
    public const string EnvironmentIncidentOpened = "environment-incident-opened";
    /// <summary>IP-14: an open environment incident recovered.</summary>
    public const string EnvironmentIncidentRecovered = "environment-incident-recovered";
    /// <summary>IP-14: an environment TLS certificate is within 14 or 3 days of expiry.</summary>
    public const string EnvironmentCertificateExpiring = "environment-certificate-expiring";
    /// <summary>AGT-5244: a quota distribution review step move was applied, restored, superseded or failed.</summary>
    public const string DistributionStepMove = "distribution_step_move";
    /// <summary>AGT-5244: a reset-tail cap allowance was applied, restored or failed.</summary>
    public const string DistributionAllowance = "distribution_allowance";
    /// <summary>AGT-5478: a host is paused for new coding work after failed environment preparations.</summary>
    public const string HostPauseBegan = "host-pause-began";
    /// <summary>AGT-5478: that pause ended.</summary>
    public const string HostPauseEnded = "host-pause-ended";
    /// <summary>AGT-5539: a message of the deploy service about a new version of Studio.</summary>
    public const string StudioVersion = "studio-version";
}
