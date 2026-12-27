namespace AgentStudio.RunnerProtocol;

/// <summary>Which server-side handling a remote lease release receives.</summary>
public enum RemoteLeaseReleaseRoute
{
    /// <summary>No agent process started; the per-card failure budget decides Ready or escalation now.</summary>
    PrelaunchInfrastructure,

    /// <summary>The required reviewed base cannot be used; escalate without an automatic retry.</summary>
    ContinuationBaseUnavailable,

    ProjectDefinitionIncompatible,

    /// <summary>
    /// The card's own branch carries an invalid definition and no valid
    /// integration target definition could stand in (AGT-4822). Escalate as a
    /// card delivery defect without spending the runner-environment budget.
    /// </summary>
    CardDefinitionInvalid,

    /// <summary>
    /// AGT-5481: the run waited the full limit for a provider sign-in and never
    /// started an agent process. The card returns to its old Ready position and
    /// no failure budget changes.
    /// </summary>
    ProviderCapacityWait,

    /// <summary>A started detached worker disappeared; the AGT-2870 continuation applies.</summary>
    LostWorker,

    /// <summary>Any other release: the lease is freed and nothing else is decided here.</summary>
    Plain,
}

/// <summary>
/// Pure routing for <c>POST /api/runner/lease/release</c> (AGT-2932). The route
/// is decided once, before any side effect, so a run that never started cannot
/// reach the lost-worker continuation built for authority lost mid-run.
/// </summary>
public static class RemoteLeaseReleasePolicy
{
    public const string EnvironmentPreparationFailed = "runner-environment-preparation-failed";
    public const string SalvageFailed = "runner-salvage-failed";
    public const string ResultsHandlingFailed = "runner-results-handling-failed";

    public static readonly IReadOnlyList<string> PrelaunchInfrastructureOutcomes =
        [EnvironmentPreparationFailed, SalvageFailed, ResultsHandlingFailed];

    public static RemoteLeaseReleaseRoute Classify(string? outcome)
    {
        if (MonolithTransitionAdapter.ParksIncompatibleProjectDefinition(outcome))
            return RemoteLeaseReleaseRoute.ProjectDefinitionIncompatible;
        if (MonolithTransitionAdapter.ParksInvalidCardDefinition(outcome))
            return RemoteLeaseReleaseRoute.CardDefinitionInvalid;
        if (AgentStudio.TaskServer.Contracts.ContinuationBaseReasons.IsUnavailable(outcome))
            return RemoteLeaseReleaseRoute.ContinuationBaseUnavailable;
        if (outcome == AgentStudio.TaskServer.Contracts.RunnerWire.RunCapacityWaitReasons.Expired)
            return RemoteLeaseReleaseRoute.ProviderCapacityWait;
        if (outcome is EnvironmentPreparationFailed or SalvageFailed or ResultsHandlingFailed)
            return RemoteLeaseReleaseRoute.PrelaunchInfrastructure;
        return LostWorkerContinuationPolicy.IsLostWorkerRelease(outcome)
            ? RemoteLeaseReleaseRoute.LostWorker
            : RemoteLeaseReleaseRoute.Plain;
    }
}
