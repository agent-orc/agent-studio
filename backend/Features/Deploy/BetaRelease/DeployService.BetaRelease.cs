using System.Text.Json;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

/// <summary>What the deploy records say about the Beta of a project and its way to Master.</summary>
/// <param name="Refusal">Why the lifecycle would refuse the Production deploy now; null when it would not.</param>
/// <param name="Attempted">An automatic release of this version already used its one attempt.</param>
internal sealed record BetaReleaseState(DeployEnvironment Beta, DeployEnvironment Master, Release? Live, bool Healthy,
    bool InMaster, bool Releasing, string? Refusal, bool Attempted, DeploySettingsResponse Settings);

/// <summary>
/// AGT-5572: releases the version that is live in the Beta to Master. It uses
/// the request and the approval of every other Production deploy.
/// </summary>
public sealed partial class DeployService
{
    /// <param name="reconcile">False for a read route, which must not write.</param>
    /// <returns>Null when the project does not declare both a Beta and a Master.</returns>
    internal BetaReleaseState? ReadBetaRelease(string project, bool reconcile)
    {
        lock (_gate)
        {
            return (reconcile ? SyncLocked(project) : ReadOnlySnapshot(project)) is { } snapshot
                ? BetaReleaseOf(project, snapshot, forRead: !reconcile) : null;
        }
    }

    private BetaReleaseState? BetaReleaseOf(string project, Snapshot snapshot, bool forRead = false)
    {
        var beta = snapshot.Environments.FirstOrDefault(item => item.Kind == EnvironmentKinds.Staging);
        var master = snapshot.Environments.FirstOrDefault(item => item.Kind == EnvironmentKinds.Production);
        if (beta is null || master is null) return null;
        var settings = SettingsFor(project);
        var status = StatusOf(project, null, snapshot)!.First(item => item.Environment.Id == beta.Id);
        if (status.CurrentRelease is not { } live)
            return new(beta, master, null, false, false, false, null, false, settings);
        var runs = snapshot.Runs.Where(item => item.EnvironmentId == master.Id && item.Tenant is null
            && item.ReleaseId == live.Id).ToArray();
        var inMaster = CurrentIn(project, snapshot, master.Id)?.Id == live.Id;
        var releasing = runs.Any(item => DeploymentStates.IsActive(item.State) && item.State != DeploymentStates.AwaitingApproval);
        return new(beta, master, live,
            status.Health == EnvironmentHealth.Healthy && !status.ReleaseUncertain && !HasOpenIncident(project, beta.Id),
            inMaster, releasing,
            inMaster || releasing ? null : MasterRefusal(project, snapshot, snapshot.Records[live.Id], master, forRead),
            BetaReleasePolicy.Attempted(runs), settings);
    }

    /// <summary>
    /// Queues the Production deploy of the release that is live in the Beta.
    /// The deploy state, the hold and the class are read again under the lock,
    /// so no other deploy comes in between.
    /// </summary>
    /// <param name="decisionId">The decision record of an answered release; null when a person releases.</param>
    /// <param name="decision">Written before the run, so an interrupted start never hides who decided.</param>
    internal DeployOutcome<Deployment> ReleaseBeta(string project, string releaseId, DeployActor actor, string? decisionId,
        DeployAuditEntry? decision)
    {
        lock (_gate)
        {
            if (SyncLocked(project) is not { } snapshot || BetaReleaseOf(project, snapshot) is not { } state)
                return DeployOutcome<Deployment>.NotFound($"Project '{project}' declares no Beta and Master.");
            if (state.Settings.HoldAutomatic) return DeployOutcome<Deployment>.Conflict(BetaReleasePolicy.OnHold);
            if (state.Live?.Id != releaseId || !state.Healthy)
                return DeployOutcome<Deployment>.Conflict(BetaReleasePolicy.BetaChanged);
            if (state.InMaster || state.Releasing || decisionId is not null && state.Attempted)
                return DeployOutcome<Deployment>.Conflict(BetaReleasePolicy.AlreadyReleased);
            if (state.Refusal is { } refusal) return DeployOutcome<Deployment>.Conflict(refusal);
            if (decision is not null) _store.AppendAudit(project, [decision]);
            var waiting = snapshot.Runs.LastOrDefault(item => item.EnvironmentId == state.Master.Id && item.Tenant is null
                && item.ReleaseId == releaseId && item.State == DeploymentStates.AwaitingApproval);
            var requested = waiting is not null
                ? DeployOutcome<Deployment>.Ok(ToContract(project, waiting))
                : RequestDeployment(project, releaseId, new(state.Master.Id) { TriggeredBy = decisionId }, actor);
            return requested.Value is { State: DeploymentStates.AwaitingApproval } run
                ? Approve(project, run.Id, actor, triggeredBy: decisionId) : requested;
        }
    }

    /// <summary>
    /// Takes an answered release back that no deploy host has claimed yet.
    /// A deploy that already started goes on, as with every other hold.
    /// </summary>
    internal void StopHeldBetaRelease(string project)
    {
        lock (_gate)
        {
            foreach (var run in SyncLocked(project)?.Runs.Where(item => item.ReleasedByDecision
                         && item.State == DeploymentStates.Queued).ToArray() ?? [])
                Close(project, run, new DeployActor(BetaReleasePolicy.HoldActor, false), rejected: false, closesPromotion: false);
        }
    }

    /// <summary>Writes a decision once; a repeat after a restart finds the stored entry.</summary>
    internal void AuditBetaDecision(string project, DeployAuditEntry entry)
    {
        lock (_gate)
        {
            if (!_store.ReadAudit(project, int.MaxValue).Any(item => item.Action == entry.Action
                    && item.ReleaseId == entry.ReleaseId && item.AtUtc == entry.AtUtc))
                _store.AppendAudit(project, [entry]);
        }
    }

    private string? MasterRefusal(string project, Snapshot snapshot, ReleaseRecord record, DeployEnvironment master, bool forRead)
    {
        var waiting = snapshot.Runs.LastOrDefault(item => item.EnvironmentId == master.Id && item.Tenant is null
            && item.ReleaseId == record.Release.Id && item.State == DeploymentStates.AwaitingApproval);
        if (record.Environments.All(item => item.Id != master.Id)) return MissingSnapshot(record.Release, master).Error;
        var admission = ProductionAdmission(project, snapshot, record, master, null,
            waiting?.ApprovalRequest is null ? null : waiting.DeployClass);
        // The hold has its own line in the deploy area.
        if (admission?.Decision.Outcome == DeployClassOutcome.Hold) return null;
        var decision = StandardLifecyclePolicy.Decide(Facts(project, snapshot, record.Release, master, DeployIntent.Deploy,
            approve: false, new DeployActor(BetaReleasePolicy.Actor, false), waiting?.Id, null)
            with { ClassDecision = admission?.Decision });
        // AGT-5568: a version that lacks a live quick change is not ready, so nobody is asked about it.
        return decision.Outcome == LifecycleOutcome.Reject ? decision.Reason
            : QuickChangesMissing(project, master.Kind, record.Release.CommitSha, forRead);
    }

    /// <summary>An unreadable health state counts as an incident: nothing goes to Master on unknown health.</summary>
    private bool HasOpenIncident(string project, string environmentId)
    {
        try
        {
            var prefix = HealthCheckStore.Key(environmentId, "");
            return _health?.Load(project).Checks.Any(item => item.Key.StartsWith(prefix, StringComparison.Ordinal)
                && item.Value.OpenIncident is not null) == true;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Cannot read the health-check state of {Project} for the Beta release", project);
            return true;
        }
    }
}
