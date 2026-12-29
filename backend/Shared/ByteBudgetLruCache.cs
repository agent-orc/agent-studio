namespace AgentStudio.Shared;

/// <summary>
/// Least-recently-used cache bounded by the estimated retained bytes of its
/// values instead of an entry count (AGT-4793). A value larger than the whole
/// budget is not cached. Thread-safe; the lock covers only dictionary and
/// list updates, never the work that produces a value. With a clock, entries
/// can also be dropped after an idle time (<see cref="RemoveIdle"/>). With
/// <see cref="MaxEntries"/>, the entry count is a second limit.
/// </summary>
internal sealed class ByteBudgetLruCache<TValue> where TValue : class
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries;
    private readonly LinkedList<Entry> _order = new();
    private readonly Func<long> _nowTicks;
    private long _usedBytes;
    private long _hits;
    private long _misses;
    private long _evictions;

    public ByteBudgetLruCache(
        long budgetBytes, IEqualityComparer<string>? comparer = null, Func<long>? nowTicks = null,
        int? maxEntries = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        if (maxEntries is { } limit) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(maxEntries));
        BudgetBytes = budgetBytes;
        MaxEntries = maxEntries;
        _nowTicks = nowTicks ?? (() => 0);
        _entries = new Dictionary<string, LinkedListNode<Entry>>(comparer ?? StringComparer.Ordinal);
    }

    public long BudgetBytes { get; }

    /// <summary>Most entries kept, or null when only the bytes are limited.</summary>
    public int? MaxEntries { get; }

    /// <summary>
    /// Entry count, estimated bytes and the counters since creation, read
    /// together without copying the keys (AGT-4799 and AGT-5414 memory monitor).
    /// </summary>
    public (int Entries, long UsedBytes, long Hits, long Misses, long Evictions) Usage()
    {
        lock (_gate) return (_entries.Count, _usedBytes, _hits, _misses, _evictions);
    }

    /// <summary>
    /// Returns the cached value when <paramref name="isCurrent"/> accepts it and
    /// marks it most recently used. A rejected value is dropped and counts as a
    /// miss.
    /// </summary>
    public bool TryGet(string key, Func<TValue, bool> isCurrent, out TValue value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node) && !isCurrent(node.Value.Value))
            {
                RemoveLocked(key);
                node = null;
            }
            if (node is not null)
            {
                _order.Remove(node);
                _order.AddLast(node);
                node.Value.LastUsedTicks = _nowTicks();
                _hits++;
                value = node.Value.Value;
                return true;
            }
            _misses++;
            value = null!;
            return false;
        }
    }

    /// <summary>
    /// Stores <paramref name="value"/> as the most recently used entry and
    /// evicts least recently used entries until the limits hold. Returns false
    /// when the value alone exceeds the budget; a previous value of the key is
    /// dropped in that case too, so a stale value never outlives a newer one.
    /// </summary>
    public bool Set(string key, TValue value, long estimatedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedBytes);
        lock (_gate)
        {
            RemoveLocked(key);
            if (estimatedBytes > BudgetBytes) return false;
            var node = _order.AddLast(new Entry(key, value, estimatedBytes) { LastUsedTicks = _nowTicks() });
            _entries[key] = node;
            _usedBytes += estimatedBytes;
            while ((_usedBytes > BudgetBytes || _entries.Count > MaxEntries) && _order.First is { } oldest)
            {
                RemoveLocked(oldest.Value.Key);
                _evictions++;
            }
            return true;
        }
    }

    public bool Remove(string key)
    {
        lock (_gate) return RemoveLocked(key);
    }

    /// <summary>Drops every entry the predicate selects; returns how many were dropped.</summary>
    public int RemoveWhere(Func<string, TValue, bool> predicate)
    {
        lock (_gate)
        {
            var doomed = _order.Where(entry => predicate(entry.Key, entry.Value)).Select(entry => entry.Key).ToList();
            foreach (var key in doomed) RemoveLocked(key);
            return doomed.Count;
        }
    }

    /// <summary>Drops entries last used before <paramref name="cutoffTicks"/>; returns how many.</summary>
    public int RemoveIdle(long cutoffTicks)
    {
        lock (_gate)
        {
            var removed = 0;
            while (_order.First is { } oldest && oldest.Value.LastUsedTicks < cutoffTicks)
            {
                RemoveLocked(oldest.Value.Key);
                removed++;
            }
            return removed;
        }
    }

    public ByteBudgetLruCacheStatistics Statistics()
    {
        lock (_gate)
            return new ByteBudgetLruCacheStatistics(
                _entries.Count, _usedBytes, BudgetBytes, _hits, _misses, _evictions,
                _order.Select(entry => entry.Key).ToList());
    }

    private bool RemoveLocked(string key)
    {
        if (!_entries.Remove(key, out var node)) return false;
        _order.Remove(node);
        _usedBytes -= node.Value.Bytes;
        return true;
    }

    private sealed record Entry(string Key, TValue Value, long Bytes)
    {
        public long LastUsedTicks { get; set; }
    }
}

/// <param name="KeysOldestFirst">Cached keys from least to most recently used.</param>
internal sealed record ByteBudgetLruCacheStatistics(
    int Entries,
    long UsedBytes,
    long BudgetBytes,
    long Hits,
    long Misses,
    long Evictions,
    IReadOnlyList<string> KeysOldestFirst);
