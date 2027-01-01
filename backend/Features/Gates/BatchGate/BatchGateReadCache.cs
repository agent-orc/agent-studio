namespace AgentStudio.Gates;

/// <summary>One LRU for both batch read routes. A build remembers the versions before any store reads.</summary>
internal sealed class BatchGateReadCache
{
    private const int Capacity = 64;
    private readonly object _lock = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _recent = new();

    private sealed record Key(string Project, int? History);
    private sealed record Entry(Key Key, long StoreVersion, long LedgerVersion, Lazy<BatchGateReadSnapshot> Snapshot);

    public T Read<T>(BatchGateStore store, GateRunLedger? ledger, string project, int? history,
        Func<BatchGateReadSnapshot, T> projectResponse)
    {
        // A null history identifies triage, which has its own queue stall inputs.
        var key = new Key(project, history);
        LinkedListNode<Entry> node;
        lock (_lock)
        {
            var storeVersion = store.ChangeVersion;
            var ledgerVersion = ledger?.ChangeVersion ?? 0;
            if (_entries.TryGetValue(key, out var existing)
                && existing.Value.StoreVersion == storeVersion && existing.Value.LedgerVersion == ledgerVersion)
            {
                _recent.Remove(existing);
                _recent.AddFirst(existing);
                node = existing;
            }
            else
            {
                if (existing is not null) Remove(existing);
                node = _recent.AddFirst(new Entry(key, storeVersion, ledgerVersion,
                    new Lazy<BatchGateReadSnapshot>(() => new(store, ledger, project, history is null))));
                _entries.Add(key, node);
                if (_recent.Count > Capacity) Remove(_recent.Last!);
            }
        }

        try { return projectResponse(node.Value.Snapshot.Value); }
        catch
        {
            // A transient read failure must not become a cache hit on retry.
            lock (_lock)
                if (node.List is not null) Remove(node);
            throw;
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _entries.Remove(node.Value.Key);
        _recent.Remove(node);
    }
}
