using System.Collections.Concurrent;

namespace AgentStudio.Tasks;

/// <summary>A built board body and the strong validator derived from its bytes.</summary>
public sealed record BoardReadBody(byte[] Bytes, string ETag);

/// <summary>
/// Shares one serialized body build among readers of the same board signature.
/// The signature only decides whether a body must be rebuilt; the entity tag is
/// derived from the built bytes, so a signature that moved without changing the
/// board (an index rescan that found nothing, a runtime fact the card does not
/// show) still validates the client's copy.
/// </summary>
/// <remarks>
/// AGT-4798: a board body is about 8.5 MB on production, so the former limit
/// of 24 bodies kept about 200 MB. Built bodies are now also bounded by bytes
/// (body length plus its tag, <see cref="ApiCacheBudgets.BoardBodiesBytes"/>):
/// above the budget or above <see cref="MaxBodies"/> the least recently read
/// body goes first, never the one just read. A build still in flight is shared
/// and not yet charged; it is charged when it ends, even if every waiter has
/// canceled. A single body larger than the whole budget is served
/// but not kept.
/// </remarks>
public sealed class BoardReadConcurrencyGate : IApiBudgetedCache
{
    internal const int MaxBodies = 24;
    internal const string EstimateMethod = "body byte length + 2 bytes per ETag char";

    private readonly ConcurrentDictionary<string, Entry> _bodies = new();
    private readonly Lock _trimLock = new();
    private long _builds;
    private long _clock;
    private long _bytes;
    private int _charged;

    public BoardReadConcurrencyGate(IConfiguration? config = null)
        : this(ApiCacheBudgets.From(config).BoardBodiesBytes)
    {
    }

    internal BoardReadConcurrencyGate(long budgetBytes) => BudgetBytes = Math.Max(0, budgetBytes);

    /// <summary>Body builds started so far (diagnostics and tests).</summary>
    internal long Builds => Interlocked.Read(ref _builds);

    internal long BudgetBytes { get; }

    /// <summary>Estimated bytes of the built bodies kept now.</summary>
    internal long CachedBytes { get { lock (_trimLock) return _bytes; } }

    /// <summary>Built bodies kept now.</summary>
    internal int CachedBodies { get { lock (_trimLock) return _charged; } }

    public IEnumerable<ApiCacheReading> CacheReadings()
    {
        lock (_trimLock)
            return [new ApiCacheReading("board-bodies", nameof(BoardReadConcurrencyGate), _charged, _bytes, BudgetBytes, EstimateMethod)];
    }

    /// <param name="signature">Cache key: everything that can change the body.</param>
    /// <param name="scope">Route and request variant, so two variants never share a tag.</param>
    public async Task<BoardReadBody> GetOrBuildAsync(string signature, string scope,
        Func<byte[]> build, CancellationToken cancellationToken)
    {
        var entry = _bodies.GetOrAdd(signature, _ => NewEntry(signature, scope, build));
        try
        {
            // Disconnecting one waiter does not cancel the shared build.
            var body = await entry.Body.Value.WaitAsync(cancellationToken);
            Keep(signature, entry, body);
            return body;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _bodies.TryRemove(new KeyValuePair<string, Entry>(signature, entry));
            throw;
        }
    }

    internal static long EstimatedBytes(BoardReadBody body)
        => CacheEntrySize.OfBytes(body.Bytes) + CacheEntrySize.OfString(body.ETag);

    /// <summary>
    /// A shared build that charges its body when the build ends, not when a
    /// reader resumes: if every waiter cancels, the finished body is still
    /// counted against the budget (or dropped when it alone exceeds it), so it
    /// can be evicted; a failed build leaves the cache.
    /// </summary>
    private Entry NewEntry(string signature, string scope, Func<byte[]> build)
    {
        Entry? entry = null;
        entry = new Entry(new Lazy<Task<BoardReadBody>>(
            () =>
            {
                Interlocked.Increment(ref _builds);
                var task = Task.Run(() =>
                {
                    var bytes = build();
                    return new BoardReadBody(bytes, BoardReadValidator.ContentETag(scope, bytes));
                });
                _ = task.ContinueWith(built => Built(signature, entry!, built), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return task;
            },
            LazyThreadSafetyMode.ExecutionAndPublication));
        return entry;
    }

    private void Built(string signature, Entry entry, Task<BoardReadBody> built)
    {
        if (!built.IsCompletedSuccessfully)
        {
            _bodies.TryRemove(new KeyValuePair<string, Entry>(signature, entry));
            return;
        }
        lock (_trimLock)
        {
            if (entry.LastRead == 0) entry.LastRead = ++_clock;
            if (Charge(signature, entry, built.Result)) Trim(signature);
        }
    }

    /// <summary>Marks the body most recently read, charges it if the build has not yet, then trims.</summary>
    private void Keep(string signature, Entry entry, BoardReadBody body)
    {
        lock (_trimLock)
        {
            entry.LastRead = ++_clock;
            if (Charge(signature, entry, body)) Trim(signature);
        }
    }

    /// <summary>
    /// Charges a built body once. Returns false when the entry is no longer
    /// cached: trimmed while a reader waited, or larger than the whole budget.
    /// </summary>
    private bool Charge(string signature, Entry entry, BoardReadBody body)
    {
        if (!_bodies.TryGetValue(signature, out var current) || !ReferenceEquals(current, entry)) return false;
        if (entry.Bytes >= 0) return true;
        var bytes = EstimatedBytes(body);
        if (bytes > BudgetBytes)
        {
            _bodies.TryRemove(new KeyValuePair<string, Entry>(signature, entry));
            return false;
        }
        entry.Bytes = bytes;
        _bytes += bytes;
        _charged++;
        return true;
    }

    private void Trim(string current)
    {
        while (_bytes > BudgetBytes || _bodies.Count > MaxBodies)
        {
            string? oldestKey = null;
            Entry? oldest = null;
            foreach (var (key, candidate) in _bodies)
            {
                if (key == current || candidate.Bytes < 0) continue;
                if (oldest is null || candidate.LastRead < oldest.LastRead)
                {
                    oldestKey = key;
                    oldest = candidate;
                }
            }
            if (oldest is null) return;
            _bodies.TryRemove(new KeyValuePair<string, Entry>(oldestKey!, oldest));
            _bytes -= oldest.Bytes;
            _charged--;
            oldest.Bytes = -1;
        }
    }

    /// <summary>A shared build; <see cref="Bytes"/> is -1 until the built body is charged.</summary>
    private sealed class Entry(Lazy<Task<BoardReadBody>> body)
    {
        public Lazy<Task<BoardReadBody>> Body { get; } = body;
        public long LastRead { get; set; }
        public long Bytes { get; set; } = -1;
    }
}
