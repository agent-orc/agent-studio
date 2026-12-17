using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Deploy;

public enum DeployIntent { Deploy, Redeploy, Rollback }

public enum LifecycleOutcome { Queue, AwaitApproval, Reject }

/// <summary>Where a release stands against the environment's current release.</summary>
public enum ReleasePosition { NoCurrent, Newer, Current, Older }

/// <summary>
/// Plain facts the application service collects before asking the lifecycle.
/// "Other" runs exclude the run being approved.
/// </summary>
public sealed record LifecycleRequest(
    DeployIntent Intent,
    DeployEnvironment Environment,
    DeployActor Actor,
    bool ApproveNow,
    bool ReleaseSucceededInPreviousEnvironment,
    ReleasePosition Position,
    bool IsRollbackTarget,
    bool OtherActiveRunForRelease,
    bool OtherRunOnHost)
{
    public DeployClassDecision? ClassDecision { get; init; }
    public IReadOnlyList<ProjectLifecyclePhase> Phases { get; init; } = [];
}

/// <param name="Forbidden">The rejection is about the actor's approval role, not the environment's state.</param>
public sealed record LifecycleDecision(LifecycleOutcome Outcome, string? ApprovedBy, string? Reason, bool Forbidden = false)
{
    public static LifecycleDecision Reject(string reason) => new(LifecycleOutcome.Reject, null, reason);
}

/// <summary>
/// The P1 standard lifecycle (Dossier "Bereitstellung", section 2): Staging
/// deploys automatically after integration. Class-based Production admission
/// supplies its own decision from DeployClassPolicy; other protected phases
/// follow their declared approval roles.
/// One run at a time reaches the deploy host of an environment, a deploy only
/// moves forward, and only a rollback moves back. Pure: no clock, storage or
/// HTTP.
/// </summary>
public static class StandardLifecyclePolicy
{
    public const string ApprovalRoles = "Owner or Maintainer";

    /// <summary>A declared lifecycle environment without approval deploys automatically.</summary>
    public static bool IsAutomatic(DeployEnvironment environment)
        => environment.Automatic ?? (environment.Kind != EnvironmentKinds.Preview && !RequiresApproval(environment));

    public static bool RequiresApproval(DeployEnvironment environment)
        => environment.Protected ?? environment.Kind == EnvironmentKinds.Production;

    /// <summary>
    /// Whether a lifecycle phase name means the environment: Staging and
    /// Production by kind, every other declared environment by its id.
    /// </summary>
    public static bool Names(string? phase, DeployEnvironment environment)
        => phase is not null && (environment.Kind == EnvironmentKinds.Other
            ? phase == environment.Id : phase == environment.Kind);

    public static ProjectLifecyclePhase? PhaseFor(IEnumerable<ProjectLifecyclePhase> phases, DeployEnvironment environment)
        => phases.FirstOrDefault(item => Names(item.Phase, environment));

    /// <summary>
    /// The phase that starts at integration: the first one that does not name
    /// an <see cref="EnvironmentKinds.Other"/> environment. A Dev phase before
    /// it starts on its own once its requirement holds.
    /// </summary>
    public static ProjectLifecyclePhase? IntegrationPhase(IEnumerable<ProjectLifecyclePhase> phases,
        IReadOnlyList<DeployEnvironment> environments)
        => phases.FirstOrDefault(phase =>
            environments.FirstOrDefault(item => Names(phase.Phase, item))?.Kind != EnvironmentKinds.Other);

    /// <summary>
    /// The standard lifecycle with every declared <see cref="EnvironmentKinds.Other"/>
    /// environment it does not name, inserted at its lifecycle position. The
    /// phase is automatic without approval, needs Owner or Maintainer when the
    /// environment is protected, and requires the phase before it, if any. A
    /// named lifecycle such as hotfix keeps exactly the phases it declares.
    /// </summary>
    public static IReadOnlyList<ProjectLifecyclePhase> WithDeclaredPhases(IReadOnlyList<ProjectLifecyclePhase> phases,
        IReadOnlyList<DeployEnvironment> environments)
    {
        var ordered = environments.Where(item => item.Kind != EnvironmentKinds.Preview)
            .OrderBy(item => item.Order).ToArray();
        if (!ordered.Any(environment => environment.Kind == EnvironmentKinds.Other && PhaseFor(phases, environment) is null))
            return phases;
        var result = new List<ProjectLifecyclePhase>();
        var remaining = new Queue<ProjectLifecyclePhase>(phases);
        foreach (var environment in ordered)
        {
            if (environment.Kind != EnvironmentKinds.Other || PhaseFor(phases, environment) is not null)
            {
                while (remaining.Count > 0)
                {
                    var next = remaining.Dequeue();
                    result.Add(next);
                    if (Names(next.Phase, environment)) break;
                }
                continue;
            }
            var approval = RequiresApproval(environment) ? (IReadOnlyList<string>)["Owner", "Maintainer"] : [];
            result.Add(new(environment.Id, approval.Count == 0 && IsAutomatic(environment), approval,
                result.LastOrDefault()?.Phase));
        }
        result.AddRange(remaining);
        return result;
    }

    public static DeployIntent IntentFor(string trigger) => trigger switch
    {
        DeploymentTriggers.Redeploy => DeployIntent.Redeploy,
        DeploymentTriggers.Rollback or DeploymentTriggers.AutomaticRollback => DeployIntent.Rollback,
        _ => DeployIntent.Deploy,
    };

    /// <summary>
    /// Decides a new request, and decides again when a waiting run is
    /// approved, because the environment may have moved on meanwhile.
    /// </summary>
    public static LifecycleDecision Decide(LifecycleRequest request)
    {
        var environment = request.Environment;
        if (request.ClassDecision is { Outcome: DeployClassOutcome.Refuse or DeployClassOutcome.Hold } refused)
            return LifecycleDecision.Reject(refused.Reason!);
        var phase = request.Phases.Count == 0 ? null : PhaseFor(request.Phases, environment);
        if (request.Phases.Count > 0 && phase is null)
            return LifecycleDecision.Reject($"Channel lifecycle has no phase for {environment.Name}.");
        if (request.OtherActiveRunForRelease)
            return LifecycleDecision.Reject(
                $"This release is already queued, running or awaiting approval in {environment.Name}.");
        if (request.OtherRunOnHost)
            return LifecycleDecision.Reject(
                $"Wait until the active deployment in {environment.Name} has finished.");
        var rejection = request.Intent switch
        {
            DeployIntent.Deploy => request.Position switch
            {
                ReleasePosition.Current => $"The release is already current in {environment.Name}. Use redeploy.",
                ReleasePosition.Older => $"The release is older than the current release in {environment.Name}. Use rollback.",
                _ => request.ClassDecision is null && (phase?.Requires is not null || phase is null && environment.Order > 0)
                    && !request.ReleaseSucceededInPreviousEnvironment
                    ? $"{environment.Name} requires a successful deployment of this release to {phase?.Requires ?? "the previous environment"}."
                    : null,
            },
            DeployIntent.Redeploy => request.Position == ReleasePosition.Current
                ? null : $"Redeploy runs only the current release of {environment.Name}.",
            _ => request.IsRollbackTarget
                ? null : $"Rollback runs only the release before the current one in {environment.Name}.",
        };
        if (rejection is not null) return LifecycleDecision.Reject(rejection);

        if (request.ClassDecision is { } admission)
        {
            if (admission.Outcome == DeployClassOutcome.Start) return new(LifecycleOutcome.Queue, null, null);
            if (!request.ApproveNow) return new(LifecycleOutcome.AwaitApproval, null, null);
            return request.Actor is { IsApprover: true, ApprovalRole: "Owner" }
                ? new(LifecycleOutcome.Queue, request.Actor.Id, null)
                : new(LifecycleOutcome.Reject, null, "Deployment approval requires the Owner.", true);
        }

        if (!(phase?.Approval.Count > 0 || phase is null && RequiresApproval(environment)))
            return new(LifecycleOutcome.Queue, null, null);
        if (!request.ApproveNow)
            return new(LifecycleOutcome.AwaitApproval, null, null);
        var permitted = request.Actor.IsApprover
            && (phase is null || request.Actor.ApprovalRole is null
                || phase.Approval.Contains(request.Actor.ApprovalRole, StringComparer.Ordinal));
        return permitted
            ? new(LifecycleOutcome.Queue, request.Actor.Id, null)
            : new(LifecycleOutcome.Reject, null,
                $"{environment.Name} approval requires {string.Join(" or ", phase?.Approval ?? ["Owner", "Maintainer"])}.", true);
    }

    /// <summary>Approve or reject a deployment that waits for approval.</summary>
    public static string? ApprovalRejection(string deploymentState, DeployActor actor)
    {
        if (deploymentState != DeploymentStates.AwaitingApproval)
            return "The deployment is not awaiting approval.";
        return actor.IsApprover ? null : $"Approval requires the {ApprovalRoles} role.";
    }

    /// <summary>
    /// When a run is queued, which other run waiting for approval in the same
    /// environment can no longer be approved validly. A forward deploy of a
    /// newer release stays valid; so does a rollback when the current release
    /// is only redeployed. Every other waiting run is superseded.
    /// </summary>
    public static bool Supersedes(DeployIntent queued, DeployIntent waiting, bool waitingReleaseIsNewer)
        => !(waiting == DeployIntent.Deploy && waitingReleaseIsNewer)
           && !(queued == DeployIntent.Redeploy && waiting == DeployIntent.Rollback);

    /// <summary>
    /// Cancel before a host claims, abort while the host runs. Closing a
    /// pending production promotion is an approval decision, and aborting a
    /// running production deploy interrupts production, so both need the
    /// approver.
    /// </summary>
    public static string? CancelRejection(string deploymentState, DeployEnvironment environment, DeployActor actor,
        bool closesPromotion)
    {
        if (DeploymentStates.IsFinished(deploymentState))
            return "The deployment has already finished.";
        var needsApprover = deploymentState switch
        {
            DeploymentStates.AwaitingApproval => closesPromotion,
            DeploymentStates.Running => RequiresApproval(environment),
            _ => false,
        };
        return needsApprover && !actor.IsApprover
            ? $"{(deploymentState == DeploymentStates.Running ? "Aborting a running" : "Closing the approval of a")} "
              + $"{environment.Name} deployment requires the {ApprovalRoles} role."
            : null;
    }
}
