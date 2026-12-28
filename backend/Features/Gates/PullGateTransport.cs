using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Gates;

/// <summary>Chooses the outbound worker plane by observed registration health.</summary>
public sealed class ConventionalGateTransport : IRemoteGateTransport
{
    private readonly PullGateStore _store;
    private readonly IRemoteGateTransport _pull;
    private readonly IRemoteGateTransport _ssh;

    public ConventionalGateTransport(PullGateStore store, PullGateTransport pull,
        RemoteGateTransport ssh) : this(store, (IRemoteGateTransport)pull, ssh) { }

    internal ConventionalGateTransport(PullGateStore store, IRemoteGateTransport pull,
        IRemoteGateTransport ssh)
    {
        _store = store;
        _pull = pull;
        _ssh = ssh;
    }

    public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
        IReadOnlyList<string>? changedFiles, BuildProfile? profile, PostStepMode mode,
        TimeSpan timeout, CancellationToken ct)
        => (_store.HasHealthyHost ? _pull : _ssh)
            .RunAsync(request, changedFiles, profile, mode, timeout, ct);
}

/// <summary>Prepares the exact subject locally, then waits for a fenced worker result.</summary>
public sealed class PullGateTransport(PullGateStore store, TimeProvider clock,
    ILogger<PullGateTransport> logger, GateDurationHistory? durations = null) : IRemoteGateTransport
{
    public async Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
        IReadOnlyList<string>? changedFiles, BuildProfile? profile, PostStepMode mode,
        TimeSpan timeout, CancellationToken ct)
    {
        var runId = Guid.NewGuid().ToString("N");
        var local = Path.Combine(Path.GetTempPath(), "agentstudio-pull-gate", runId);
        Directory.CreateDirectory(local);
        var infra = request.InfrastructureTimeout > TimeSpan.Zero
            ? request.InfrastructureTimeout : TimeSpan.FromMinutes(2);
        var queue = request.QueueWaitTimeout ?? timeout + infra;
        var overall = queue + timeout + infra * 4 + TimeSpan.FromMinutes(2);
        if (overall > TimeSpan.FromHours(24))
            throw new InvalidOperationException("Pull gate total budget exceeds 24 hours.");
        var historyKey = request.Project ?? Path.GetFullPath(request.RepositoryPath);
        var budgetKey = GateClassBudgetPolicy.ClassKey(historyKey, request);
        var budgetEstimate = durations?.Estimate(budgetKey);
        var preparationTimer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var (bundle, digest) = await PrepareBundleAsync(request, local, infra, ct);
            var invocation = Invocation(request, runId, digest, infra, changedFiles, profile, mode, timeout, overall,
                budgetEstimate?.Median?.TotalSeconds);
            store.Enqueue(invocation, bundle);
            preparationTimer.Stop();
            var enqueuedAt = clock.GetUtcNow();
            var deadline = clock.GetUtcNow() + overall;
            string? lastProgress = null;
            while (clock.GetUtcNow() < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (store.Response(runId) is { } response)
                {
                    var stages = new Dictionary<string, long>(response.Result.StageDurationsMs)
                    { ["bundlePreparation"] = preparationTimer.ElapsedMilliseconds };
                    if (store.StartedAt(runId) is { } startedAt)
                        stages["dispatchQueueWait"] = Math.Max(0, (long)(startedAt - enqueuedAt).TotalMilliseconds);
                    if (response.WorkerCompletedAtUtc is { } completedAt)
                        stages["verdictHandBack"] = Math.Max(0, (long)(clock.GetUtcNow() - completedAt).TotalMilliseconds);
                    var result = AcceptResponse(response, runId, digest) with { StageDurationsMs = stages };
                    if (result.VerdictSource == GateVerdictSource.Executed && result.Processes.Count > 0)
                    {
                        // The worker reports command wall time plus separately
                        // measured preparation and checkout. Queue and transport
                        // time do not form part of the gate-run estimate.
                        var held = TimeSpan.FromMilliseconds(result.DurationMs
                            + stages.GetValueOrDefault("restore") + stages.GetValueOrDefault("sourceCheckout"));
                        durations?.Record(historyKey, held);
                        durations?.Record(budgetKey, held);
                    }
                    return result;
                }
                var progress = store.Progress(runId);
                if (progress != lastProgress)
                {
                    logger.LogInformation("pull_gate_progress run_id={RunId} progress={Progress}",
                        runId, progress);
                    lastProgress = progress;
                    if (progress?.StartsWith("REMOTE_GATE_ACQUIRED ", StringComparison.Ordinal) == true)
                        request.OnMachineGateAcquired?.Invoke();
                }
                await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
            }
            throw new TimeoutException("Pull gate result deadline expired.");
        }
        finally
        {
            store.Abandon(runId);
            if (Directory.Exists(local)) Directory.Delete(local, recursive: true);
        }
    }

    /// <summary>Packs exactly the requested commit with its history into <paramref name="local"/>.</summary>
    internal static async Task<(string Bundle, string Digest)> PrepareBundleAsync(BuildTestGateRequest request,
        string local, TimeSpan infra, CancellationToken ct)
    {
        var repository = Path.Combine(local, "source.git");
        await RemoteGateProcess.RunAsync("git", ["init", "--bare", "--quiet", repository],
            local, infra, ct);
        await RemoteGateProcess.RunAsync("git",
            ["-C", repository, "fetch", "--no-tags", "--no-recurse-submodules",
                Path.GetFullPath(request.RepositoryPath), request.ExpectedSha!],
            local, RemoteGateTransport.TransferBudget(infra, 1024L * 1024 * 1024), ct);
        await RemoteGateProcess.RunAsync("git",
            ["-C", repository, "update-ref", "refs/heads/gate-subject", request.ExpectedSha!],
            local, infra, ct);
        var bundle = Path.Combine(local, "source.bundle");
        await RemoteGateProcess.RunAsync("git", ["-C", repository, "bundle", "create", bundle,
                "refs/heads/gate-subject"],
            local, RemoteGateTransport.TransferBudget(infra, 1024L * 1024 * 1024), ct);
        if (new FileInfo(bundle).Length > 1024L * 1024 * 1024)
            throw new InvalidDataException("Pull gate bundle exceeds 1 GiB.");
        string digest;
        await using (var input = File.OpenRead(bundle))
            digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
        return (bundle, digest);
    }

    internal static RemoteGateInvocation Invocation(BuildTestGateRequest request, string runId, string digest,
        TimeSpan infra, IReadOnlyList<string>? changedFiles, BuildProfile? profile, PostStepMode mode,
        TimeSpan timeout, TimeSpan overall, double? estimatedSeconds = null)
        => new(RemoteGateInvocation.VersionOf(request), runId, digest,
            request with
            {
                RepositoryPath = "source.git",
                ResourceProject = GateStageContext.ProjectKey(request),
                SubjectRef = "refs/heads/gate-subject",
                WatchPath = null, JobFolderPath = null, ToolchainIdentity = null,
                InfrastructureTimeout = infra, OnMachineGateAcquired = null,
                OnMachineGateWaiting = null, OnMachineGateSlotAcquired = null,
                OnMachineGateSlotWaiting = null,
                OnBatchLaneWaiting = null,
                EstimatedDurationSeconds = estimatedSeconds,
            }, changedFiles, profile, mode, (int)Math.Ceiling(timeout.TotalSeconds),
            (int)Math.Ceiling(overall.TotalSeconds))
        {
            SourceCacheKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                (request.Project ?? Path.GetFullPath(request.RepositoryPath))
            + (request.IntegrationPriority ? "\0integration" : ""))))
        };

    internal static BuildTestGateResult AcceptResponse(RemoteGateResponse response,
        string runId, string digest)
    {
        if (response.Version != 1 || response.RunId != runId || response.BundleSha256 != digest)
            throw new InvalidDataException("Pull gate result has a mismatched bundle identity.");
        return response.Result with
        {
            Executor = response.Result.Executor ?? "pull-gate",
            ServerArtifactRunId = runId,
        };
    }
}
