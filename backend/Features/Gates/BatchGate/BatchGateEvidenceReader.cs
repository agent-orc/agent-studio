using static AgentStudio.Gates.BatchGateFailureRanking;

namespace AgentStudio.Gates;

/// <summary>Reads completed failure evidence and reuses it while the file metadata matches.</summary>
internal sealed class BatchGateEvidenceReader(Func<string, IEnumerable<string>> readLines)
{
    private const int Capacity = 512;
    private readonly object _sync = new();
    private readonly Dictionary<EvidenceKey, LinkedListNode<CacheEntry>> _entries = [];
    private readonly LinkedList<CacheEntry> _recency = new();

    private readonly record struct EvidenceKey(string Path, string BatchId, string BatchRunId,
        string GateRunId, string TestedSha);
    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);
    private sealed record CacheEntry(EvidenceKey Key, FileStamp Stamp, IReadOnlyList<EvidenceFailure> Failures);

    public IReadOnlyList<BatchTestFailure> Read(BatchGateExecutionFact fact)
    {
        if (fact.BatchId is null || fact.BatchRunId is null || string.IsNullOrWhiteSpace(fact.EvidenceGateRunId))
            return [];

        var key = new EvidenceKey(fact.EvidencePath, fact.BatchId, fact.BatchRunId, fact.EvidenceGateRunId, fact.TestedSha);
        var failures = ReadFailures(key, fact);
        return failures.Select(failure => new BatchTestFailure(failure.TestName, key.BatchId, key.BatchRunId,
            fact.MemberKeys ?? [], fact.CompletedAtUtc, failure.ErrorExcerpt, failure.FlakyRerunPassed)).ToArray();
    }

    private IReadOnlyList<EvidenceFailure> ReadFailures(EvidenceKey key, BatchGateExecutionFact fact)
    {
        lock (_sync)
        {
            var stamp = ReadStamp(key.Path);
            if (_entries.TryGetValue(key, out var cached))
            {
                _recency.Remove(cached);
                if (stamp.HasValue && cached.Value.Stamp == stamp.Value)
                {
                    _recency.AddLast(cached);
                    return cached.Value.Failures;
                }
                _entries.Remove(key);
            }
            if (stamp is null)
                throw new FileNotFoundException("Batch gate failure ranking evidence is unavailable.", key.Path);

            var failures = ParseEvidence(fact, readLines(key.Path));
            // An append during parsing must not publish the result under the earlier metadata.
            if (stamp == ReadStamp(key.Path))
            {
                _entries.Add(key, _recency.AddLast(new CacheEntry(key, stamp.Value, failures)));
                if (_recency.Count > Capacity)
                {
                    _entries.Remove(_recency.First!.Value.Key);
                    _recency.RemoveFirst();
                }
            }
            return failures;
        }
    }

    private static FileStamp? ReadStamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : null;
    }
}
