using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>Queues T3 on the same durable authority that gate workers claim.</summary>
public sealed class PostMergeGateScheduler(IBatchGateSubjectAuthority gates, PostMergeRunStore store,
    ProjectRegistry projects, ProjectSettingsService settings, TimeProvider clock, GateCapacitySettings? capacity = null,
    PostMergeIncidentService? incidents = null, IFullCheckPriority? priority = null)
{
    internal const string FreshRunReason = "The live version with open quick changes is less sure than the goal.";

    private readonly SemaphoreSlim _queue = new(1);

    public Task<PostMergePlacement> PlaceAsync(ProjectRecord project, string tip,
        PostMergeGateWork work, CancellationToken ct)
        => PlaceAsync(project, work, new PostMergeVerification(tip, work.Kind), ct);

    private async Task<PostMergePlacement> PlaceAsync(ProjectRecord project, PostMergeGateWork work,
        PostMergeVerification? requested, CancellationToken ct, bool requeue = false)
    {
        await _queue.WaitAsync(ct);
        try
        {
            var state = requested is { } demand
                ? store.RequireVerification(project.Id, demand) : store.Read(project.Id);
            // AGT-5583: a window that is left to a dedicated host is not queued on a gate.
            var asked = store.ReadDedicatedRequest(project.Id);
            var leftToDedicated = MonolithTransitionAdapter.PostMergeLeftToDedicatedHost(asked?.AskedAtUtc, clock.GetUtcNow());
            var gateTakesWindow = !leftToDedicated && (await gates.PostMergeHostsAsync(ct)).Gate;
            if (state.NightlyRequiredTipSha is not null && store.ReadGateCreation(project.Id) is { } creation)
            {
                await CreateAndTrackAsync(project.Id, creation, ct);
                state = store.Read(project.Id);
            }
            var status = state.GateSubjectId is { } subjectId
                ? await gates.GetAsync(subjectId, ct) : null;
            state = store.PreserveGateVerification(project.Id, status?.Subject, requested?.TipSha);
            if (PostMergeVerification.ForPlacement(state, requested, clock.GetUtcNow()) is not { } required)
                return new("closed", "no post-merge verification due");
            var tip = required.TipSha;
            if (state.GateSubjectId is { } existing)
            {
                if (status is not null && !GateStates.IsTerminal(status.Phase))
                {
                    var covered = status.Subject.Plan.PostMerge is { } descriptor
                        && required.IsCoveredBy(new(status.Subject.ExpectedSha, descriptor.Kind));
                    if (gateTakesWindow && covered && !(requeue && status.Phase == GateStates.Queued))
                        return new("gate", status.Phase == GateStates.Queued ? "waiting for gate capacity"
                            : $"gate {status.Phase} on {status.ActiveHost ?? "an assigned host"}", existing);
                    if (!MonolithTransitionAdapter.PostMergeMaySupersede(status.Phase)
                        || !await gates.CancelBeforeTestsAsync(existing, ct))
                        return required.NightlyTipSha is not null && !covered
                            ? new("gate", "nightly verification waiting for active gate work")
                            : new("gate", "post-merge tests already started", existing);
                }
                store.EndGateRun(project.Id, existing, clock.GetUtcNow(), "gate attempt ended before a completed measurement");
                store.SetGateSubject(project.Id, null);
            }
            if (!gateTakesWindow) return new("run", leftToDedicated
                ? PostMergeClaimProtocol.DedicatedHostWait(asked!.HostId) : "no connected gate host");
            var repository = RemoteProjectRepositoryResolver.Resolve(project, work.Branch);
            if (repository is null)
            {
                store.CloseWindow(project.Id, "no repository configured", clock.GetUtcNow());
                return new("closed", "no repository configured");
            }
            work = work with { Kind = required.Kind, GateSlots = capacity?.Current().Slots ?? work.GateSlots };
            var command = new GateCommand("post-merge", "post-merge", [], 21600);
            var plan = new GatePlan("post-build-test-gate", 1, [command], "", 21600,
                [GateCapabilities.PostMerge, CapabilityProtocol.GitFetch, CapabilityProtocol.RepositoryAccess], 32768, "always", PostMerge: work);
            var hash = GateRules.PlanHash(plan);
            var source = $"post-merge:{project.Id}:{work.Kind}:{tip}:{Guid.NewGuid():N}";
            var request = new CreateGateSubjectRequest(project.Id, source, repository.RepositoryId,
                repository.RepositoryUrl, tip, tip, null, null, hash, hash, "1", hash,
                plan, clock.GetUtcNow().UtcDateTime.AddHours(24), MaxAttempts: 2, Kind: GateSubjectKinds.PostMerge);
            // An uncertain create must replay the same immutable request after restart.
            if (required.NightlyTipSha is not null)
                store.BeginGateCreation(project.Id, request);
            var queuedId = await CreateAndTrackAsync(project.Id, request, ct);
            return new("gate", "waiting for gate capacity", queuedId);
        }
        finally { _queue.Release(); }
    }

    private async Task<string> CreateAndTrackAsync(string projectId, CreateGateSubjectRequest request, CancellationToken ct)
    {
        var queued = await gates.CreateAsync(request, ct);
        store.SetGateSubject(projectId, queued.Subject.SubjectId);
        return queued.Subject.SubjectId;
    }

    /// <summary>Reconciles gate placement when the discovery host is idle or offline.</summary>
    public async Task MaintainAsync(CancellationToken ct)
    {
        var hosts = await gates.PostMergeHostsAsync(ct);
        var first = projects.List().Where(project => !project.Archived && priority?.ComesFirst(project.DisplayName) == true)
            .Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
        var firstQueuedAt = await LastQueuedAsync(first, ct);
        foreach (var project in projects.List().Where(project => !project.Archived))
        {
            var requeue = false;
            var guard = store.ClaimLock(project.Id);
            await guard.WaitAsync(ct);
            try
            {
                incidents?.ReconcileEnvelopeLineStop(project);
                incidents?.CloseCompletedReviewIncidents(project);
                incidents?.RecordMissedFaults(project);
                var held = incidents?.RecordQuarantineChecks(project);
                if (store.ReadGrant(project.Id)?.Lease.ExpiresAtUtc > clock.GetUtcNow()) continue;
                var state = store.Read(project.Id);
                if (state.GateSubjectId is { } subjectId)
                {
                    var status = await gates.GetAsync(subjectId, ct);
                    state = store.PreserveGateVerification(project.Id, status?.Subject);
                    if (status is null || GateStates.IsTerminal(status.Phase))
                    {
                        store.EndGateRun(project.Id, subjectId, clock.GetUtcNow(), "gate ended without a completed measurement");
                        store.SetGateSubject(project.Id, null);
                        state = store.Read(project.Id);
                    }
                    else requeue = !first.Contains(project.Id) && status.Phase == GateStates.Queued
                        && status.Subject.CreatedAt < firstQueuedAt;
                }
                if (first.Contains(project.Id) && LacksFullCheck(state)
                    && TestingStrategies.ExpectsPostMergeRuns(TestingStrategies.Resolve(settings.Get(project.DisplayName))))
                    state = store.RequestFreshRun(project.Id, "Studio", FreshRunReason, clock.GetUtcNow());
                if (held is { Facts.Count: > 0 })
                    state = incidents!.RequestQuarantineCheck(project, held,
                        TestingStrategies.ExpectsPostMergeRuns(TestingStrategies.Resolve(settings.Get(project.DisplayName)))) ?? state;
                if (state.PendingWindow is null && state.NightlyRequiredTipSha is null && state.FreshRun is null) continue;
                var reason = !hosts.Gate && !hosts.Coding ? "no connected execution host"
                    : RemoteProjectRepositoryResolver.ResolveRepositoryUrl(project) is null ? "no repository configured"
                    : !TestingStrategies.ExpectsPostMergeRuns(TestingStrategies.Resolve(settings.Get(project.DisplayName)))
                        ? "project no longer uses post-merge verification" : null;
                if (reason is not null)
                {
                    if (state.PendingWindow is null) continue;
                    if (state.GateSubjectId is { } id && !await gates.CancelBeforeTestsAsync(id, ct)) continue;
                    store.CloseWindow(project.Id, reason, clock.GetUtcNow());
                }
                else if (hosts.Gate
                    && !MonolithTransitionAdapter.PostMergeLeftToDedicatedHost(store.ReadDedicatedRequest(project.Id)?.AskedAtUtc, clock.GetUtcNow())
                    && PostMergeVerification.ForPlacement(state, requested: null, clock.GetUtcNow()) is not null)
                {
                    var branch = settings.Get(project.DisplayName).IntegrationBranch;
                    await PlaceAsync(project,
                        new(project.DisplayName, string.IsNullOrWhiteSpace(branch) ? "develop" : branch, "window"),
                        requested: null, ct, requeue);
                }
            }
            finally { guard.Release(); }
        }
    }

    /// <summary>
    /// AGT-5585: when the last waiting check of the projects that come first was
    /// queued. Gate hosts take the oldest one, so an older check of another
    /// project that still waits is queued again behind it.
    /// </summary>
    private async Task<DateTime?> LastQueuedAsync(IReadOnlySet<string> projectIds, CancellationToken ct)
    {
        DateTime? last = null;
        foreach (var id in projectIds)
            if (store.Read(id).GateSubjectId is { } subjectId && await gates.GetAsync(subjectId, ct) is { Phase: GateStates.Queued } status
                && !(status.Subject.CreatedAt <= last)) last = status.Subject.CreatedAt;
        return last;
    }

    /// <summary>
    /// The last merge window left out a suite and no full check started since. A
    /// full check that gave no result counts, so one window asks for one check only.
    /// </summary>
    private static bool LacksFullCheck(PostMergeProjectState state)
        => state is { PendingWindow: null, NightlyRequiredTipSha: null, FreshRun: null, ActiveRun: null, GateSubjectId: null }
            && state.Runs.LastOrDefault(run => run is { Kind: "window", Status: "green" or "red" }) is { } window
            && !state.Runs.Any(run => run.Status is not "skipped" && run.StartedAtUtc >= window.StartedAtUtc && FaultRatePolicy.IsFull(run));
}
