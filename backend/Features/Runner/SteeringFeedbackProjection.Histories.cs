using AgentStudio.Diagnostics;
using AgentStudio.Shared;

namespace AgentStudio.Runner;

/// <summary>One card's feedback history; the revision is new for every build.</summary>
internal sealed record SteeringHistory(long Revision, IReadOnlyList<SteeringFeedbackFact> Facts);

/// <summary>
/// Kept feedback histories for the workspace feed (AGT-5413). A history is
/// valid while every source <see cref="Build(TaskInfo, bool)"/> read is
/// unchanged: the card's attempts, its stop receipts, and the settlement files
/// of its accepted reviews. The files live in the card folder and move without
/// an attempt write, so they are compared by length and write time.
/// </summary>
public sealed partial class SteeringFeedbackProjection : IBoundedCacheOwner
{
    private const long HistoryBudgetBytes = 16L * 1024 * 1024;
    private const long EstimatedFactBytes = 640;

    private readonly record struct HistorySources(long Attempts, long Stops, long DisplayKeyStops);
    private readonly record struct FileStamp(string Path, long Length, long WriteTicks);
    private sealed record KeptHistory(HistorySources Sources, FileStamp[] Files, SteeringHistory History);

    private readonly ByteBudgetLruCache<KeptHistory> _histories = new(HistoryBudgetBytes);
    private readonly object _historyBuildGate = new();
    private long _historyBuilds;

    /// <summary>Histories built since the process started; a kept history adds nothing.</summary>
    internal long HistoryBuilds => Interlocked.Read(ref _historyBuilds);

    public IEnumerable<BoundedCacheReading> BoundedCaches()
    {
        yield return BoundedCacheReading.Of(nameof(SteeringFeedbackProjection), "feed-histories", _histories,
            "attempt authority, stop receipts and the settlement files of the card");
    }

    /// <summary>Current-attempt histories in the order of <paramref name="tasks"/>.</summary>
    internal IReadOnlyList<SteeringHistory> ReadHistories(IReadOnlyList<TaskInfo> tasks)
    {
        // Versions are read before the facts they validate.
        var attempts = _attempts.ReadSteeringVersions();
        var histories = new SteeringHistory[tasks.Count];
        for (var i = 0; i < tasks.Count; i++) histories[i] = ReadHistory(tasks[i], attempts);
        return histories;
    }

    private SteeringHistory ReadHistory(TaskInfo task, IReadOnlyDictionary<string, long> attempts)
    {
        var authorityKey = TaskIdentity.AuthorityKey(task);
        var key = string.Join('\0', task.FolderPath, authorityKey, task.TaskKey);
        var sources = new HistorySources(attempts.GetValueOrDefault(authorityKey.Trim()),
            _stops.VersionFor(authorityKey), _stops.VersionFor(task.TaskKey));
        if (_histories.TryGet(key, IsCurrent, out var kept)) return kept.History;

        // One build at a time: simultaneous first requests share the result.
        lock (_historyBuildGate)
        {
            if (_histories.TryGet(key, IsCurrent, out kept)) return kept.History;
            var authority = _attempts.GetTaskProjection(authorityKey, includeArchived: false);
            var files = SettlementFiles(task, authority);
            var facts = Build(task, authority).History;
            var history = new SteeringHistory(Interlocked.Increment(ref _historyBuilds), facts);
            _histories.Set(key, new KeptHistory(sources, files, history), 512 + facts.Count * EstimatedFactBytes);
            return history;
        }

        bool IsCurrent(KeptHistory known)
            => known.Sources == sources && Array.TrueForAll(known.Files, file => file == Stamp(file.Path));
    }

    private static FileStamp[] SettlementFiles(TaskInfo task, AttemptAuthorityProjection authority)
    {
        var accepted = authority.ReviewAttempts
            .Where(review => review.Reports.Any(report => report.AuthorityStatus == AttemptWriteStatus.Accepted))
            .Select(review => RemoteReviewSettlementJournal.PathFor(task.FolderPath, review.AttemptId))
            .ToArray();
        return accepted.Length == 0
            ? []
            : [.. accepted.Append(RemoteDeliverySettlementStore.PathFor(task.FolderPath)).Select(Stamp)];
    }

    private static FileStamp Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(path, file.Length, file.LastWriteTimeUtc.Ticks) : new(path, -1, 0);
    }
}
