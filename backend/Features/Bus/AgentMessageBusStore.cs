using AgentStudio.TaskServer.Contracts;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentStudio.Diagnostics;
using AgentStudio.Shared;

namespace AgentStudio.Bus;

/// <summary>
/// File-backed, in-memory projection of the Agent Message Bus. Disk is the
/// source of truth: many small JSONL files under
/// <c>{workspace}/logs/bus/{project|_workspace}/{yyyy-mm-dd}.jsonl</c>. Queries
/// served from a per-(workspace,project) in-memory snapshot so UI-polled
/// endpoints never trigger a full scan.
/// </summary>
/// <remarks>
/// <para>
/// The store loads a project lazily on first access, then keeps the projection
/// in memory and updates it incrementally on every <see cref="AppendAsync"/>.
/// External writers that bypass this store will not be visible until
/// <see cref="InvalidateProjection"/> is called for the (workspace, project)
/// pair.
/// </para>
/// <para>
/// Thread-safety: writes are serialised per-file via a <see cref="SemaphoreSlim"/>
/// and the projection is updated under a per-projection lock. The window is
/// an immutable list: an append adds one node instead of copying the list,
/// and a reader's snapshot never changes under it.
/// </para>
/// <para>
/// Memory (AGT-4799): a projection keeps only a recent window of day files in
/// memory (<see cref="AgentMessageWindow"/>: at most
/// <see cref="DefaultWindowDays"/> days, and whole oldest days leave once it
/// holds more than <see cref="DefaultWindowMessages"/> messages). Older day
/// files are read from disk when a read needs them, through a cache of parsed
/// day files bounded by <see cref="DefaultHistoryCacheBytes"/>. Each message
/// lives in the day file of its <c>createdAt</c> and ids sort by creation, so
/// a read whose <c>since</c> is inside the window, or whose <c>limit</c> the
/// window fills, never opens an older file.
/// </para>
/// <para>
/// A reader that repeats one question over the whole history gets a small
/// result kept per older day file until that file changes (AGT-5681): the
/// token readers their <c>token-usage</c> messages, and
/// <see cref="AnyMessage"/> the result its caller defines.
/// </para>
/// </remarks>
public sealed class AgentMessageBusStore : IBoundedCacheOwner
{
    /// <summary>Days of messages a projection keeps in memory, counted back from its newest day.</summary>
    public const int DefaultWindowDays = 7;

    /// <summary>Messages above which a projection drops its oldest in-memory day.</summary>
    public const int DefaultWindowMessages = 50_000;

    /// <summary>Estimated-byte budget of the parsed older day files read on demand.</summary>
    public const long DefaultHistoryCacheBytes = 32L * 1024 * 1024;

    /// <summary>Limits of the results derived per older day file.</summary>
    internal const long DefaultDerivedCacheBytes = 32L * 1024 * 1024;
    internal const int DefaultDerivedCacheEntries = 16_384;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ConcurrentDictionary<ProjectionKey, Lazy<Projection>> _projections = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _windowDays;
    private readonly int _windowMessages;
    private readonly TimeProvider _time;
    private readonly ByteBudgetLruCache<HistoryDay> _history;
    private readonly CacheCallerCounts _historyCallers = new();
    private readonly LogDerivedCache _derived;
    private long _historyBytesRead;

    // The token readers take the whole history of one kind. Nearly all other
    // messages of an older day are of no use to them.
    private const string TokenUsageKind = "token-usage";
    private static readonly LogDerivation<BusDayMessage, IReadOnlyList<BusDayMessage>> TokenUsage = new(TokenUsageKind,
        day => day.Where(row => row.Message.Kind == TokenUsageKind).ToArray(),
        rows => rows.Sum(row => EstimatedBytes(row.LineLength)));

    public AgentMessageBusStore()
        : this(DefaultWindowDays, DefaultWindowMessages, DefaultHistoryCacheBytes)
    {
    }

    internal AgentMessageBusStore(int windowDays, int windowMessages, long historyCacheBytes, TimeProvider? time = null,
        long derivedCacheBytes = DefaultDerivedCacheBytes, int derivedCacheEntries = DefaultDerivedCacheEntries)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(windowDays, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(windowMessages, 1);
        _windowDays = windowDays;
        _windowMessages = windowMessages;
        _time = time ?? TimeProvider.System;
        _history = new ByteBudgetLruCache<HistoryDay>(historyCacheBytes, StringComparer.OrdinalIgnoreCase);
        _derived = new LogDerivedCache(derivedCacheBytes, derivedCacheEntries);
    }

    public static JsonSerializerOptions SerializerOptions => JsonOptions;

    /// <summary>Bytes of older day files parsed since the store was created.</summary>
    internal long HistoryBytesRead => Interlocked.Read(ref _historyBytesRead);

    public IEnumerable<BoundedCacheReading> BoundedCaches()
    {
        foreach (var (key, projection) in _projections)
        {
            if (!projection.IsValueCreated) continue;
            var (messages, bytes) = projection.Value.Window.Usage();
            yield return new BoundedCacheReading(nameof(AgentMessageBusStore),
                "window:" + key.Project, messages, bytes, null,
                _windowMessages, "older day files under logs/bus/<project>/");
        }
        yield return BoundedCacheReading.Of(nameof(AgentMessageBusStore), "older-days", _history,
            "logs/bus/<project>/<yyyy-mm-dd>.jsonl").WithCallers(_historyCallers.Top());
        yield return BoundedCacheReading.Of(nameof(AgentMessageBusStore), "older-days-derived", _derived,
            "logs/bus/<project>/<yyyy-mm-dd>.jsonl through older-days");
    }

    /// <summary>
    /// Optional sink that observes every successful append. Used by the
    /// in-memory aggregation cache so token rollups stay O(1) on update.
    /// Set once at startup; the store itself does not own the sink.
    /// </summary>
    public Action<string, AgentMessage>? OnAppended { get; set; }

    public void InvalidateProjection(string workspaceRoot, string? project)
    {
        _projections.TryRemove(ProjectionKey.For(workspaceRoot, project), out _);
        var dir = Path.TrimEndingDirectorySeparator(AgentMessageBusPaths.ProjectDir(workspaceRoot, project));
        _history.RemoveWhere((path, _) =>
            string.Equals(Path.GetDirectoryName(path), dir, StringComparison.OrdinalIgnoreCase));
        _derived.ForgetDirectory(dir);
    }

    /// <summary>
    /// Eagerly load the per-(workspace, project) projection so the first
    /// caller does not pay the cold-start jsonl deserialisation cost. Used
    /// by boot-time warmup in Program.cs to keep /api/tasks/grouped fast on
    /// the very first request after a restart; without this, the verifier
    /// run by update-service can time out while the Runbook bus (100K+ lines)
    /// is being deserialised inline on the request thread.
    /// </summary>
    public int WarmProject(string workspaceRoot, string? project, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        var projection = GetOrLoad(workspaceRoot, project, ct);
        return projection.Window.Snapshot().Messages.Count;
    }

    /// <summary>
    /// Append one message to its day-file and update the in-memory projection.
    /// Atomic at the line level: a single JSON serialise-and-write to the file
    /// in append mode under a per-file semaphore. If serialisation throws,
    /// nothing is written.
    /// </summary>
    public async Task AppendAsync(string workspaceRoot, AgentMessage message, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(message);
        if (!AgentMessageValidator.TryValidate(message, out var error))
            throw new InvalidOperationException($"AgentMessage rejected: {error}");

        var day = DateTime.SpecifyKind(message.CreatedAt, DateTimeKind.Utc).ToUniversalTime().Date;
        var path = AgentMessageBusPaths.DayFile(workspaceRoot, message.Project, day);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var line = JsonSerializer.Serialize(message, JsonOptions);
        if (line.Contains('\n')) line = line.Replace("\r", "").Replace("\n", " ");
        var bytes = Encoding.UTF8.GetBytes(line + "\n");

        var sem = _fileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(
                path, FileMode.Append, FileAccess.Write, FileShare.Read,
                bufferSize: 4096, useAsync: true);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            sem.Release();
        }

        var key = ProjectionKey.For(workspaceRoot, message.Project);
        if (_projections.TryGetValue(key, out var existing))
        {
            try
            {
                var projection = Resolve(key, existing);
                projection.Window.Append(message, DateOnly.FromDateTime(day), EstimatedBytes(bytes.Length), Today());
                if (message.Kind == "token-usage") projection.AdvanceTokenUsage();
            }
            catch (Exception ex)
            {
                // A failed cold read is evicted by Resolve. A retry loads the durable append.
                SilentCatch.Note(ex, "AgentMessageBusStore: update projection after append");
            }
        }

        // Notify observers (aggregation cache, SignalR push, ...). Observer
        // failures must not break the write path; the bus contract is best-effort.
        var sink = OnAppended;
        if (sink != null)
        {
            try { sink(workspaceRoot, message); }
            catch (Exception __ex) { SilentCatch.Note(__ex, "AgentMessageBusStore: observers are best-effort"); /* observers are best-effort */ }
        }
    }

    /// <summary>
    /// Returns messages for one project filtered by <paramref name="query"/>,
    /// sorted by id (ULID/UUID v7 lexical order = creation order). The first
    /// call for a (workspace, project) pair loads the recent window from disk;
    /// later calls hit memory unless they need days before the window.
    /// </summary>
    public IReadOnlyList<AgentMessage> Query(string workspaceRoot, string? project, AgentMessageQuery query, CancellationToken ct = default,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
    {
        var caller = new CacheCaller(callerFile, callerMember);
        var projection = GetOrLoad(workspaceRoot, project, ct);
        var (window, cutoff) = projection.Window.Snapshot();
        var participants = projection.Participants;
        var recent = Filter(window, query, participants);

        // Messages before the window's first day are on disk only. A since
        // inside the window excludes all of them; a limit the window fills
        // takes only window messages, because ids sort by creation.
        var history = cutoff > DateOnly.MinValue
            && !(query.Since is { } since && since >= cutoff.ToDateTime(TimeOnly.MinValue));
        if (query.Limit is { } limit and > 0)
        {
            var last = recent.TakeLast(limit).ToList();
            if (!history || last.Count >= limit) return last;
            return Merge(Older(), last).TakeLast(limit).ToList();
        }
        if (!history) return recent.ToList();
        return Merge(Older(), recent);

        // A day file holds the messages created on that day, so the days
        // before since are not opened.
        IEnumerable<AgentMessage> Older()
        {
            var files = HistoryFiles(workspaceRoot, project, cutoff);
            if (query.Since is { } from) files = files.Where(file => DayOf(file) >= DateOnly.FromDateTime(from));
            return Filter(History(files, projection, query.Kind == TokenUsageKind
                ? file => _derived.Get(file, TokenUsage, () => ReadHistoryDay(file, caller).Messages)
                : file => ReadHistoryDay(file, caller).Messages, ct), query, participants);
        }
    }

    /// <summary>
    /// Whether any message of the project matches. Older days are answered from
    /// the result <paramref name="olderDay"/> derives per day file, so an
    /// unchanged day is not parsed again. Both predicates must describe the same
    /// condition: <paramref name="inWindow"/> on a message in memory,
    /// <paramref name="inOlderDay"/> on the derived result of a day.
    /// </summary>
    internal bool AnyMessage<TDay>(string workspaceRoot, string? project, Func<AgentMessage, bool> inWindow,
        LogDerivation<BusDayMessage, TDay> olderDay, Func<TDay, bool> inOlderDay, CancellationToken ct = default,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
    {
        var caller = new CacheCaller(callerFile, callerMember);
        var (window, cutoff) = GetOrLoad(workspaceRoot, project, ct).Window.Snapshot();
        if (window.Any(inWindow)) return true;
        if (cutoff == DateOnly.MinValue) return false;
        foreach (var file in HistoryFiles(workspaceRoot, project, cutoff))
        {
            ct.ThrowIfCancellationRequested();
            if (inOlderDay(_derived.Get(file, olderDay, () => ReadHistoryDay(file, caller).Messages))) return true;
        }
        return false;
    }

    private static IEnumerable<AgentMessage> Filter(
        IEnumerable<AgentMessage> messages, AgentMessageQuery query,
        IReadOnlyDictionary<string, AgentParticipant> participants)
    {
        var filtered = messages;
        if (!string.IsNullOrEmpty(query.JobId)) filtered = filtered.Where(m => m.JobId == query.JobId);
        if (!string.IsNullOrEmpty(query.RunId)) filtered = filtered.Where(m => m.RunId == query.RunId);
        if (!string.IsNullOrEmpty(query.ParticipantId)) filtered = filtered.Where(m => m.ParticipantId == query.ParticipantId);
        if (!string.IsNullOrEmpty(query.Kind)) filtered = filtered.Where(m => m.Kind == query.Kind);
        if (!string.IsNullOrEmpty(query.Severity)) filtered = filtered.Where(m => m.Severity == query.Severity);
        if (!string.IsNullOrEmpty(query.CorrelationId)) filtered = filtered.Where(m => m.CorrelationId == query.CorrelationId);
        if (query.Since is { } since) filtered = filtered.Where(m => m.CreatedAt >= since);
        if (query.Until is { } until) filtered = filtered.Where(m => m.CreatedAt <= until);

        if (!string.IsNullOrEmpty(query.Cli))
        {
            filtered = filtered.Where(m =>
                participants.TryGetValue(m.ParticipantId, out var p) && string.Equals(p.Cli, query.Cli, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrEmpty(query.Skill))
        {
            filtered = filtered.Where(m =>
                participants.TryGetValue(m.ParticipantId, out var p) && string.Equals(p.Skill, query.Skill, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrEmpty(query.Tag))
        {
            filtered = filtered.Where(m => m.Tags is not null && m.Tags.Contains(query.Tag));
        }
        return filtered;
    }

    /// <summary>Most-recent <paramref name="limit"/> messages for the project, newest last.</summary>
    public IReadOnlyList<AgentMessage> Recent(string workspaceRoot, string? project, int limit, CancellationToken ct = default,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
    {
        var caller = new CacheCaller(callerFile, callerMember);
        if (limit <= 0) return Array.Empty<AgentMessage>();
        var projection = GetOrLoad(workspaceRoot, project, ct);
        var (messages, cutoff) = projection.Window.Snapshot();
        if (messages.Count >= limit) return messages.Skip(messages.Count - limit).ToList();
        if (cutoff == DateOnly.MinValue) return messages;
        var all = Merge(History(workspaceRoot, project, projection, cutoff, caller, ct), messages);
        return all.Count <= limit ? all : all.Skip(all.Count - limit).ToList();
    }

    public AgentMessage? GetById(string workspaceRoot, string? project, string id, CancellationToken ct = default,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
    {
        var caller = new CacheCaller(callerFile, callerMember);
        if (string.IsNullOrEmpty(id)) return null;
        var projection = GetOrLoad(workspaceRoot, project, ct);
        if (projection.Window.GetById(id) is { } found) return found;
        var cutoff = projection.Window.Snapshot().Cutoff;
        if (cutoff == DateOnly.MinValue) return null;
        // Newest older day first: a lookup by id usually asks for a recent message.
        foreach (var file in HistoryFiles(workspaceRoot, project, cutoff).Reverse())
        {
            ct.ThrowIfCancellationRequested();
            if (ReadHistoryDay(file, caller).Messages.Select(row => row.Message).FirstOrDefault(m => m.Id == id) is { } older) return older;
        }
        return null;
    }

    public AgentMessageSummary Summarize(string workspaceRoot, string project, CancellationToken ct = default,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "")
    {
        var caller = new CacheCaller(callerFile, callerMember);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        var projection = GetOrLoad(workspaceRoot, project, ct);
        var (window, cutoff) = projection.Window.Snapshot();
        IReadOnlyList<AgentMessage> messages = cutoff == DateOnly.MinValue
            ? window
            : Merge(History(workspaceRoot, project, projection, cutoff, caller, ct), window);

        var byKind = new Dictionary<string, int>(StringComparer.Ordinal);
        var byParticipant = new Dictionary<string, int>(StringComparer.Ordinal);
        var bySeverity = new Dictionary<string, int>(StringComparer.Ordinal);
        DateTime? first = null, last = null;
        foreach (var m in messages)
        {
            byKind[m.Kind] = byKind.GetValueOrDefault(m.Kind) + 1;
            byParticipant[m.ParticipantId] = byParticipant.GetValueOrDefault(m.ParticipantId) + 1;
            var sev = m.Severity ?? "Info";
            bySeverity[sev] = bySeverity.GetValueOrDefault(sev) + 1;
            if (first is null || m.CreatedAt < first) first = m.CreatedAt;
            if (last is null || m.CreatedAt > last) last = m.CreatedAt;
        }

        return new AgentMessageSummary(
            project,
            messages.Count,
            first,
            last,
            byKind,
            byParticipant,
            bySeverity);
    }

    public async Task RegisterParticipantAsync(string workspaceRoot, AgentParticipant participant, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(participant);
        if (!AgentMessageValidator.TryValidate(participant, out var error))
            throw new InvalidOperationException($"AgentParticipant rejected: {error}");

        var path = AgentMessageBusPaths.ParticipantFile(workspaceRoot, participant.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sem = _fileLocks.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(participant, JsonOptions);
            await File.WriteAllTextAsync(path, json, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        finally
        {
            sem.Release();
        }

        // Refresh participant cache for any loaded projection in this workspace.
        foreach (var kv in _projections)
        {
            if (string.Equals(kv.Key.WorkspaceRoot, workspaceRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (kv.Value.IsValueCreated) kv.Value.Value.UpsertParticipant(participant);
            }
        }
    }

    public IReadOnlyList<AgentParticipant> ListParticipants(string workspaceRoot)
    {
        var dir = AgentMessageBusPaths.ParticipantsDir(workspaceRoot);
        if (!Directory.Exists(dir)) return Array.Empty<AgentParticipant>();
        var list = new List<AgentParticipant>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var raw = File.ReadAllText(file);
                var p = JsonSerializer.Deserialize<AgentParticipant>(raw, JsonOptions);
                if (p is not null && AgentMessageValidator.TryValidate(p, out _)) list.Add(p);
            }
            catch (Exception __ex) { SilentCatch.Note(__ex, "AgentMessageBusStore: skip malformed"); /* skip malformed */ }
        }
        return list;
    }

    /// <summary>Identity of the project token stream version visible to Query.</summary>
    internal object TokenUsageVersion(string workspaceRoot, string project)
        => GetOrLoad(workspaceRoot, project, CancellationToken.None).TokenUsageVersion;

    private Projection GetOrLoad(string workspaceRoot, string? project, CancellationToken ct)
    {
        var key = ProjectionKey.For(workspaceRoot, project);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var loading = _projections.GetOrAdd(key, k => new Lazy<Projection>(() => LoadFromDisk(k, ct)));
            try { return Resolve(key, loading); }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                SilentCatch.Note(ex, "AgentMessageBusStore: retry a cancelled shared load");
            }
        }
    }

    private Projection Resolve(ProjectionKey key, Lazy<Projection> loading)
    {
        try { return loading.Value; }
        catch
        {
            _projections.TryRemove(new KeyValuePair<ProjectionKey, Lazy<Projection>>(key, loading));
            throw;
        }
    }

    private Projection LoadFromDisk(ProjectionKey key, CancellationToken ct)
    {
        var dir = AgentMessageBusPaths.ProjectDir(key.WorkspaceRoot, key.Project);
        var files = Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*.jsonl").OrderBy(f => f, StringComparer.Ordinal).ToList()
            : [];
        // Day files before the window are not parsed; reads that need them
        // open them on demand. A file whose name is no date always loads.
        var days = files.Select(DayOf).Where(day => day != DateOnly.MaxValue).ToList();
        var cutoff = days.Count == 0
            ? DateOnly.MinValue
            : AgentMessageWindow.Cutoff(days.Max(), Today(), _windowDays);
        var window = new AgentMessageWindow(_windowDays, _windowMessages, cutoff);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var day = DayOf(file);
            if (day < cutoff) continue;
            LoadFile(file, (message, length) => window.AppendInitial(message, day, EstimatedBytes(length)));
        }
        window.Seal(Today());

        // Participants are workspace-scoped; load once per projection so
        // CLI/skill filters can resolve participantId without a second cache.
        var projection = new Projection(window);
        foreach (var p in ListParticipants(key.WorkspaceRoot))
        {
            projection.UpsertParticipant(p);
        }
        return projection;
    }

    private static void LoadFile(string path, Action<AgentMessage, int> add)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            AgentMessage? msg = null;
            try
            {
                msg = JsonSerializer.Deserialize<AgentMessage>(line, JsonOptions);
            }
            catch (JsonException)
            {
                // Malformed line: skip. Strict-mode validation is at append time;
                // legacy or partially-written lines must not break the projection.
                continue;
            }
            if (msg is null) continue;
            if (!AgentMessageValidator.TryValidate(msg, out _)) continue;
            add(msg, line.Length);
        }
    }

    /// <summary>
    /// Every message of the day files before <paramref name="cutoff"/>, in id
    /// order, without ids the window already holds. Parsed files come from
    /// the bounded history cache while their length and write time hold.
    /// </summary>
    private List<AgentMessage> History(string workspaceRoot, string? project, Projection projection,
        DateOnly cutoff, CacheCaller caller, CancellationToken ct)
        => History(HistoryFiles(workspaceRoot, project, cutoff), projection,
            file => ReadHistoryDay(file, caller).Messages, ct);

    private static List<AgentMessage> History(IEnumerable<string> files, Projection projection,
        Func<string, IReadOnlyList<BusDayMessage>> readDay, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var older = new List<AgentMessage>();
        var sorted = true;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (message, _) in readDay(file))
            {
                if (!seen.Add(message.Id)) continue;
                if (older.Count > 0 && string.CompareOrdinal(older[^1].Id, message.Id) > 0) sorted = false;
                older.Add(message);
            }
        }
        if (!sorted) older.Sort(IdComparer.Instance);
        projection.Window.RemoveHeld(older);
        return older;
    }

    private static IEnumerable<string> HistoryFiles(string workspaceRoot, string? project, DateOnly cutoff)
    {
        var dir = AgentMessageBusPaths.ProjectDir(workspaceRoot, project);
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.jsonl")
            .Where(file => DayOf(file) < cutoff)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }

    private HistoryDay ReadHistoryDay(string path, CacheCaller caller)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return HistoryDay.Empty;
        var length = info.Length;
        var ticks = info.LastWriteTimeUtc.Ticks;
        var found = _history.TryGet(path, day => day.Length == length && day.WriteTicks == ticks, out var cached);
        _historyCallers.Count(caller, found);
        if (found) return cached;
        var messages = new List<BusDayMessage>();
        try
        {
            LoadFile(path, (message, lineLength) => messages.Add(new(message, lineLength)));
            Interlocked.Add(ref _historyBytesRead, length);
        }
        catch (FileNotFoundException)
        {
            return HistoryDay.Empty;
        }
        catch (DirectoryNotFoundException)
        {
            return HistoryDay.Empty;
        }
        var parsed = new HistoryDay(length, ticks, messages);
        _history.Set(path, parsed, EstimatedBytes(length) + 64L * messages.Count);
        return parsed;
    }

    /// <summary>
    /// Older messages followed by the window: ids sort by creation, so this is
    /// id order unless an older file holds a later id, which sorts once.
    /// </summary>
    private static List<AgentMessage> Merge(IEnumerable<AgentMessage> older, IEnumerable<AgentMessage> window)
    {
        var all = older.ToList();
        var boundary = all.Count;
        all.AddRange(window);
        if (boundary > 0 && boundary < all.Count && string.CompareOrdinal(all[boundary - 1].Id, all[boundary].Id) > 0)
            all.Sort(IdComparer.Instance);
        return all;
    }

    /// <summary>The UTC day of a <c>yyyy-MM-dd.jsonl</c> day file, or <see cref="DateOnly.MaxValue"/>.</summary>
    internal static DateOnly DayOf(string path)
        => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) ? day : DateOnly.MaxValue;

    /// <summary>A parsed message holds its UTF-8 payload and UTF-16 strings: about three times its line.</summary>
    private static long EstimatedBytes(long utf8Length) => 3 * utf8Length + 128;

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

    private sealed record HistoryDay(long Length, long WriteTicks, IReadOnlyList<BusDayMessage> Messages)
    {
        public static readonly HistoryDay Empty = new(-1, 0, []);
    }

    private readonly record struct ProjectionKey(string WorkspaceRoot, string Project)
    {
        public static ProjectionKey For(string workspaceRoot, string? project)
            => new(workspaceRoot, string.IsNullOrWhiteSpace(project) ? AgentMessageBusPaths.WorkspaceScope : project);
    }

    private sealed class Projection(AgentMessageWindow window)
    {
        private readonly object _lock = new();
        private Dictionary<string, AgentParticipant> _participants = new(StringComparer.Ordinal);

        private object _tokenUsageVersion = new();
        public AgentMessageWindow Window { get; } = window;
        public object TokenUsageVersion => Volatile.Read(ref _tokenUsageVersion);
        public void AdvanceTokenUsage() => Volatile.Write(ref _tokenUsageVersion, new object());

        public IReadOnlyDictionary<string, AgentParticipant> Participants
        {
            get { lock (_lock) return _participants; }
        }

        public void UpsertParticipant(AgentParticipant participant)
        {
            lock (_lock)
            {
                var next = new Dictionary<string, AgentParticipant>(_participants, StringComparer.Ordinal)
                {
                    [participant.Id] = participant,
                };
                _participants = next;
            }
        }
    }

    internal sealed class IdComparer : IComparer<AgentMessage>
    {
        public static readonly IdComparer Instance = new();
        public int Compare(AgentMessage? x, AgentMessage? y) =>
            string.CompareOrdinal(x?.Id, y?.Id);
    }
}

/// <summary>One message of an older day file with the length of its line, from which its retained size is estimated.</summary>
internal readonly record struct BusDayMessage(AgentMessage Message, int LineLength);

/// <summary>
/// The in-memory window of one bus projection (AGT-4799): the messages of the
/// newest day files in id order, as an immutable list. An append adds one
/// node (O(log n)) instead of copying the list, and a reader's snapshot never
/// changes under it. The window keeps at most <c>windowDays</c> days counted
/// back from its newest day (never past today), and drops whole oldest days
/// while it holds more than <c>windowMessages</c> messages; the newest day
/// always stays. Day files before <see cref="Snapshot"/>'s cutoff are on disk only.
/// </summary>
internal sealed class AgentMessageWindow
{
    private readonly object _lock = new();
    private readonly int _windowDays;
    private readonly int _windowMessages;
    private readonly Dictionary<string, (AgentMessage Message, DateOnly Day, long Bytes)> _byId = new(StringComparer.Ordinal);
    private readonly SortedDictionary<DateOnly, int> _dayCounts = new();
    private ImmutableList<AgentMessage> _messages = ImmutableList<AgentMessage>.Empty;
    private List<AgentMessage>? _loading = [];
    private bool _loadingSorted = true;
    private DateOnly _cutoff;
    private long _bytes;

    public AgentMessageWindow(int windowDays, int windowMessages, DateOnly cutoff)
    {
        _windowDays = windowDays;
        _windowMessages = windowMessages;
        _cutoff = cutoff;
    }

    /// <summary>The first day kept for a newest day: never later than today, so a future-dated message cannot empty the window.</summary>
    public static DateOnly Cutoff(DateOnly newest, DateOnly today, int windowDays)
    {
        var anchor = newest > today ? today : newest;
        return anchor.DayNumber - (windowDays - 1) <= DateOnly.MinValue.DayNumber
            ? DateOnly.MinValue
            : anchor.AddDays(-(windowDays - 1));
    }

    /// <summary>The window and the first day it holds; earlier days are on disk only.</summary>
    public (ImmutableList<AgentMessage> Messages, DateOnly Cutoff) Snapshot()
    {
        lock (_lock) return (_messages, _cutoff);
    }

    public (int Messages, long EstimatedBytes) Usage()
    {
        lock (_lock) return (_byId.Count, _bytes);
    }

    public AgentMessage? GetById(string id)
    {
        lock (_lock) return _byId.TryGetValue(id, out var entry) ? entry.Message : null;
    }

    /// <summary>Removes from <paramref name="older"/> every id the window holds.</summary>
    public void RemoveHeld(List<AgentMessage> older)
    {
        lock (_lock) older.RemoveAll(message => _byId.ContainsKey(message.Id));
    }

    /// <summary>
    /// Cold-load add while the window is not yet published: no lock, no
    /// list copy, so replaying an N-line history is O(N). <see cref="Seal"/>
    /// must follow. Duplicate ids keep their first occurrence.
    /// </summary>
    public void AppendInitial(AgentMessage message, DateOnly day, long bytes)
    {
        var loading = _loading ?? throw new InvalidOperationException("The window is already sealed.");
        if (!_byId.TryAdd(message.Id, (message, day, bytes))) return;
        if (_loadingSorted && loading.Count > 0 && string.CompareOrdinal(loading[^1].Id, message.Id) > 0)
            _loadingSorted = false;
        loading.Add(message);
        Count(day, 1);
        _bytes += bytes;
    }

    /// <summary>Publishes the cold-loaded messages in id order and applies the window bounds.</summary>
    public void Seal(DateOnly today)
    {
        lock (_lock)
        {
            var loading = _loading ?? throw new InvalidOperationException("The window is already sealed.");
            if (!_loadingSorted) loading.Sort(AgentMessageBusStore.IdComparer.Instance);
            _messages = ImmutableList.CreateRange(loading);
            _loading = null;
            TrimLocked(today);
        }
    }

    /// <summary>
    /// Adds one appended message. A message of a day before the window stays
    /// on disk only; reads that need it open its day file.
    /// </summary>
    public void Append(AgentMessage message, DateOnly day, long bytes, DateOnly today)
    {
        lock (_lock)
        {
            if (_loading is not null) throw new InvalidOperationException("The window is not sealed yet.");
            if (day < _cutoff || _byId.ContainsKey(message.Id)) return;
            // Append-keeping-order: a monotonic id goes to the end without a search.
            if (_messages.Count == 0 || string.CompareOrdinal(_messages[^1].Id, message.Id) <= 0)
            {
                _messages = _messages.Add(message);
            }
            else
            {
                var index = _messages.BinarySearch(message, AgentMessageBusStore.IdComparer.Instance);
                _messages = _messages.Insert(index < 0 ? ~index : index, message);
            }
            _byId[message.Id] = (message, day, bytes);
            Count(day, 1);
            _bytes += bytes;
            TrimLocked(today);
        }
    }

    private void TrimLocked(DateOnly today)
    {
        while (_dayCounts.Count > 1)
        {
            var oldest = _dayCounts.Keys.First();
            var keepFrom = Cutoff(_dayCounts.Keys.Last(), today, _windowDays);
            if (oldest >= keepFrom && _byId.Count <= _windowMessages) return;
            var next = oldest.AddDays(1);
            if (next > _cutoff) _cutoff = next;
            var leaving = _byId.Where(pair => pair.Value.Day < _cutoff).ToList();
            foreach (var (id, entry) in leaving)
            {
                _byId.Remove(id);
                Count(entry.Day, -1);
                _bytes -= entry.Bytes;
            }
            _messages = _messages.RemoveAll(message => !_byId.ContainsKey(message.Id));
        }
    }

    // Day files without a date in their name never leave the window and do not count as a day.
    private void Count(DateOnly day, int delta)
    {
        if (day == DateOnly.MaxValue) return;
        var count = _dayCounts.GetValueOrDefault(day) + delta;
        if (count <= 0) _dayCounts.Remove(day);
        else _dayCounts[day] = count;
    }
}
