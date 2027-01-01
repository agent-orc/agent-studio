using AgentStudio.Diagnostics;

namespace AgentStudio.Gates;

/// <summary>Indexes persisted executions and reads their failure evidence on demand.</summary>
internal sealed class BatchGateFailureProjection(
    Func<string, IReadOnlyList<BatchGateExecutionFact>> listExecutions,
    Func<BatchGateExecutionFact, IReadOnlyList<BatchTestFailure>> readFailureEvidence,
    Func<string, IReadOnlyList<BatchFlakySuspectView>> listFlakySuspects)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, List<BatchGateExecutionFact>> _projects = new(StringComparer.Ordinal);

    public void RecordExecution(BatchGateExecutionFact fact, Action<BatchGateExecutionFact> persist)
    {
        lock (_sync)
        {
            // The first scan and a concurrent append must see each fact exactly once.
            persist(fact);
            if (fact.BatchId is not null && _projects.TryGetValue(fact.Project, out var executions))
                executions.Add(fact);
        }
    }

    public BatchTestFailureReport Rank(string project, DateTimeOffset now, int windowDays)
    {
        if (windowDays is < 1 or > 90) throw new ArgumentOutOfRangeException(nameof(windowDays));
        lock (_sync)
        {
            var executions = GetProjectExecutions(project);
            var retentionCutoff = now.AddDays(-90);
            executions.RemoveAll(fact => fact.CompletedAtUtc < retentionCutoff);
            var windowCutoff = now.AddDays(-windowDays);
            var failures = new List<BatchTestFailure>();
            var pending = 0;
            foreach (var fact in executions)
            {
                if (fact.CompletedAtUtc < windowCutoff || fact.CompletedAtUtc > now) continue;
                if (ReadEvidence(fact, readFailureEvidence) is { } evidence) failures.AddRange(evidence);
                else pending++;
            }

            var suspects = listFlakySuspects(project).Where(view => view.Active)
                .Select(view => view.Mark.BatchId + "/" + view.Mark.RedRunId)
                .ToHashSet(StringComparer.Ordinal);
            return new BatchTestFailureReport(project, windowDays,
                BatchGateFailureRanking.Rank(failures, now, windowDays, suspects), pending);
        }
    }

    public IReadOnlyList<BatchTestFailure> RunFailures(string project, string batchId, string batchRunId)
    {
        lock (_sync)
            return ReadFailures(ExecutionsForRun(project, batchId, batchRunId), readFailureEvidence);
    }

    internal IReadOnlyList<BatchGateExecutionFact> RunExecutions(string project, string batchId, string batchRunId)
    {
        lock (_sync)
            return ExecutionsForRun(project, batchId, batchRunId);
    }

    private BatchGateExecutionFact[] ExecutionsForRun(string project, string batchId, string runId)
        => GetProjectExecutions(project)
            .Where(fact => fact.BatchId == batchId && fact.BatchRunId == runId).ToArray();

    internal static IReadOnlyList<BatchTestFailure> ReadFailures(IReadOnlyList<BatchGateExecutionFact> facts,
        Func<BatchGateExecutionFact, IReadOnlyList<BatchTestFailure>> read)
        => facts.SelectMany(fact => ReadEvidence(fact, read) ?? []).ToArray();

    // Callers hold _sync.
    private List<BatchGateExecutionFact> GetProjectExecutions(string project)
    {
        if (!_projects.TryGetValue(project, out var executions))
        {
            executions = listExecutions(project).Where(fact => fact.BatchId is not null).ToList();
            _projects.Add(project, executions);
        }
        return executions;
    }

    private static IReadOnlyList<BatchTestFailure>? ReadEvidence(BatchGateExecutionFact fact,
        Func<BatchGateExecutionFact, IReadOnlyList<BatchTestFailure>> read)
    {
        try { return read(fact); }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            SilentCatch.Note(exception, "Batch gate failure ranking will retry unreadable evidence");
            return null;
        }
    }
}
