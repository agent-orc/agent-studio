using System.Globalization;
using System.Text;

namespace AgentStudio.Review;

/// <summary>
/// Per-card versions of the attempt facts that steering feedback shows
/// (AGT-5413). A committed write replaces the board snapshot, so the snapshot
/// reference tells when the versions have to be compared again. A heartbeat
/// is a committed write too, but it changes none of these facts and keeps
/// every version.
/// </summary>
public sealed partial class AttemptAuthorityService
{
    private sealed record SteeringVersionSet(
        BoardAuthoritySnapshot Snapshot,
        long ArchiveWrites,
        IReadOnlyDictionary<string, ArchiveIndexEntry>? ArchiveIndex,
        IReadOnlyDictionary<string, string> Facts,
        IReadOnlyDictionary<string, long> Versions);

    private SteeringVersionSet? _steeringVersions;
    private long _steeringVersion;
    private long _steeringArchiveEpoch;

    /// <summary>
    /// Version per task key; a key without attempts is missing. Read it before
    /// the projection it validates, so a write in between is seen next time.
    /// </summary>
    internal IReadOnlyDictionary<string, long> ReadSteeringVersions()
    {
        if (Volatile.Read(ref _steeringVersions) is { } known && IsCurrent(known)) return known.Versions;
        lock (_gate)
        {
            var previous = _steeringVersions;
            if (previous is not null && IsCurrent(previous)) return previous.Versions;

            var snapshot = _boardSnapshot;
            var archiveWrites = Interlocked.Read(ref _archiveWritesVersion);
            var archiveIndex = Volatile.Read(ref _archiveIndexFromDisk);
            if (previous is null || previous.ArchiveWrites != archiveWrites
                || !ReferenceEquals(previous.ArchiveIndex, archiveIndex))
                _steeringArchiveEpoch++;

            var facts = SteeringFactsLocked();
            var versions = new Dictionary<string, long>(facts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (taskKey, fact) in facts)
                versions[taskKey] = previous is not null
                    && previous.Facts.TryGetValue(taskKey, out var before)
                    && string.Equals(before, fact, StringComparison.Ordinal)
                        ? previous.Versions[taskKey]
                        : ++_steeringVersion;
            Volatile.Write(ref _steeringVersions,
                new SteeringVersionSet(snapshot, archiveWrites, archiveIndex, facts, versions));
            return versions;
        }
    }

    private bool IsCurrent(SteeringVersionSet known)
        => ReferenceEquals(known.Snapshot, Volatile.Read(ref _boardSnapshot))
           && known.ArchiveWrites == Interlocked.Read(ref _archiveWritesVersion)
           && ReferenceEquals(known.ArchiveIndex, Volatile.Read(ref _archiveIndexFromDisk));

    /// <summary>Exactly the attempt fields <c>SteeringFeedbackProjection.Build</c> reads, per card.</summary>
    private Dictionary<string, string> SteeringFactsLocked()
    {
        var texts = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var run in _state.RunAttempts)
        {
            live.Add(run.AttemptId);
            Add(run.TaskKey, "run", run.AttemptId, run.SourceAttemptId, run.State, run.LastFence, run.CreatedAt.Ticks,
                run.TerminalAt?.Ticks, run.TerminalOutcome, run.TerminalReason,
                run.Lease?.ExecutorId, run.Lease?.HostId, run.Lease?.AcquiredAt.Ticks);
        }
        foreach (var review in _state.ReviewAttempts)
        {
            live.Add(review.AttemptId);
            var accepted = review.Reports.LastOrDefault(report => report.AuthorityStatus == AttemptWriteStatus.Accepted);
            Add(review.TaskKey, "review", review.AttemptId, review.SourceRunAttemptId, review.CreatedAt.Ticks,
                review.Lease?.ExecutorId, accepted?.ReceivedAt.Ticks, accepted?.IdempotencyKey);
        }
        foreach (var (taskKey, attemptId) in _state.CurrentRunByTask) AddCurrent(taskKey, "current-run", attemptId);
        foreach (var (taskKey, attemptId) in _state.CurrentReviewByTask) AddCurrent(taskKey, "current-review", attemptId);
        return texts.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        // A compacted current attempt is read from the archive, whose content
        // has no per-card version; such a card follows the whole archive.
        void AddCurrent(string taskKey, string kind, string attemptId)
            => Add(taskKey, kind, attemptId, live.Contains(attemptId) ? null : _steeringArchiveEpoch);

        void Add(string taskKey, params object?[] values)
        {
            var key = Normalize(taskKey);
            if (!texts.TryGetValue(key, out var text)) texts[key] = text = new StringBuilder();
            foreach (var value in values)
            {
                // Length-prefixed, so two field lists never share one text.
                var part = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                text.Append(part.Length).Append(value is null ? '-' : ':').Append(part);
            }
        }
    }
}
