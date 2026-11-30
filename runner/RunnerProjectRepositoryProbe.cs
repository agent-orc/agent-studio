using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Reports real origin read and write evidence from the execution host.</summary>
public sealed class RunnerProjectRepositoryProbe(
    RunnerOptions options, TaskServerClient client, IRepositoryGitProof git, Action<string> log)
{
    // A review host holds read tokens, so its write proof fails by design. It must
    // not fetch each private repository again every minute because of that.
    private static readonly TimeSpan ReadOnlyHostProbeInterval = TimeSpan.FromMinutes(30);
    private readonly Dictionary<string, DateTime> _lastReadOnlyProbe = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ProjectRepositoryDto Registration, ProjectRepositoryProbeDto Receipt, string? Commit)>
        _placementProofs = new(StringComparer.Ordinal);

    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    public Task PollAsync(CancellationToken shutdown) => PollAsync(null, shutdown);

    internal async Task PollAsync(RunnerHostPlacementPublisher? placement, CancellationToken shutdown)
    {
        // A monolith maps neither the project repository status nor the probe report.
        var absence = new FeatureRouteAbsence("repository origin probe", log);
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(placement, shutdown);
                absence.RecordAnswered();
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
            catch (Exception exception) when (absence.TryRecordAbsent(exception)) { }
            catch (Exception exception)
            {
                // Git and HTTP failures can contain credential-bearing remote text.
                log($"repository origin probe deferred type={exception.GetType().Name}");
            }
            try { await Task.Delay(absence.NextDelay(PollInterval), shutdown); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
        }
    }

    public Task RunOnceAsync(CancellationToken ct) => RunOnceAsync(null, ct);

    internal async Task RunOnceAsync(
        RunnerHostPlacementPublisher? placement, CancellationToken ct, TimeProvider? clock = null)
    {
        var time = clock ?? TimeProvider.System;
        var projects = await client.ListProjectsAsync(ct);
        var repositories = new List<string>();
        var warm = new List<(string ProjectId, DateTime ObservedAt)>();
        foreach (var project in projects.OrderBy(project => project.ProjectId, StringComparer.Ordinal))
        {
            try
            {
                var status = await client.GetProjectRepositoryAsync(project.ProjectId, ct);
                if (status is null || string.IsNullOrWhiteSpace(status.Registration.RepositoryUrl))
                {
                    _placementProofs.Remove(project.ProjectId);
                    continue;
                }
                await ProbeProjectAsync(status, placement is not null, time, ct);
                if (placement is null || repositories.Count == 256
                    || !_placementProofs.TryGetValue(project.ProjectId, out var verified)
                    || !Fresh(verified.Receipt, time.GetUtcNow().UtcDateTime)) continue;

                repositories.Add(project.ProjectId);
                if (verified.Commit is { Length: > 0 } commit)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    if (await GitWorkspace.IsProjectCacheWarmAsync(options, project.ProjectId,
                        verified.Registration.RepositoryUrl, verified.Registration.IntegrationRef,
                        commit, deadline.Token))
                        warm.Add((project.ProjectId, verified.Receipt.ObservedAt));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                // Git and HTTP failures can contain credential-bearing remote text.
                log($"repository origin probe deferred projectId={project.ProjectId} type={exception.GetType().Name}");
            }
        }
        if (placement is not null)
        {
            var visible = projects.Select(project => project.ProjectId).ToHashSet(StringComparer.Ordinal);
            foreach (var removed in _placementProofs.Keys.Where(id => !visible.Contains(id)).ToArray())
                _placementProofs.Remove(removed);
            await placement.PublishAsync(repositories, warm, time, ct);
        }
    }

    private static bool Fresh(ProjectRepositoryProbeDto probe, DateTime now)
        => probe.Admitted && now - probe.ObservedAt < HostPlacementProtocol.RepositoryProofLifetime;

    private async Task ProbeProjectAsync(
        ProjectRepositoryStatusDto status, bool observePlacement, TimeProvider clock, CancellationToken ct)
    {
        var projectId = status.Registration.ProjectId;
        var now = clock.GetUtcNow().UtcDateTime;
        var last = status.Probes.FirstOrDefault(probe => probe.RunnerId == options.RunnerId);
        if (last is not null && Fresh(last, now) && (!observePlacement
            || (_placementProofs.TryGetValue(projectId, out var previous)
                && previous.Registration == status.Registration && previous.Receipt == last)))
            return;
        _placementProofs.Remove(projectId);
        if (options.Role == "review")
        {
            if (_lastReadOnlyProbe.TryGetValue(projectId, out var lastReadOnly)
                && now - lastReadOnly < ReadOnlyHostProbeInterval)
                return;
            _lastReadOnlyProbe[projectId] = now;
        }
        var origin = status.Registration.RepositoryUrl;
        var keyPath = RunnerFirstRunGitCredentials.Key(options.StateDir, origin);
        var helperPath = keyPath is null
            ? RunnerFirstRunGitCredentials.Helper(options.StateDir, origin) : null;
        IRepositoryGitProof? firstRunGit = keyPath is null && helperPath is null ? null
            : new PlatformRepositoryGitProof(_ => keyPath, options.StateDir,
                credentialHelperForGeneration: _ => helperPath);
        RepositoryAccessProof proof;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            proof = await (firstRunGit ?? git).ProveAsync(
                new RepositoryAccessBinding("workspace", origin, RequiresPush: true,
                    Ref: observePlacement ? status.Registration.IntegrationRef : null),
                firstRunGit is null ? null : "first-run",
                deadline.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            log($"repository origin probe deferred projectId={projectId} type={exception.GetType().Name}");
            proof = new RepositoryAccessProof("workspace", origin, false, false, true,
                "probe-failed");
        }
        var receipt = await client.ReportProjectRepositoryProbeAsync(options.RunnerId, projectId,
            new ProjectRepositoryProbeRequest(origin, origin,
                proof.FetchVerified, proof.PushVerified, UsedFallbackRemote: false,
                Detail: proof.Status, InstanceId: observePlacement ? client.RunnerInstanceId : null), ct);
        if (observePlacement && receipt.Admitted && receipt.InstanceId == client.RunnerInstanceId)
            _placementProofs[projectId] = (status.Registration, receipt, proof.CommitSha);
    }
}
