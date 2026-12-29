using System.Text.Json;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5567, AGT-5571: puts a checked quick change live in Beta or Master and
/// takes it back. It uses the releases, runs and host jobs of every other deploy.
/// </summary>
public sealed partial class DeployService
{
    internal const string QuickActor = "quick-change";

    /// <summary>The target is busy; the same request is right again once it is idle.</summary>
    internal const string WaitForTarget = "target-busy";

    /// <summary>How long a rollback that failed on the host waits before the next one.</summary>
    internal static readonly TimeSpan RetryTakeBackAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Stores the built files as an artifact and queues their release for the
    /// target of the change. Repeating it after a stop of Studio returns the same release and
    /// queues nothing twice. <paramref name="liveCommit"/> is read under the
    /// deploy lock, so no other deploy comes in between.
    /// </summary>
    internal DeployOutcome<Release> CreateQuickRelease(string project, string cardKey, string commit,
        string packagePath, Func<string?> liveCommit)
    {
        var change = _store.ReadQuickChanges(project).FirstOrDefault(item =>
            string.Equals(item.CardKey, cardKey, StringComparison.OrdinalIgnoreCase));
        // Without a record there is no artifact either, so its target does not matter then.
        var target = change?.Target ?? QuickMarkTargets.Beta;
        if (SwitchRefusal(project, target) is { } refusal) return DeployOutcome<Release>.Conflict(refusal);
        var artifact = _environments.RegisterQuickArtifact(project, change, commit, packagePath);
        if (artifact is null) return DeployOutcome<Release>.Conflict(QuickReleasePolicy.NotChecked);
        var baseCommit = change!.BaseCommit!;
        var repo = _git.ResolveRepoRootForProject(project);
        var declared = OfTarget(_environments.DeclarationsAtCommit(project, commit), target);
        if (repo is null || declared is null || QuickReleasePolicy.EnvironmentRefusal(declared, target) is not null)
            return DeployOutcome<Release>.Conflict(
                $"Studio could not read the {QuickReleasePolicy.NameOf(target)} declaration of the quick commit.");
        var kind = QuickReleasePolicy.EnvironmentKind(target);
        var definition = ReadDefinition(repo, commit)?.Definition?.Deployment;
        // Studio puts the version before back by itself, so nobody is asked after a failure.
        declared = declared with { GuidedFailure = false };

        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            var environment = snapshot?.Environments.FirstOrDefault(item => item.Id == declared.Id);
            if (snapshot is null || environment is null) return DeployOutcome<Release>.Conflict(QuickReleasePolicy.Missing(target));
            var id = ReleaseSnapshot.Id(project, commit, [artifact]);
            if (snapshot.Runs.Any(item => item.ReleaseId == id)) return DeployOutcome<Release>.Ok(snapshot.ReleaseById[id]);
            if (SwitchRefusal(project, target) is { } changed) return DeployOutcome<Release>.Conflict(changed);
            if (TargetBusy(snapshot, environment.Id))
                return DeployOutcome<Release>.Conflict(Busy(target), WaitForTarget);
            var current = CurrentIn(project, snapshot, environment.Id);
            if (current is null || !string.Equals(current.CommitSha, baseCommit, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(liveCommit(), baseCommit, StringComparison.OrdinalIgnoreCase))
                return DeployOutcome<Release>.Conflict(QuickReleasePolicy.Changed(target));
            if (_benchRuns?.FindByProject(project) is { } benchmark
                && !AgentStudio.Benchmarks.BenchPhasePolicy.AllowsDeploy(benchmark, id, declared.Kind, declared.Hosting?.Domains ?? []))
                return DeployOutcome<Release>.Conflict("The benchmark phase does not permit this deployment yet.");

            var now = _clock.GetUtcNow().UtcDateTime;
            var release = new Release(id, project, ReleaseSnapshot.NextVersion(snapshot.Releases, now), commit, [artifact],
                ReleaseSnapshot.ProcessVersion(definition, [declared]), ReleaseSnapshot.VariablesVersion(definition, [declared]),
                [change.CardKey], now, current.Channel)
            {
                Quick = new(change.CardKey, baseCommit, current.Id, current.Quick?.OrderAtUtc ?? current.CreatedAtUtc, target),
            };
            // Only the target belongs to this release, so a job for another environment cannot be verified either.
            var (record, _) = _store.AppendRelease(project, new(release, [declared])
            {
                Lifecycle = [new(kind, true, [], null)],
                Tenants = definition?.Tenants ?? [], Variables = definition?.Variables ?? [],
            });
            release = record.Release;
            // Written before the job: a stop of Studio in between repeats the entry, but never hides who marked the card.
            Persist(project, snapshot.Runs, [], [new(now, QuickActor, "release-created", release.Id, null, environment.Id,
                $"Quick release {release.Version} of card {change.CardKey} for {QuickReleasePolicy.NameOf(target)}. "
                + $"Commit: {commit} on {ShortSha(baseCommit)}. Marked by: {change.MarkedBy ?? "not recorded"}. "
                + $"Check: short check {change.Check!.RunId}, not the full check.")]);
            var (variables, secrets) = ResolveVariables(record, kind, null);
            var job = _environments.QueueDeployment(project, declared, artifact, QuickActor, rollback: false,
                releaseId: release.Id, variables: variables, secretVariableRefs: secrets);
            if (job is null) return DeployOutcome<Release>.Conflict("The deploy job could not be queued.");
            var responsible = Responsible(project, new DeployActor(QuickActor, false));
            var run = NewRun(release, environment, record.Environments, DeploymentStates.Queued, DeploymentTriggers.Deploy,
                QuickActor, null, job, now, record.Lifecycle) with
            {
                DeployClass = SettingsFor(project).DeployClass, AutomaticApproval = true,
                ResponsibleMemberId = responsible?.Id, ResponsibleMemberName = responsible?.Name,
            };
            var log = new List<DeploymentLogEntry>
            {
                new(run.Id, run.DeployStep, now, $"Quick change {change.CardKey} queued for {environment.Name} as release {release.Version}."),
            };
            if (HostChange(record, environment.Id, job) is { } moved) log.Add(new(run.Id, run.DeployStep, now, moved));
            var audit = new List<DeployAuditEntry>
            {
                new(now, QuickActor, "deployment-queued", release.Id, run.Id, environment.Id,
                    $"Release {release.Version} queued for {environment.Name}."),
            };
            var runs = new List<DeploymentRecord>([.. snapshot.Runs, run]);
            Supersede(project, snapshot, runs, run, DeployIntent.Deploy, release, new DeployActor(QuickActor, false), log, audit, now);
            Persist(project, runs, log, audit);
            return DeployOutcome<Release>.Ok(release);
        }
    }

    /// <summary>The release of a quick change and the run that switches its target to it; null before the switch.</summary>
    internal (Release Release, Deployment Run, string Address)? QuickSwitch(string project, string cardKey, string commit)
    {
        lock (_gate)
        {
            var record = _store.ReadReleaseRecords(project).LastOrDefault(item => item.Release.CommitSha == commit
                && string.Equals(item.Release.Quick?.CardKey, cardKey, StringComparison.OrdinalIgnoreCase));
            var run = record is null ? null : SyncLocked(project)?.Deployments(project)
                .Where(item => item.ReleaseId == record.Release.Id).MinBy(item => item.CreatedAtUtc);
            return run is null ? null : (record!.Release, run, record.Environments[0].Address);
        }
    }

    /// <summary>
    /// Queues the rollback from one of <paramref name="releases"/> to
    /// <paramref name="previousReleaseId"/>. Without a value the target already
    /// runs another release, so nothing is left to take back.
    /// </summary>
    internal DeployOutcome<Deployment?> TakeBackQuickReleases(string project, IReadOnlyCollection<string> releases,
        string previousReleaseId, string reason)
    {
        lock (_gate)
        {
            var snapshot = SyncLocked(project);
            var environmentId = snapshot?.Runs.FirstOrDefault(item => releases.Contains(item.ReleaseId))?.EnvironmentId;
            var environment = snapshot?.Environments.FirstOrDefault(item => item.Id == environmentId);
            if (snapshot is null || environment is null) return DeployOutcome<Deployment?>.Ok(null);
            if (TargetBusy(snapshot, environment.Id))
                return DeployOutcome<Deployment?>.Conflict($"Wait until the active deployment in {environment.Name} has finished.", WaitForTarget);
            if (CurrentIn(project, snapshot, environment.Id) is not { } current || !releases.Contains(current.Id))
                return DeployOutcome<Deployment?>.Ok(null);
            var now = _clock.GetUtcNow().UtcDateTime;
            if (snapshot.Runs.LastOrDefault(item => item.EnvironmentId == environment.Id && item.Tenant is null) is
                { Trigger: DeploymentTriggers.Rollback, RequestedBy: QuickActor, State: DeploymentStates.Failed or DeploymentStates.Cancelled } failed
                && now - (failed.FinishedAtUtc ?? failed.CreatedAtUtc) < RetryTakeBackAfter)
                return DeployOutcome<Deployment?>.Conflict("The last rollback failed. Studio tries again later.", WaitForTarget);
            if (!snapshot.Records.TryGetValue(previousReleaseId, out var previous))
                return DeployOutcome<Deployment?>.Conflict($"Release '{previousReleaseId}' no longer exists.");
            var started = Start(project, snapshot, previous, environment, DeployIntent.Rollback, false,
                new DeployActor(QuickActor, false), takesBackQuickChange: true);
            if (started.Value is { } run)
                _store.AppendAudit(project, [new(now, QuickActor, "quick-change-taken-back", current.Id, run.Id, environment.Id, reason)]);
            return new(started.Kind, started.Value, started.Error, started.Reason);
        }
    }

    /// <summary>The release the Beta runs after a healthy deploy, and when that deploy finished; null without one (AGT-5571).</summary>
    internal (Release Release, DateTime AtUtc)? HealthyBeta(string project)
    {
        lock (_gate)
        {
            if (SyncLocked(project) is not { } snapshot
                || snapshot.Environments.FirstOrDefault(item => item.Kind == EnvironmentKinds.Staging) is not { } beta) return null;
            // A person can skip a failed health check; such a run counts as deployed, but not as healthy.
            return EnvironmentStatusProjection.LastSucceeded(snapshot.Deployments(project)
                    .Where(item => item.EnvironmentId == beta.Id && item.Tenant is null)) is
                    { InterventionDecision: not "skip", FinishedAtUtc: { } finished } run
                && snapshot.ReleaseById.TryGetValue(run.ReleaseId, out var release) ? (release, finished) : null;
        }
    }

    /// <summary>
    /// AGT-5568: why a deploy of the commit would remove a quick change that is
    /// live in the environment; null when it removes none.
    /// </summary>
    /// <param name="forRead">
    /// For a read request, which starts no Git. While the comparison runs it
    /// answers null; the start of the deploy decides again.
    /// </param>
    internal string? QuickChangesMissing(string project, string environmentKind, string commit, bool forRead = false)
    {
        var target = environmentKind switch
        {
            EnvironmentKinds.Staging => QuickMarkTargets.Beta,
            EnvironmentKinds.Production => QuickMarkTargets.Master,
            _ => null,
        };
        if (target is null || _missingQuickChanges is null) return null;
        var name = ResolveDeploySettingsProject(project) ?? project;
        IReadOnlyList<string>? missing;
        if (!forRead) missing = _missingQuickChanges.Read(name, target, commit);
        else if (_missingQuickChanges.Published(name, target, commit) is { } answer) missing = answer.Missing;
        else return null;
        return missing is null ? MissingQuickChanges.Unreadable(target, commit)
            : missing.Count == 0 ? null : MissingQuickChanges.Message(target, commit, missing);
    }

    private string? SwitchRefusal(string project, string target)
        => QuickReleasePolicy.SwitchRefusal(SettingsFor(project), Declared(project, target), target);

    /// <summary>Whether the project declares a Beta. It reads the published declarations, never Git.</summary>
    internal bool DeclaresBeta(string project) => Declared(project, QuickMarkTargets.Beta) is not null;

    /// <summary>The declared environment of the target; null without one and while the declarations cannot be read.</summary>
    private EnvironmentDeclaration? Declared(string project, string target)
    {
        try { return OfTarget(_environments.DeclarationsWithoutGit(project), target); }
        catch (JsonException exception)
        {
            SilentCatch.Note(exception, "Quick change: the environment declarations are unreadable, so no Beta or Master counts as declared");
            return null;
        }
    }

    private static EnvironmentDeclaration? OfTarget(IReadOnlyList<EnvironmentDeclaration>? declarations, string target)
        => declarations?.FirstOrDefault(item => item.Kind == QuickReleasePolicy.DeclarationKind(target));

    private static string Busy(string target)
        => $"Wait until the active deployment in {QuickReleasePolicy.NameOf(target)} has finished.";

    private static bool TargetBusy(Snapshot snapshot, string environmentId)
        => HostBusy(snapshot, environmentId) || snapshot.Runs.Any(item => item.EnvironmentId == environmentId
            && item.Tenant is null && item.State == DeploymentStates.WaitingForIntervention);

    private static Release? CurrentIn(string project, Snapshot snapshot, string environmentId)
        => EnvironmentStatusProjection.CurrentRelease(snapshot.Deployments(project)
            .Where(item => item.EnvironmentId == environmentId && item.Tenant is null), snapshot.ReleaseById);
}
