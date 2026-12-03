using AgentStudio.Diagnostics;

namespace AgentStudio.Pipeline;

/// <summary>Projects persisted batch executions into per-project failure evidence.</summary>
internal sealed class BatchGateFailureProjection(
    Func<string, IReadOnlyList<BatchGateExecutionFact>> listExecutions,
    Func<BatchGateExecutionFact, IReadOnlyList<BatchTestFailure>> readFailureEvidence,
    Func<string, IReadOnlyList<BatchFlakySuspectView>> listFlakySuspects)
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ProjectFailures> _projects = new(StringComparer.Ordinal);

    private sealed class ProjectFailures
    {
        public List<BatchTestFailure> Failures { get; } = [];
        public List<BatchGateExecutionFact> UnreadableFacts { get; } = [];
    }

    public void RecordExecution(BatchGateExecutionFact fact, Action<BatchGateExecutionFact> persist)
    {
        lock (_sync)
        {
            // Keep the append and projection update under the first scan's lock
            // so the scan and the writer cannot both add the same execution.
            persist(fact);
            if (_projects.TryGetValue(fact.Project, out var projection))
                AppendEvidence(projection, fact);
        }
    }

    public BatchTestFailureReport Rank(string project, DateTimeOffset now, int windowDays)
    {
        if (windowDays is < 1 or > 90) throw new ArgumentOutOfRangeException(nameof(windowDays));
        lock (_sync)
        {
            var retentionCutoff = now.AddDays(-90);
            var projection = GetProjectFailures(project, retentionCutoff);
            projection.Failures.RemoveAll(failure => failure.AtUtc < retentionCutoff);
            var suspects = listFlakySuspects(project).Where(view => view.Active)
                .Select(view => view.Mark.BatchId + "/" + view.Mark.RedRunId)
                .ToHashSet(StringComparer.Ordinal);
            var windowCutoff = now.AddDays(-windowDays);
            return new BatchTestFailureReport(project, windowDays,
                BatchGateFailureRanking.Rank(projection.Failures, now, windowDays, suspects),
                projection.UnreadableFacts.Count(fact => fact.CompletedAtUtc >= windowCutoff
                    && fact.CompletedAtUtc <= now));
        }
    }

    public IReadOnlyList<BatchTestFailure> RunFailures(string project, string batchId, string batchRunId)
    {
        lock (_sync)
            return GetProjectFailures(project).Failures
                .Where(failure => failure.BatchId == batchId && failure.RunId == batchRunId).ToArray();
    }

    // Callers hold _sync. Only a ranking read supplies a retention cutoff and retries evidence.
    private ProjectFailures GetProjectFailures(string project, DateTimeOffset? retentionCutoff = null)
    {
        if (!_projects.TryGetValue(project, out var projection))
        {
            projection = new ProjectFailures();
            foreach (var fact in listExecutions(project).Where(fact => fact.BatchId is not null
                         && (retentionCutoff is null || fact.CompletedAtUtc >= retentionCutoff)))
                AppendEvidence(projection, fact);
            _projects[project] = projection;
        }
        else if (retentionCutoff is not null && projection.UnreadableFacts.Count > 0)
        {
            var retry = projection.UnreadableFacts.ToArray();
            projection.UnreadableFacts.Clear();
            foreach (var fact in retry.Where(fact => fact.CompletedAtUtc >= retentionCutoff))
                AppendEvidence(projection, fact);
        }
        return projection;
    }

    private void AppendEvidence(ProjectFailures projection, BatchGateExecutionFact fact)
    {
        // The default reader returns an empty list for facts without a gate ID.
        try { projection.Failures.AddRange(readFailureEvidence(fact)); }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            projection.UnreadableFacts.Add(fact);
            SilentCatch.Note(exception, "Batch gate failure ranking will retry unreadable evidence");
        }
    }
}
