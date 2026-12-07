namespace AgentStudio.Diagnostics;

/// <summary>
/// Least recently used map bounded by the estimated bytes of its entries and,
/// optionally, by their count (AGT-4798). A read moves an entry to the newest
/// end; a store evicts from the oldest end until both bounds hold. An entry
/// larger than <see cref="MaxEntryBytes"/> is not kept, so a single answer
/// cannot empty the cache of everything else. All members are thread-safe.
/// </summary>
public sealed class ByteBudgetLru<TValue> where TValue : class
{
    private readonly Lock _gate = new();
    private readonly LinkedList<string> _order = new();
    private readonly Dictionary<string, (LinkedListNode<string> Node, TValue Value, long Bytes)> _entries;
    private long _bytes;

    public ByteBudgetLru(string name, string owner, long budgetBytes, string estimateMethod,
        int maxEntries = int.MaxValue, long? maxEntryBytes = null, IEqualityComparer<string>? comparer = null)
    {
        Name = name;
        Owner = owner;
        BudgetBytes = Math.Max(0, budgetBytes);
        EstimateMethod = estimateMethod;
        MaxEntries = Math.Max(0, maxEntries);
        MaxEntryBytes = Math.Min(BudgetBytes, Math.Max(0, maxEntryBytes ?? BudgetBytes));
        _entries = new(comparer ?? StringComparer.Ordinal);
    }

    public string Name { get; }
    public string Owner { get; }
    public long BudgetBytes { get; }
    public long MaxEntryBytes { get; }
    public int MaxEntries { get; }
    public string EstimateMethod { get; }

    public int Count { get { lock (_gate) return _entries.Count; } }
    public long Bytes { get { lock (_gate) return _bytes; } }

    public ApiCacheReading Reading()
    {
        lock (_gate) return new ApiCacheReading(Name, Owner, _entries.Count, _bytes, BudgetBytes, EstimateMethod);
    }

    /// <summary>Returns the entry and marks it most recently used.</summary>
    public bool TryGet(string key, out TValue value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                _order.Remove(entry.Node);
                _order.AddLast(entry.Node);
                value = entry.Value;
                return true;
            }
        }
        value = null!;
        return false;
    }

    /// <summary>
    /// Stores <paramref name="value"/> as the most recently used entry and evicts
    /// the oldest entries above the budget. Returns false when the entry is
    /// larger than <see cref="MaxEntryBytes"/>; any older entry under the key is
    /// removed either way, so a caller never reads the answer it replaced.
    /// </summary>
    public bool Set(string key, TValue value, long bytes)
    {
        bytes = Math.Max(0, bytes);
        lock (_gate)
        {
            RemoveLocked(key);
            if (bytes > MaxEntryBytes || MaxEntries == 0) return false;
            var node = _order.AddLast(key);
            _entries[key] = (node, value, bytes);
            _bytes += bytes;
            while ((_entries.Count > MaxEntries || _bytes > BudgetBytes) && _order.First is { } oldest)
            {
                RemoveLocked(oldest.Value);
            }
            return true;
        }
    }

    public bool Remove(string key)
    {
        lock (_gate) return RemoveLocked(key);
    }

    /// <summary>Removes every entry whose key <paramref name="drop"/> accepts.</summary>
    public int RemoveWhere(Func<string, bool> drop)
    {
        lock (_gate)
        {
            var removed = 0;
            for (var node = _order.First; node is not null;)
            {
                var next = node.Next;
                if (drop(node.Value) && RemoveLocked(node.Value)) removed++;
                node = next;
            }
            return removed;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _order.Clear();
            _bytes = 0;
        }
    }

    private bool RemoveLocked(string key)
    {
        if (!_entries.Remove(key, out var entry)) return false;
        _order.Remove(entry.Node);
        _bytes -= entry.Bytes;
        return true;
    }
}
