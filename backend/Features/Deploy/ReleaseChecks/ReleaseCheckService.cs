using System.Text.Json;

namespace AgentStudio.Deploy;

internal sealed class ReleaseCheckService(DeployService deploy, IReleaseCheckGate gate, TimeProvider clock,
    ILogger<ReleaseCheckService> logger)
{
    private readonly SemaphoreSlim _running = new(1, 1);

    public async Task<DeployOutcome<ReleaseCheckResult>> RunAsync(string project, string deploymentId, string kind,
        ReleaseCheckRequest request, CancellationToken ct)
    {
        if (kind is not (ReleaseCheckPolicy.LoadTest or ReleaseCheckPolicy.SecurityScan))
            return DeployOutcome<ReleaseCheckResult>.Invalid("Unknown release check.");
        if (!ReleaseCheckPolicy.ValidHostname(request.Hostname))
            return DeployOutcome<ReleaseCheckResult>.Invalid("Supply a hostname without a scheme, port or path.");
        var hostname = request.Hostname.ToLowerInvariant();
        var limits = ReleaseCheckPolicy.Limits(request);
        if (limits is null || kind == ReleaseCheckPolicy.SecurityScan &&
            (request.VirtualUsers is not null || request.RequestsPerSecond is not null || request.DurationSeconds is not null))
            return DeployOutcome<ReleaseCheckResult>.Invalid("Load limits must be positive and at most 25 users, 50 requests per second and 180 seconds, and apply only to load tests.");
        var run = deploy.DeploymentById(project, deploymentId);
        if (run is null) return DeployOutcome<ReleaseCheckResult>.NotFound("Unknown deployment.");
        if (!ReleaseCheckPolicy.OwnsHostname(run.State, run.DeployedHostnames, hostname))
            return DeployOutcome<ReleaseCheckResult>.Forbidden("This deployment did not publish the requested hostname.");
        if (!await _running.WaitAsync(0, ct))
            return DeployOutcome<ReleaseCheckResult>.Conflict("A release check is already running on the gate host.");
        try
        {
            var started = clock.GetUtcNow();
            var image = ReleaseCheckGate.Image(kind);
            ReleaseCheckResult result;
            try
            {
                var output = await gate.RunAsync(kind, hostname, limits, ct);
                var load = kind == ReleaseCheckPolicy.LoadTest ? ReleaseCheckPolicy.ParseLoad(output, limits) : null;
                var scan = kind == ReleaseCheckPolicy.SecurityScan ? ReleaseCheckPolicy.ParseScan(output) : null;
                var passed = load is not null ? ReleaseCheckPolicy.Passes(load) : ReleaseCheckPolicy.Passes(scan!);
                result = new(kind, hostname, passed ? ReleaseCheckPolicy.Passed : ReleaseCheckPolicy.Failed,
                    started, clock.GetUtcNow(), image, load, scan);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or InvalidOperationException or JsonException or KeyNotFoundException
                or FormatException or System.ComponentModel.Win32Exception || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Release check {Kind} for {Deployment} could not complete ({ErrorType})", kind, deploymentId, ex.GetType().Name);
                result = new(kind, hostname, ReleaseCheckPolicy.Error, started, clock.GetUtcNow(), image,
                    Error: "Gate host did not return valid check evidence.");
            }
            return deploy.StoreReleaseCheck(project, deploymentId, result);
        }
        finally { _running.Release(); }
    }
}
