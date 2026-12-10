namespace AgentStudio.Gates;

/// <summary>One LRU budget for the per-project state and triage endpoint inputs.</summary>
internal sealed class BatchGateEndpointCache
{
    internal const int Capacity = 64;
    private readonly object _lock = new();
    private readonly LinkedList<Entry> _recent = new();
    private readonly Dictionary<(string Project, int? History), LinkedListNode<Entry>> _entries = new();

    // A null history identifies triage, which also needs the queue stall records.
    private sealed record Entry((string Project, int? History) Key, long StoreVersion, long LedgerVersion,
        Lazy<Snapshot> Data);

    internal sealed record Snapshot(BatchGateReadData Store, Func<DateOnly, IReadOnlyList<GateRunLedgerRow>>? LedgerDay);

    internal Snapshot Get(BatchGateStore store, GateRunLedger? ledger, string project, int? history)
    {
        var key = (project, history);
        LinkedListNode<Entry> node;
        lock (_lock)
        {
            var storeVersion = store.ReadVersion;
            var ledgerVersion = ledger?.ReadVersion ?? 0;
            if (_entries.TryGetValue(key, out var existing)
                && existing.Value.StoreVersion == storeVersion && existing.Value.LedgerVersion == ledgerVersion)
            {
                node = existing;
                _recent.Remove(node);
                _recent.AddFirst(node);
            }
            else
            {
                if (existing is not null) Remove(existing);
                node = _recent.AddFirst(new Entry(key, storeVersion, ledgerVersion,
                    new Lazy<Snapshot>(() => Capture(store, ledger, project, history is null))));
                _entries.Add(key, node);
                if (_entries.Count > Capacity) Remove(_recent.Last!);
            }
        }

        try { return node.Value.Data.Value; }
        catch
        {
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

    private static Snapshot Capture(BatchGateStore source, GateRunLedger? ledger, string project, bool triage)
    {
        var store = new BatchGateReadData(source, capture: true);
        store.CaptureProject(project, triage);
        store.Seal();
        var days = ledger?.CaptureDays(project);
        return new Snapshot(store, days is null ? null : day => days.GetValueOrDefault(day)?.Value ?? []);
    }
}
