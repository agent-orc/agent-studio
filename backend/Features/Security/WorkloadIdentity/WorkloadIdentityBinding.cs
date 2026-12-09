using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Deploy;

namespace AgentStudio.Security;

internal sealed record WorkloadIdentityRequest(string? Target, string? Audience, IdentityWorkloadRequest? Workload);

internal sealed record IdentityWorkloadRequest(string? Kind, string? TaskKey, string? AttemptId, string? LeaseId,
    string? Project, string? JobId, string? LeaseToken);

internal sealed record WorkloadIdentityFacts(string Path, string? Project = null, string? Environment = null,
    string? Release = null, string? Card = null, string? Run = null, string? Approval = null,
    string? LeaseId = null, string? JobId = null, string? Host = null, string? Artifact = null);

internal sealed class WorkloadIdentityBinding(ISecretWorkloadLeases leases, AttemptAuthorityService authority,
    TaskScannerService scanner, ProjectEnvironmentService environments, DeployStore deployments,
    AccessSecurityStore security, ProjectRegistry projects, TimeProvider clock)
{
    internal (WorkloadIdentityFacts? Facts, string? Refusal) Bind(RunnerPrincipal runner, IdentityWorkloadRequest? workload)
        => workload?.Kind switch
        {
            "host" => BindHost(runner),
            SecretWorkload.TaskRun => BindRun(runner, workload, review: false),
            "review-attempt" => BindRun(runner, workload, review: true),
            SecretWorkload.DeployJob => BindDeploy(runner, workload.Project, workload.JobId, workload.LeaseToken, out _),
            _ => (null, "workload-invalid")
        };

    private static (WorkloadIdentityFacts?, string?) BindHost(RunnerPrincipal runner)
        => runner.Scopes.Contains(RunnerScopes.Lease) || runner.Scopes.Contains(RunnerScopes.Gate)
            || runner.Scopes.Contains(RunnerScopes.Deploy) || runner.Scopes.Contains(RunnerScopes.Release)
            ? (new($"/host/{PathSegment(runner.RunnerId)}"), null)
            : (null, "runner-scope-denied");

    private (WorkloadIdentityFacts?, string?) BindRun(RunnerPrincipal runner, IdentityWorkloadRequest workload, bool review)
    {
        if (string.IsNullOrWhiteSpace(workload.TaskKey) || string.IsNullOrWhiteSpace(workload.LeaseId)
            || string.IsNullOrWhiteSpace(workload.AttemptId))
            return (null, "workload-invalid");

        var run = review ? FindLiveReview(workload.TaskKey, workload.AttemptId) : leases.FindLiveTaskRun(workload.TaskKey);
        if (!string.Equals(run?.AttemptId, workload.AttemptId, StringComparison.Ordinal)) run = null;
        var decision = SecretWorkloadBinding.AuthorizeRunLease(runner, workload.LeaseId, run);
        if (!decision.Allowed || run is null) return (null, decision.Code);
        if (!RunnerProjectBinding.Allows(runner, run.Project, projects)) return (null, "runner-project-denied");

        var project = CanonicalProject(run.Project);
        var card = run.Card ?? run.TaskKey;
        return (new($"/run/{PathSegment(project)}/{PathSegment(card)}/{PathSegment(workload.AttemptId)}",
            Project: project, Card: card, Run: workload.AttemptId, LeaseId: run.LeaseId), null);
    }

    private TaskRunLease? FindLiveReview(string taskKey, string attemptId)
    {
        if (authority.GetReview(attemptId) is not { State: AttemptLifecycleState.Leased, Lease: { } lease } review
            || lease.ExpiresAt <= clock.GetUtcNow().UtcDateTime
            || !string.Equals(review.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase))
            return null;
        var card = scanner.FindJob(review.TaskKey);
        return string.IsNullOrWhiteSpace(card?.ProjectName) ? null
            : new(review.TaskKey, card.ProjectName, lease.ExecutorId, lease.LeaseId)
                { AttemptId = review.AttemptId, Card = card.Key ?? review.TaskKey };
    }

    internal (WorkloadIdentityFacts?, string?) BindDeploy(RunnerPrincipal runner, string? projectName,
        string? jobId, string? leaseToken, out DeployJob? claimedJob)
    {
        claimedJob = null;
        if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(leaseToken))
            return (null, "workload-invalid");

        var job = environments.FindClaimedJob(projectName, jobId, leaseToken);
        var decision = SecretWorkloadBinding.AuthorizeDeployLease(runner, job?.HostId, security.DeployHostRunnerId(job?.HostId));
        if (!decision.Allowed || job is null) return (null, decision.Code);
        if (!RunnerProjectBinding.Allows(runner, job.Project, projects)) return (null, "runner-project-denied");

        var records = deployments.ReadDeployments(job.Project).Where(run => run.JobId == job.Id
            && run.EnvironmentId == job.EnvironmentId && run.Tenant == job.Tenant
            && (job.ReleaseId is null || run.ReleaseId == job.ReleaseId)).Take(2).ToArray();
        var record = records.Length == 1 ? records[0] : null;
        var approval = record is { ApprovedAtUtc: { } approvedAt, ApprovedBy: { Length: > 0 } approver }
            && approvedAt <= clock.GetUtcNow().UtcDateTime
            && record.State is DeploymentStates.Queued or DeploymentStates.Running or DeploymentStates.WaitingForIntervention
            ? approver : null;
        var releaseId = job.ReleaseId ?? record?.ReleaseId;
        var card = record?.IncidentCardId;
        if (card is null && releaseId is not null)
        {
            var release = deployments.ReadReleases(job.Project).FirstOrDefault(item => item.Id == releaseId);
            if (release?.CardKeys is [var onlyCard]) card = onlyCard;
        }
        var project = CanonicalProject(job.Project);
        var facts = new WorkloadIdentityFacts(DeployPath(project, job.EnvironmentId),
            Project: project, Environment: job.EnvironmentId, Release: releaseId,
            Card: card, Run: job.Id, Approval: approval, JobId: job.Id);
        // Missing or unknown legacy kinds fail closed. FindClaimedJob recovers the kind from the queue.
        var needsApproval = job.EnvironmentKind is not ("stage" or EnvironmentKinds.Staging or EnvironmentKinds.Preview or EnvironmentKinds.Other)
            || record?.NeedsApproval is true;
        claimedJob = job;
        return (facts, needsApproval && approval is null ? "production-approval-required" : null);
    }

    private string CanonicalProject(string name)
        => projects.FindByIdOrDisplayName(name)?.Id ?? name;

    internal static string DeployPath(string project, string environment)
        => $"/deploy/{PathSegment(project)}/{PathSegment(environment)}";

    internal static string AppPath(string project, string environment)
        => $"/app/{PathSegment(project)}/{PathSegment(environment)}/app";

    private static string PathSegment(string value)
    {
        // SPIFFE paths allow only RFC 3986 unreserved characters, excluding dot segments.
        // Reserve '~' for encoded names to keep legacy names distinct from legal names.
        if (value is not ("." or "..") && Regex.IsMatch(value, @"\A[A-Za-z0-9._-]+\z")) return value;
        return "~" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(value));
    }
}
