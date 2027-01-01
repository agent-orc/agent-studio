using AgentStudio.Projects;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Benchmarks;

/// <summary>One project-scoped application credential for all declared benchmark environments.</summary>
internal sealed class BenchUsageReader(BenchRunStore runs, AccessSecurityStore security, ISecretProvider provider,
    ProjectSecretBindings bindings, ProjectRegistry projects, ProjectEnvironmentService environments,
    ILogger<BenchUsageReader> logger)
{
    internal const string SecretName = "STUDIO_USAGE_TOKEN";
    private static readonly SecretActor Actor = SecretActor.ServiceAccount("benchmark-harness");
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static SecretReference Source(BenchRun run) => new(SecretScope.Workspace,
        SecretAccessPolicy.BenchUsageReaderPrefix + run.Id.ToString("N"));

    // Setup has already journaled the sponsor and run ID. The token ID is the run ID,
    // so interrupted setup can revoke it even if the secret was never stored.
    internal async Task IssueAsync(BenchRun run, CancellationToken ct)
    {
        try
        {
            var (_, secret) = security.CreateUsageReaderToken(run.ProjectId!, run.ProjectName,
                run.StartedAt!.Value.AddHours(run.TimeLimitHours).AddDays(7).UtcDateTime, run.UsageReaderSponsorId, run.Id);
            var source = Source(run);
            await provider.PutAsync(source.Scope, source.Name, secret, Actor, ct);
            logger.LogInformation("Issued benchmark usage reader for {RunId}", run.Id);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Benchmark usage reader setup failed for {RunId} ({FailureType})", run.Id, error.GetType().Name);
            throw new SecurityOperationException(503, "bench-usage-reader-setup-failed", "Studio could not prepare the benchmark usage reader.");
        }
    }

    internal void RevokeSetup(BenchRun run)
    {
        if (run.UsageReaderSponsorId is not null) security.RevokeUsageReaderToken(run.Id.ToString("N"));
    }

    internal async Task EnsureAsync(DeployJob job, CancellationToken ct)
    {
        if (!job.SecretRefs.Contains(SecretName, StringComparer.Ordinal) || job.Hosting is null || job.IsStop
            || runs.FindByProject(job.Project) is not { UsageReaderSponsorId: { } sponsor, ProjectId: { } project } run
            || projects.FindById(project) is not { Archived: false } registered
            || !string.Equals(registered.DisplayName, job.Project, StringComparison.OrdinalIgnoreCase)
            || !BenchPhasePolicy.IsRunHostname(run, job.EnvironmentKind, job.Hosting.Domains)) return;

        await _gate.WaitAsync(ct);
        try
        {
            var scope = bindings.Scope(project, job.EnvironmentId);
            var reference = new SecretReference(scope, SecretName);
            if (bindings.List(project, job.EnvironmentId).Any(item => item.Name == SecretName
                    && item.Reference == reference.ToString() && item.ApprovedBy == sponsor)
                && (await bindings.CheckAsync(project, job.EnvironmentId, [SecretName], job.EnvironmentKind ?? "production", ct)).Ready)
                return;

            var source = await provider.GetForPlatformAsync(Source(run), "bench:usage-reader", ct);
            if (security.AuthenticateUsageReader(source.Value) is not { } token || token.Id != run.Id.ToString("N"))
                throw new InvalidOperationException("The benchmark usage reader is unavailable.");
            // Bind checks the declaration by project display name; the scope remains the stable project ID.
            await provider.PutAsync(scope, SecretName, source.Value, Actor, ct);
            bindings.Bind(job.Project, job.EnvironmentId, SecretName, reference.ToString(), Actor.Id, sponsor);
            logger.LogInformation("Bound benchmark usage reader for {RunId} in {Environment}", run.Id, job.EnvironmentId);
        }
        finally { _gate.Release(); }
    }

    // Edge deploys are claimed by the desired-state read. Prepare the verified job
    // before handing it to the host, including runtime-identity jobs whose spec hides names.
    internal async Task<RunTargetDesiredState> PrepareDesiredStateAsync(RunTargetDesiredState state, CancellationToken ct)
    {
        var ready = new List<RunTargetEnvironmentSpec>();
        foreach (var spec in state.Environments)
        {
            try
            {
                if (spec.JobId is { } jobId && spec.LeaseToken is { } lease
                    && runs.FindByProject(spec.Project) is { UsageReaderSponsorId: not null })
                {
                    var job = environments.FindClaimedJob(spec.Project, jobId, lease);
                    if (job is null) continue;
                    await EnsureAsync(job, ct);
                }
                ready.Add(spec);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                // Omit this spec so the host keeps its previous app and retries on the next poll.
                logger.LogWarning("Benchmark usage reader binding failed for {Project}/{Environment} ({FailureType})",
                    spec.Project, spec.EnvironmentId, error.GetType().Name);
            }
        }
        return state with { Environments = ready };
    }
}
