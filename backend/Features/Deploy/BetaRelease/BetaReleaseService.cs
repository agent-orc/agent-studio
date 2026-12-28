using System.Collections.Concurrent;
using AgentStudio.DecisionRecords;
using AgentStudio.Git;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;

namespace AgentStudio.Deploy;

/// <param name="Status"><c>asked</c>, <c>release</c>, <c>wait</c>, or <c>owner</c> when the release manager gave no answer.</param>
public sealed record BetaReleaseDecisionView(string Id, string Status, string? Reason, string? DecidedBy, DateTime AtUtc);

/// <summary>The Beta release as the deploy area shows it (AGT-5572).</summary>
/// <param name="State"><c>ready</c>, <c>not-ready</c>, <c>releasing</c> or <c>in-master</c>.</param>
/// <param name="Note">Why the release manager is not asked; null when the release manager releases.</param>
public sealed record BetaReleaseView(string BetaName, string MasterName, string? ReleaseId, string? Version, string? Commit,
    string State, IReadOnlyList<BetaReleaseCondition> Missing, bool Held, string ReleaseBy, string? Note,
    BetaReleaseDecisionView? Decision)
{
    /// <summary>The caller may release this version now.</summary>
    public bool CanRelease { get; init; }
    /// <summary>The caller may set and remove the hold.</summary>
    public bool CanHold { get; init; }
}

/// <summary>
/// AGT-5572: asks the release manager once for each ready Beta version and
/// releases it after the answer. The decision record is the durable question
/// and answer; the Production deploy goes through <see cref="DeployService"/>.
/// </summary>
internal sealed class BetaReleaseService(DeployService deploy, ProjectRegistry projects, InstanceDeployService instance,
    FullCheckEvidence checks, GitService git, ProjectSettingsService projectSettings, DeploySecretReadiness secrets,
    StudioDecisionStore records, TeamDecisionCoordinator coordinator, TeamDefinitionReader teams,
    TeamMemberActivationStore activations, ReleaseVerdictRunner runner, IUserDisplayNames users, TimeProvider clock,
    ILogger<BetaReleaseService> logger)
{
    internal const string GroundsKind = "beta-release-grounds";
    private const string OwnerOnly = "Deployment approval requires the Owner.";
    private const string PersonReason = "Released in the deploy area";
    private static readonly StudioDecisionOption[] Options =
        [new(BetaReleasePolicy.Release, "Release to Master"), new(BetaReleasePolicy.Wait, "Wait")];

    /// <summary>The last reading per project. Read routes use it, so they start no Git process and no evidence scan.</summary>
    private readonly ConcurrentDictionary<string, BetaReleaseReading> _readings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _audited = new(StringComparer.Ordinal);

    internal ProjectRecord? Find(string project) => projects.FindByIdOrDisplayName(project) ?? projects.FindByShortCode(project);

    /// <summary>Null when the project has no Beta and Master, or is the Studio installation itself.</summary>
    internal BetaReleaseView? View(ProjectRecord project, DeployActor actor)
    {
        if (!Applies(project) || deploy.ReadBetaRelease(project.DisplayName, reconcile: false) is not { } state) return null;
        var reading = _readings.GetValueOrDefault(project.Id);
        var missing = state.InMaster || state.Releasing ? [] : BetaReleasePolicy.Missing(state, reading);
        var ready = !state.InMaster && !state.Releasing && missing.Count == 0;
        var owner = IsOwner(actor);
        return new(state.Beta.Name, state.Master.Name, state.Live?.Id, state.Live?.Version, state.Live?.CommitSha,
            state.InMaster ? "in-master" : state.Releasing ? "releasing" : ready ? "ready" : "not-ready", missing,
            state.Settings.HoldAutomatic, state.Settings.BetaReleaseBy,
            // Before the first reading the grant is unknown, so nothing is said about it.
            BetaReleasePolicy.NotAsked(state.Settings, reading?.Granted ?? true),
            state.Live is { } live ? DecisionView(project, Record(project, live.Id)) : null)
        {
            CanRelease = ready && owner && !state.Settings.HoldAutomatic, CanHold = owner,
        };
    }

    /// <summary>The button "Release to Master": a person with the existing approval right releases the ready version.</summary>
    internal async Task<DeployOutcome<Deployment>> ReleaseAsync(ProjectRecord project, string releaseId, DeployActor actor,
        CancellationToken ct)
    {
        if (!IsOwner(actor)) return DeployOutcome<Deployment>.Forbidden(OwnerOnly);
        if (!Applies(project) || deploy.ReadBetaRelease(project.DisplayName, reconcile: true) is not { } state)
            return DeployOutcome<Deployment>.NotFound($"Project '{project.DisplayName}' declares no Beta and Master.");
        if (state.Settings.HoldAutomatic) return DeployOutcome<Deployment>.Conflict(BetaReleasePolicy.OnHold);
        if (state.Live is not { } live || live.Id != releaseId)
            return DeployOutcome<Deployment>.Conflict(BetaReleasePolicy.BetaChanged);
        if (state.InMaster || state.Releasing) return DeployOutcome<Deployment>.Conflict(BetaReleasePolicy.AlreadyReleased);
        var reading = await ReadAsync(project, state, live, ct);
        if (BetaReleasePolicy.Missing(state, reading) is { Count: > 0 } missing)
            return DeployOutcome<Deployment>.Conflict(string.Join(" ", missing.Select(item => item.Text)));
        var name = users.DisplayNameOf(actor.Id);
        return deploy.ReleaseBeta(project.DisplayName, live.Id, actor, null,
            BetaReleasePolicy.Audit(Now, actor.Id, live.Id, live.Version, BetaReleasePolicy.Release, PersonReason,
                BetaReleasePolicy.EvidenceText(live.CommitSha, BetaReleasePolicy.CheckTexts(reading.Checks)),
                $"Owner {name ?? actor.Id}"));
    }

    /// <summary>One round over all projects. One project that fails does not stop the others.</summary>
    internal async Task AdvanceAsync(CancellationToken ct)
    {
        foreach (var project in projects.List().Where(item => !item.Archived && Applies(item)))
        {
            ct.ThrowIfCancellationRequested();
            try { await AdvanceAsync(project, ct); }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Beta release round failed for {ProjectId}; the next round tries again", project.Id);
            }
        }
    }

    private async Task AdvanceAsync(ProjectRecord project, CancellationToken ct)
    {
        var name = project.DisplayName;
        if (deploy.DeploySettings(name) is { HoldAutomatic: true }) deploy.StopHeldBetaRelease(name);
        // The second pass reads everything again after the answer, directly before the deploy.
        for (var asked = false; ; asked = true)
        {
            var state = deploy.ReadBetaRelease(name, reconcile: true);
            if (state?.Live is not { } live)
            {
                _readings.TryRemove(project.Id, out _);
                return;
            }
            var record = Record(project, live.Id);
            if (record is not null) Audit(project, live, record);
            if (state.InMaster || state.Releasing) return;
            var reading = await ReadAsync(project, state, live, ct);
            if (BetaReleasePolicy.Missing(state, reading).Count > 0 || state.Settings.HoldAutomatic || state.Attempted) return;
            // The Owner's own answer to a question needs no grant of the release manager.
            var byOwner = record?.Status == StudioDecisionStatuses.Overridden;
            if (BetaReleasePolicy.NotAsked(state.Settings, reading.Granted || byOwner) is not null) return;
            if (record is null || !Answered(record))
            {
                if (asked) return;
                await AskAsync(project, live, reading, ct);
                continue;
            }
            if (record.Choice != BetaReleasePolicy.Release) return;
            var decider = byOwner && Owner(record) is { } owner ? owner : BetaReleasePolicy.Actor;
            var started = deploy.ReleaseBeta(name, live.Id, new DeployActor(decider, true, BetaReleasePolicy.ApprovalRole),
                record.Id, null);
            if (started.Kind == DeployOutcomeKind.Ok)
                logger.LogInformation("beta-release project={ProjectId} release={ReleaseId} decision={DecisionId}", project.Id, live.Id, record.Id);
            else
                logger.LogWarning("Beta release of {ProjectId} did not start: {Reason}", project.Id, started.Error);
            return;
        }
    }

    private async Task AskAsync(ProjectRecord project, Release live, BetaReleaseReading reading, CancellationToken ct)
    {
        var grounds = new BetaReleaseGrounds(project.DisplayName, live.Id, live.Version, live.CommitSha, live.ArtifactDigests,
            live.CardKeys, BetaReleasePolicy.CheckTexts(reading.Checks));
        var id = records.Create(Source(project, live.Id), project.Id, $"Release version {live.Version} from Beta to Master?",
            Options, new() { CardKeys = live.CardKeys },
            new(GroundsKind, Now, StudioDecisionStatuses.Open, null, $"Version {live.Version} is healthy in the Beta. "
                + $"Evidence: {BetaReleasePolicy.EvidenceText(live.CommitSha, grounds.Checks)}.", [])
            { BetaRelease = grounds })!;
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var request = new TeamDecisionRequest(id, scope, TeamDecisionRight.Owner, BetaReleasePolicy.Kind, live.Version,
            live.Id, Options.Select(option => option.Id).ToArray(), grounds, false);
        await coordinator.DecideAsync(request, () => Grant(scope) is { } grant
                ? (TeamDecisionCoordinator.Plan(grant, request.Outcomes), grant.TeamVersion)
                : coordinator.ReadHolderPlan(null, request),
            runner, () => live.Id, effect: null, ct: ct);
    }

    /// <summary>The Owner's published grant for an active release manager; null without one.</summary>
    private TeamResolution? Grant(TeamScope scope)
        => teams.ResolveDecisionHolder(scope, BetaReleasePolicy.Kind) is { } grant
            && grant.Right.Right != TeamDecisionRight.OwnerOnly
            && grant.Warnings.All(issue => !TeamDefinitionValidator.IsError(issue))
            && activations.FindInstance(scope.WorkspaceId, grant.MemberId) is { State: TeamMemberStates.Active } member
            && ReleaseManagerRole.Is(member) ? grant : null;

    private async Task<BetaReleaseReading> ReadAsync(ProjectRecord project, BetaReleaseState state, Release live,
        CancellationToken ct)
    {
        var name = project.DisplayName;
        var facts = await checks.ReadAsync(name, live.CommitSha, ct);
        var gap = await secrets.ApprovalGapAsync(name, deploy.SecretDemandFor(name, live.Id, state.Master.Id), ct);
        return _readings[project.Id] = new(live.Id, OnIntegrationBranch(name, live.CommitSha), facts,
            gap.Select(item => item.Name).ToArray(), Grant(new TeamScope(project.WorkspaceId, project.Id)) is not null);
    }

    private bool? OnIntegrationBranch(string project, string commit)
        => git.ResolveRepoRootForProject(project) is { } repo
            && git.GetBranchTip(repo, git.ResolveIntegrationReadRef(repo, projectSettings.Get(project).IntegrationBranch)) is { } tip
            ? git.TryIsAncestor(repo, commit, tip) : null;

    /// <summary>The audit entry of the answer. The record is durable, so an interrupted round writes it on the next one.</summary>
    private void Audit(ProjectRecord project, Release live, StudioDecisionRecord record)
    {
        if (!Answered(record) || record.Choice is not { } choice || record.Timeline[0].BetaRelease is not { } grounds
            || !_audited.TryAdd($"{record.Id}:{record.Timeline.Count}", 0)) return;
        deploy.AuditBetaDecision(project.DisplayName, BetaReleasePolicy.Audit(record.EffectiveStep.AtUtc,
            Owner(record) ?? BetaReleasePolicy.Actor, live.Id, live.Version, choice, Reason(record) ?? "none given",
            BetaReleasePolicy.EvidenceText(grounds.Commit, grounds.Checks), DecidedBy(project, record) ?? "unknown"));
    }

    private BetaReleaseDecisionView? DecisionView(ProjectRecord project, StudioDecisionRecord? record)
        => record is null ? null : new(record.Id, !Answered(record) ? "asked" : record.Choice ?? "owner", Reason(record),
            DecidedBy(project, record), record.EffectiveStep.AtUtc);

    /// <summary>The flow ended, with an outcome or at the Owner, or the Owner answered.</summary>
    private static bool Answered(StudioDecisionRecord record) => record.Status == StudioDecisionStatuses.Overridden
        || record.Timeline.Any(step => step.TeamDecision?.Role is TeamDecisionCoordinator.Outcome);

    private static string? Reason(StudioDecisionRecord record) => record.Status == StudioDecisionStatuses.Overridden
        ? record.EffectiveStep.Reasons
        : (Verdict(record) ?? record.EffectiveStep).Reasons;

    /// <summary>The verdict the outcome follows; its text is the member's own reason.</summary>
    private static StudioDecisionStep? Verdict(StudioDecisionRecord record) => record.Choice is not { } choice ? null
        : record.Timeline.LastOrDefault(step => step.TeamDecision is not null && step.Choice == choice && step.Deciders.Count > 0
            && step.Deciders[0].Identity == record.EffectiveStep.TeamDecision?.MemberId);

    private static string? Owner(StudioDecisionRecord record) => record.Status == StudioDecisionStatuses.Overridden
        && record.EffectiveStep.Deciders is [{ Identity: var identity }, ..]
            ? identity.StartsWith("human:", StringComparison.Ordinal) ? identity["human:".Length..] : identity : null;

    private string? DecidedBy(ProjectRecord project, StudioDecisionRecord record)
    {
        if (Owner(record) is { } owner) return "Owner " + (users.DisplayNameOf(owner) ?? owner);
        if (record.EffectiveStep.TeamDecision?.MemberId is not { } id) return null;
        var member = activations.FindInstance(project.WorkspaceId, id);
        return $"{member?.Descriptor.Title ?? "Team member"} {member?.DisplayName ?? id}";
    }

    private StudioDecisionRecord? Record(ProjectRecord project, string releaseId)
        => records.FindId(Source(project, releaseId)) is { } id ? records.Read(id) : null;

    private static string Source(ProjectRecord project, string releaseId) => $"{BetaReleasePolicy.Kind}:{project.Id}:{releaseId}";

    /// <summary>The Studio installation releases itself on its own path.</summary>
    private bool Applies(ProjectRecord project) => !instance.IsSource(project.DisplayName) && !instance.IsSource(project.Id);

    private static bool IsOwner(DeployActor actor) => actor is { IsApprover: true, ApprovalRole: "Owner" };

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}

/// <summary>Looks for ready Beta versions and answered releases; the first round after a restart picks up what is open.</summary>
internal sealed class BetaReleaseWorker(BetaReleaseService releases, TaskScannerService scanner,
    ILogger<BetaReleaseWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try { await releases.AdvanceAsync(stoppingToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Beta release round failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
