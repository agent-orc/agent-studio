using System.Text.Json;
using AgentStudio.Projects;

namespace AgentStudio.Deploy;

internal sealed class ReleaseCheckService(DeployService deploy, IReleaseCheckRunner runner,
    IConfiguration configuration, TimeProvider clock, ILogger<ReleaseCheckService> logger)
{
    private readonly SemaphoreSlim _checkGate = new(1, 1);

    internal async Task<DeployOutcome<ReleaseCheckResult>> RunAsync(string project, string deploymentId, string kind,
        ReleaseCheckRequest request, CancellationToken ct, bool waitForSlot = false)
    {
        if (kind is not (ReleaseCheckPolicy.LoadTest or ReleaseCheckPolicy.SecurityScan))
            return DeployOutcome<ReleaseCheckResult>.Invalid("Unknown release check.");
        var limits = ReleaseCheckPolicy.Limits(request);
        if (limits is null || kind == ReleaseCheckPolicy.SecurityScan &&
            (request.VirtualUsers is not null || request.RequestsPerSecond is not null || request.DurationSeconds is not null))
            return DeployOutcome<ReleaseCheckResult>.Invalid("Load limits must be positive and at most 25 users, 50 requests per second and 180 seconds.");
        var run = deploy.DeploymentById(project, deploymentId);
        if (run is null) return DeployOutcome<ReleaseCheckResult>.NotFound("Unknown deployment.");
        var domain = configuration["ReleaseChecks:BaseDomain"];
        var studioHost = configuration["ReleaseChecks:StudioHostname"];
        if (domain is null || studioHost is null || !RunTargetHostingDeclaration.Domain().IsMatch(domain) || !RunTargetHostingDeclaration.Domain().IsMatch(studioHost)
            || !studioHost.EndsWith('.' + domain, StringComparison.Ordinal))
            return DeployOutcome<ReleaseCheckResult>.Conflict("Release check domain settings are invalid.");
        if (!ReleaseCheckPolicy.OwnsHostname(run, request.Hostname, domain, studioHost))
            return DeployOutcome<ReleaseCheckResult>.Forbidden("The hostname is outside this deployment's published routes.");
        if (waitForSlot) await _checkGate.WaitAsync(ct);
        else if (!await _checkGate.WaitAsync(0, ct))
            return DeployOutcome<ReleaseCheckResult>.Conflict("A release check is already running.");
        try
        {
            if (!deploy.IsCurrentReleaseCheckTarget(project, deploymentId, request.Hostname))
                return DeployOutcome<ReleaseCheckResult>.Conflict("The hostname is no longer assigned to this deployed version.");
            var started = clock.GetUtcNow();
            var image = kind == ReleaseCheckPolicy.LoadTest ? GateReleaseCheckRunner.LoadImage : GateReleaseCheckRunner.ScanImage;
            LoadTestEvidence? load = null;
            SecurityScanEvidence? scan = null;
            string? error = null;
            try
            {
                if (kind == ReleaseCheckPolicy.LoadTest)
                    load = ReleaseCheckPolicy.ParseLoad(await runner.LoadAsync(request.Hostname, limits, ct), limits);
                else
                {
                    var report = await runner.ScanAsync(request.Hostname, ct);
                    scan = ReleaseCheckPolicy.ParseScan(report, request.Hostname, null);
                    var probe = await runner.ProbeAsync(request.Hostname, studioHost, domain, ct);
                    scan = scan with { SiblingProbe = probe };
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or JsonException or InvalidOperationException
                or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
            {
                // Tool output can contain credentials or attacker-controlled content. Keep the receipt bounded.
                logger.LogWarning("Release check {Kind} for {DeploymentId} failed ({FailureType})", kind, deploymentId, ex.GetType().Name);
                error = ex is ReleaseCheckHostException ? ex.Message : "The check host could not complete the check or return valid evidence.";
            }
            if (!deploy.IsCurrentReleaseCheckTarget(project, deploymentId, request.Hostname))
                error = "The hostname changed deployment ownership during the check.";
            var passed = error is null && (load is not null ? ReleaseCheckPolicy.Passed(load)
                : scan is not null && ReleaseCheckPolicy.Passed(scan));
            var result = new ReleaseCheckResult(kind, request.Hostname, passed ? "passed" : "failed",
                started, clock.GetUtcNow(), image, load, scan, error,
                kind == ReleaseCheckPolicy.SecurityScan ? GateReleaseCheckRunner.BrowserImage : null);
            deploy.RecordReleaseCheck(project, deploymentId, result);
            logger.LogInformation("Release check {Kind} for {DeploymentId} on {Hostname} completed with {Outcome}",
                kind, deploymentId, request.Hostname, result.Outcome);
            return DeployOutcome<ReleaseCheckResult>.Ok(result);
        }
        finally { _checkGate.Release(); }
    }
}
