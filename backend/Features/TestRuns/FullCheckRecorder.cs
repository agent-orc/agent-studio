using AgentStudio.Gates;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TestRuns;

/// <summary>Observes completed receipts. History is outside verdict and custody decisions.</summary>
public sealed class FullCheckRecorder(FullCheckStore store, ProjectRegistry projects, ILogger<FullCheckRecorder> logger)
{
    public bool PostMerge(string projectId, PostMergeRunRecord run, IReadOnlyDictionary<string, FullCheckReport>? reports)
        => !FullCheckPolicy.Includes(run) || Publish(projectId, run.Id, () => FullCheckPolicy.PostMerge(run, reports));

    public void Gate(GateRunLedgerRow row, BuildTestGateRequest request, BuildTestGateResult result)
    {
        if (!FullCheckPolicy.Includes(request, result)) return;
        var project = projects.FindByIdOrDisplayName(row.Project) ?? projects.FindByShortCode(row.Project);
        if (project is null)
        {
            logger.LogWarning("Full check {RunId} has unknown project {Project}", row.RunId, row.Project);
            return;
        }
        Publish(project.Id, row.RunId, () => FullCheckPolicy.Gate(row, request, result));
    }

    public bool Promotion(string projectId, ReleaseSuiteVerdict verdict, PromotionCheckRequest check)
        => Publish(projectId, check.RunId, () => FullCheckPolicy.Promotion(verdict, check));

    private bool Publish(string projectId, string runId, Func<FullCheckCapture> capture)
    {
        try
        {
            var snapshot = capture();
            store.Append(projectId, snapshot.Check, snapshot.Reports);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Full check history unavailable for project {ProjectId}, run {RunId}",
                projectId, runId);
            return false;
        }
        try { store.Prune(); }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Full check retention failed after recording run {RunId}", runId);
        }
        return true;
    }
}
