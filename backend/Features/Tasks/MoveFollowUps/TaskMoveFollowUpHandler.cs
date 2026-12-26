namespace AgentStudio.Tasks;

/// <summary>
/// Runs one follow-up that <see cref="TaskMoveFollowUpPolicy.Invalid"/>
/// accepted. Returns true when it is done (also when its card no longer
/// exists) and false when it should be retried.
/// </summary>
public class TaskMoveFollowUpHandler(
    TaskScannerService scanner,
    TaskProvenanceService provenance,
    ILogger<TaskMoveFollowUpHandler> logger,
    AgentStudio.Git.BranchReclaimTriggerService? branchReclaim = null)
{
    public virtual bool Handle(TaskMoveFollowUp followUp, CancellationToken ct)
    {
        switch (followUp.Kind)
        {
            case TaskMoveFollowUpKinds.Provenance:
                var card = scanner.FindJob(followUp.JobId, followUp.WatchPath)
                    ?? scanner.FindJob(followUp.TaskKey, followUp.WatchPath);
                if (card is null)
                {
                    logger.LogInformation("move-follow-up-card-gone kind={Kind} job={JobId}", followUp.Kind, followUp.JobId);
                    return true;
                }
                return provenance.CompleteTransition(card, followUp.Anchor!);
            case TaskMoveFollowUpKinds.BranchReclaim:
                // The trigger service logs and swallows its own failures.
                branchReclaim?.ReclaimAfterArchive(followUp.ProjectName, followUp.RepositoryRoot!, followUp.TaskKey,
                    followUp.FolderPath, ct);
                return true;
            default:
                throw new InvalidOperationException(
                    $"Unknown move follow-up kind '{followUp.Kind}'; TaskMoveFollowUpPolicy.Invalid refuses it.");
        }
    }
}
