namespace AgentStudio.Gates;

/// <param name="StartedAt">When Studio began the check; the wait for a gate host counts from here.</param>
public sealed record QuickCheckRequest(string Project, string RepositoryPath, string Commit, DateTimeOffset StartedAt);

public enum QuickCheckEnd
{
    /// <summary>The worker returned a result.</summary>
    Finished,
    NoGateHost,
    HostTooOld,
    HostSilent,
}

/// <param name="Result">Set exactly for <see cref="QuickCheckEnd.Finished"/>.</param>
public sealed record QuickCheckOutcome(QuickCheckEnd End, string? RunId, BuildTestGateResult? Result = null);

/// <summary>
/// AGT-5566: carries the one gate run of a quick change to a gate host, over the
/// pull way when a host asks for work and over SSH otherwise, and brings its
/// output files into <see cref="QuickCheckOutputStore"/>. A run is recorded before
/// a host can start it, so a restarted Studio waits for it and never starts another.
/// </summary>
public sealed class QuickCheckTransport(PullGateStore pull, RemoteGateTransport ssh, QuickCheckOutputStore outputs,
    IConfiguration configuration, TimeProvider clock, ILogger<QuickCheckTransport> logger)
{
    /// <summary>A gate host that restarts may register its old process shortly before the new one.</summary>
    internal static readonly TimeSpan OldHostGrace = TimeSpan.FromSeconds(30);

    /// <summary>Wait, preparation, script and transfer fit into this; a run that takes longer is lost.</summary>
    internal static readonly TimeSpan LongestRun = TimeSpan.FromMinutes(45);

    private static readonly TimeSpan Infrastructure = TimeSpan.FromMinutes(2);

    /// <param name="runId">The run recorded by an earlier process, or null.</param>
    /// <param name="offered">Records the run ID. Called before any host can start the run.</param>
    public async Task<QuickCheckOutcome> RunAsync(QuickCheckRequest request, string? runId, Action<string> offered,
        CancellationToken ct)
    {
        if (runId is not null && outputs.ReadFlight(runId) is { } flight)
            return await RunSshAsync(request, flight, offered, ct).ConfigureAwait(false)
                ?? new(QuickCheckEnd.HostSilent, runId);
        // A recorded run that neither way knows was never offered, so it may still start.
        if (runId is not null && pull.RunState(runId) != PullGateRunState.Unknown)
            return await WaitForPullAsync(request, runId, ct).ConfigureAwait(false);

        while (Waited(request) < QuickCheckRuns.HostWait)
        {
            if (pull.HasHealthyHost) return await OfferPullAsync(request, offered, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(configuration[RemoteGateOptions.PrimarySection + ":SshHost"])
                && await RunSshAsync(request, null, offered, ct).ConfigureAwait(false) is { } outcome)
                return outcome;
            await Task.Delay(TimeSpan.FromSeconds(10), clock, ct).ConfigureAwait(false);
        }
        return new(QuickCheckEnd.NoGateHost, null);
    }

    /// <summary>Lets the gate host remove its copy of a run whose result is stored.</summary>
    public void Release(string runId)
    {
        if (outputs.ReadFlight(runId) is { } flight) ssh.ReleaseHandoffEvidence(flight);
    }

    /// <summary>A full disk here must not look like a silent gate host. The caller asks again and reads the same run.</summary>
    private void Store(string runId, string folder)
    {
        try { outputs.Import(runId, folder); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The output of short check {runId} could not be stored.", exception);
        }
    }

    private TimeSpan Waited(QuickCheckRequest request) => clock.GetUtcNow() - request.StartedAt;

    private BuildTestGateRequest Gate(QuickCheckRequest request)
    {
        var left = QuickCheckRuns.HostWait - Waited(request);
        return new(request.RepositoryPath, request.Commit, QuickCheckRuns.Kind)
        {
            RunKind = QuickCheckRuns.Kind, GateId = QuickCheckRuns.Kind, Project = request.Project,
            InfrastructureTimeout = Infrastructure, DisableVerdictCache = true,
            QueueWaitTimeout = left > TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1),
        };
    }

    /// <summary>Null when the host could not be reached before it had the run, so the caller may ask again.</summary>
    private async Task<QuickCheckOutcome?> RunSshAsync(QuickCheckRequest request, DetachedGateRun? existing,
        Action<string> offered, CancellationToken ct)
    {
        var binding = new DetachedGateBinding((invocation, digest, options, deadline, bytes, transferMs) =>
        {
            var flight = new DetachedGateRun(invocation.RunId, invocation.InstallationId, options.Host, options.Root,
                invocation.BundleSha256, digest, invocation.Request.GateId, invocation.Request.Executor, deadline, bytes, transferMs);
            outputs.SaveFlight(flight);
            offered(flight.RunId);
            return flight;
        }, existing);
        try
        {
            var result = await ssh.RunAsync(Gate(request) with
            {
                DetachedRun = binding,
                OnArtifacts = folder => Store(binding.Flight!.RunId, folder),
            }, null, null, PostStepMode.Fail, QuickCheckRuns.Limit, ct).ConfigureAwait(false);
            return new(QuickCheckEnd.Finished, binding.Flight!.RunId, result);
        }
        catch (GateHostTooOldException exception)
        {
            logger.LogWarning(exception, "quick_check_host_too_old project={Project} commit={Commit}", request.Project, request.Commit);
            return new(QuickCheckEnd.HostTooOld, null);
        }
        catch (Exception exception) when (binding.Flight is not null && exception is GateHostSilentException or InvalidDataException)
        {
            logger.LogWarning(exception, "quick_check_run_lost run_id={RunId}", binding.Flight?.RunId);
            return new(QuickCheckEnd.HostSilent, binding.Flight!.RunId);
        }
        catch (Exception exception) when (binding.Flight is null
            && exception is IOException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning(exception, "quick_check_host_unreachable project={Project} commit={Commit}", request.Project, request.Commit);
            return null;
        }
    }

    private async Task<QuickCheckOutcome> OfferPullAsync(QuickCheckRequest request, Action<string> offered, CancellationToken ct)
    {
        var runId = Guid.NewGuid().ToString("N");
        var local = Path.Combine(Path.GetTempPath(), "agentstudio-pull-gate", runId);
        Directory.CreateDirectory(local);
        try
        {
            var gate = Gate(request);
            var (bundle, digest) = await PullGateTransport.PrepareBundleAsync(gate, local, Infrastructure, ct).ConfigureAwait(false);
            offered(runId);
            pull.Enqueue(PullGateTransport.Invocation(gate, runId, digest, Infrastructure, null, null, PostStepMode.Fail,
                QuickCheckRuns.Limit, LongestRun), bundle);
        }
        finally { Directory.Delete(local, recursive: true); }
        return await WaitForPullAsync(request, runId, ct).ConfigureAwait(false);
    }

    private async Task<QuickCheckOutcome> WaitForPullAsync(QuickCheckRequest request, string runId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            switch (pull.RunState(runId))
            {
                case PullGateRunState.Completed:
                    var response = pull.Response(runId)!;
                    pull.ReadArtifacts(runId, folder => Store(runId, folder));
                    return new(QuickCheckEnd.Finished, runId,
                        PullGateTransport.AcceptResponse(response, runId, response.BundleSha256));
                case PullGateRunState.Queued when Waited(request) >= OldHostGrace && pull.OnlyOldHosts():
                    if (pull.TryWithdraw(runId)) return new(QuickCheckEnd.HostTooOld, runId);
                    break;
                case PullGateRunState.Queued when Waited(request) >= QuickCheckRuns.HostWait:
                    if (pull.TryWithdraw(runId)) return new(QuickCheckEnd.NoGateHost, runId);
                    break;
                case PullGateRunState.HostSilent or PullGateRunState.Withdrawn or PullGateRunState.Unknown:
                case PullGateRunState.Running when Waited(request) >= LongestRun:
                    pull.Abandon(runId);
                    return new(QuickCheckEnd.HostSilent, runId);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct).ConfigureAwait(false);
        }
    }
}
