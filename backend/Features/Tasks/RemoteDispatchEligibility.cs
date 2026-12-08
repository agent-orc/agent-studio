namespace AgentStudio.Tasks;

/// <summary>
/// Canonical non-repository eligibility rules shared by Remote claim
/// selection and the queue-depth watcher. Keeping the rules here prevents the
/// watcher from counting cards that the next claim poll must refuse.
/// Repository registration and cached host preflight remain claim-time checks.
/// </summary>
public static class RemoteDispatchEligibility
{
    public static bool IsAssignedAndRunnable(
        TaskInfo task,
        ProjectSettings project,
        string runnerId,
        string? runnerName,
        TaskReferenceIndex references,
        IReadOnlyDictionary<string, TaskIntegrationStatus>? integration = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(references);

        return IsAssignedAndRoutable(task, project, runnerId, runnerName, references, integration)
               && BuildProfileGate.AllowsAutoPickup(project.BuildProfile);
    }

    /// <summary>
    /// Evaluates every non-repository claim rule except the build-profile gate.
    /// Claim and starvation scans use this form so gate-blocked Ready cards stay
    /// visible and can receive a durable rejection reason.
    /// </summary>
    public static bool IsAssignedAndRoutable(
        TaskInfo task,
        ProjectSettings project,
        string runnerId,
        string? runnerName,
        TaskReferenceIndex references,
        IReadOnlyDictionary<string, TaskIntegrationStatus>? integration = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(references);

        return ProjectExecutionPolicy.AllowsAutomaticPickup(project)
               // AGT-4782: an operator park holds the card in its lane, out of every claim.
               && task.OperatorPark is null
               && !TaskKinds.IsDecision(task.Kind)
               && !RetiredContainerTask.IsRetired(task)
               && ProjectExecutionPolicy.IsAssignedRemote(project, runnerId, runnerName)
               && AgentTypes.IsAutoPickupEligible(task.Agent)
               && !TaskSlugs.IsHumanDecisionNeeded(task.Id)
               && (!project.IntakeEnabled.GetValueOrDefault()
                   || task.Phase == LifecyclePhases.IntakePassed)
               && !BriefCheckGate.Holds(task)
               && references.EvaluateWaitsOn(task, integration, project.IntegrationBranch)
                   is { Blocked: false, CycleDetected: false };
    }

    public static bool IsClaimableReady(
        TaskInfo task,
        ProjectSettings project,
        string runnerId,
        string? runnerName,
        bool runnerReadOnly,
        TaskReferenceIndex references,
        IReadOnlyDictionary<string, TaskIntegrationStatus>? integration = null) =>
        task.State == TaskStates.Ready
        && IsAssignedAndRunnable(task, project, runnerId, runnerName, references, integration)
        && !runnerReadOnly;
}
