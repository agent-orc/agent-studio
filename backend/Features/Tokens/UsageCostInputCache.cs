using System.Collections.Concurrent;
using System.Diagnostics;
using AgentStudio.Registry;

namespace AgentStudio.Tokens;

internal sealed class UsageCostInputCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Week> _workspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<WorkspaceBusUsage, string, IReadOnlyList<OrchestratorLogEntry>,
        IReadOnlyList<OrchestratorLogEntry>> _merge;

    public UsageCostInputCache() : this((bus, project, entries) => bus.MergeInto(project, entries))
    {
    }

    internal UsageCostInputCache(Func<WorkspaceBusUsage, string, IReadOnlyList<OrchestratorLogEntry>,
        IReadOnlyList<OrchestratorLogEntry>> merge)
    {
        _merge = merge;
    }

    public Week ForWeek(string workspaceId, DateTime weekStart, DateTime requestAt)
    {
        lock (_gate)
        {
            if (_workspaces.TryGetValue(workspaceId, out var week))
            {
                if (week.Start == weekStart) return week;
                // A request paused across rollover must not restore the retired week.
                if (requestAt < week.FirstRequestAt) return new Week(weekStart, requestAt, _merge);
            }

            return _workspaces[workspaceId] = new Week(weekStart, requestAt, _merge);
        }
    }

    internal sealed class Week(DateTime start, DateTime firstRequestAt, Func<WorkspaceBusUsage, string, IReadOnlyList<OrchestratorLogEntry>,
        IReadOnlyList<OrchestratorLogEntry>> merge)
    {
        private readonly ConcurrentDictionary<string, ProjectInputs> _projects =
            new(StringComparer.OrdinalIgnoreCase);

        public DateTime Start { get; } = start;
        public DateTime FirstRequestAt { get; } = firstRequestAt;

        public ProjectInputs Project(string projectId) => _projects.GetOrAdd(projectId, id => new ProjectInputs(id, merge));
    }

    internal sealed class ProjectInputs(string projectId,
        Func<WorkspaceBusUsage, string, IReadOnlyList<OrchestratorLogEntry>, IReadOnlyList<OrchestratorLogEntry>> merge)
    {
        private readonly object _gate = new();
        private ProjectTokenLedger.CostSnapshotVersion? _version;
        private ProjectTokenLedgerSnapshot? _snapshot;
        private long _snapshotAt;
        private IReadOnlyList<OrchestratorLogEntry>? _busRows;
        private IReadOnlyList<OrchestratorLogEntry>? _merged;

        public ProjectTokenLedgerSnapshot ReadLedger(ProjectTokenLedger ledger, ProjectRecord project)
        {
            lock (_gate)
            {
                ProjectTokenLedger.CostSnapshotVersion? version;
                try { version = ledger.ReadCostVersion(project.DisplayName, project.StorageLocation); }
                catch (Exception)
                {
                    // Let the ledger report the original source failure.
                    Clear();
                    return ledger.LoadFreshSnapshot(project.DisplayName, project.StorageLocation);
                }
                // The normal ledger keeps serving its last snapshot for up to one TTL
                // if the bus root disappears. Preserve that fallback on this route.
                if (version is null)
                {
                    if (_snapshot is not null && Stopwatch.GetElapsedTime(_snapshotAt)
                        < TimeSpan.FromSeconds(ProjectTokenLedger.SnapshotTtlSeconds)) return _snapshot;
                    return ledger.LoadSnapshot(project.DisplayName, project.StorageLocation);
                }
                if (_snapshot is not null && _version!.Matches(version)) return _snapshot;

                Clear();
                var snapshot = ledger.LoadFreshSnapshot(project.DisplayName, project.StorageLocation);
                // Retry a degraded read even when the source stamps are unchanged.
                if (snapshot.Freshness.Status == "complete")
                {
                    _version = version;
                    _snapshotAt = Stopwatch.GetTimestamp();
                    _snapshot = snapshot;
                }
                return snapshot;
            }
        }

        public IReadOnlyList<OrchestratorLogEntry> Merge(WorkspaceBusUsage bus,
            IReadOnlyList<OrchestratorLogEntry> entries)
        {
            lock (_gate)
            {
                // In-flight requests can still finish using an older ledger, but cannot
                // publish a merge for it after a newer ledger has been read.
                if (!ReferenceEquals(entries, _snapshot?.Entries))
                    return merge(bus, projectId, entries);

                // Compare attributed rows, so a change for another project or a change
                // in task ownership cannot make this entry stale.
                var rows = bus.ByProject.GetValueOrDefault(projectId) ?? [];
                if (_merged is not null && _busRows!.SequenceEqual(rows)) return _merged;
                var merged = merge(bus, projectId, entries);
                _busRows = rows;
                return _merged = merged;
            }
        }

        private void Clear()
        {
            _snapshot = null;
            _version = null;
            _busRows = null;
            _merged = null;
        }
    }
}
