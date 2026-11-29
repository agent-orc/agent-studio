using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Pipeline;

/// <summary>Queues T3 on the same durable authority that gate workers claim.</summary>
public sealed class PostMergeGateScheduler(IBatchGateSubjectAuthority gates, PostMergeRunStore store,
    ProjectRegistry projects, ProjectSettingsService settings, TimeProvider clock, GateCapacitySettings? capacity = null)
{
    private readonly SemaphoreSlim _queue = new(1);

    public async Task<PostMergePlacement> PlaceAsync(ProjectRecord project, string tip,
        PostMergeGateWork work, CancellationToken ct)
    {
        await _queue.WaitAsync(ct);
        try
        {
            var requested = new PostMergeVerification(tip, work.Kind);
            var state = store.RequireVerification(project.Id, requested);
            var hosts = await gates.PostMergeHostsAsync(ct);
            if (state.NightlyRequiredTipSha is not null && store.ReadGateCreation(project.Id) is { } creation)
            {
                await CreateAndTrackAsync(project.Id, creation, ct);
                state = store.Read(project.Id);
            }
            var status = state.GateSubjectId is { } subjectId
                ? await gates.GetAsync(subjectId, ct) : null;
            state = PreserveGateVerification(project.Id, state, status, tip);
            var required = requested.IncludeNightly(state.NightlyRequiredTipSha);
            if (state.GateSubjectId is { } existing)
            {
                if (status is not null && !GateStates.IsTerminal(status.Phase))
                {
                    var covered = status.Subject.Plan.PostMerge is { } descriptor
                        && required.IsCoveredBy(new(status.Subject.ExpectedSha, descriptor.Kind));
                    if (hosts.Gate && covered)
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
            if (!hosts.Gate) return new("run", "no connected gate host");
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

    private PostMergeProjectState PreserveGateVerification(string projectId, PostMergeProjectState state,
        GateStatus? status, string? latestTip)
    {
        // A subject queued before the nightly requirement was introduced still owns that work.
        if (state.NightlyRequiredTipSha is null && status?.Subject.Plan.PostMerge is { } work)
        {
            var verification = new PostMergeVerification(status.Subject.ExpectedSha, work.Kind);
            if (verification.NightlyTipSha is not null
                && !state.Runs.Any(run => run.Id == status.Subject.SubjectId && verification.IsMeasuredBy(run)))
                return store.RequireVerification(projectId, verification with { TipSha = latestTip ?? verification.TipSha });
        }
        return state;
    }

    /// <summary>Reconciles gate placement when the discovery host is idle or offline.</summary>
    public async Task MaintainAsync(CancellationToken ct)
    {
        var hosts = await gates.PostMergeHostsAsync(ct);
        foreach (var project in projects.List().Where(project => !project.Archived))
        {
            var guard = store.ClaimLock(project.Id);
            await guard.WaitAsync(ct);
            try
            {
                if (store.ReadGrant(project.Id)?.Lease.ExpiresAtUtc > clock.GetUtcNow()) continue;
                var state = store.Read(project.Id);
                if (state.GateSubjectId is { } subjectId)
                {
                    var status = await gates.GetAsync(subjectId, ct);
                    state = PreserveGateVerification(project.Id, state, status, state.PendingWindow?.TipSha);
                    if (status is null || GateStates.IsTerminal(status.Phase))
                    {
                        store.EndGateRun(project.Id, subjectId, clock.GetUtcNow(), "gate ended without a completed measurement");
                        store.SetGateSubject(project.Id, null);
                        state = store.Read(project.Id);
                    }
                }
                if (state.PendingWindow is null && state.NightlyRequiredTipSha is null) continue;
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
                else if (hosts.Gate)
                {
                    var tip = state.NightlyRequiredTipSha;
                    if (tip is null && state.PendingWindow is { } window
                        && MonolithTransitionAdapter.PostMergeDeadlineReached(window.OpenedAtUtc,
                            window.WindowMinutes, clock.GetUtcNow()))
                        tip = window.TipSha;
                    if (tip is null) continue;
                    var branch = settings.Get(project.DisplayName).IntegrationBranch;
                    await PlaceAsync(project, tip,
                        new(project.DisplayName, string.IsNullOrWhiteSpace(branch) ? "develop" : branch, "window"), ct);
                }
            }
            finally { guard.Release(); }
        }
    }
}
