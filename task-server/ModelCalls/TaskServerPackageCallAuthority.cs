using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static async Task<ReviewPackageSubjectDto> BindPackageModelCallsAsync(
        SqliteConnection connection, SqliteTransaction transaction, ReviewPackageSubjectDto subject,
        ReviewPackageLeaseDto lease, ReviewPackageClaimRequest request, string? principalId, DateTime now,
        CancellationToken ct)
    {
        if (principalId is null) return subject;
        var project = await ScalarAsync(connection, """
            SELECT COALESCE(MAX(CASE WHEN id = $project THEN id END),
                CASE WHEN COUNT(*) = 1 THEN MAX(id) END)
              FROM projects WHERE id = $project OR name = $project COLLATE NOCASE;
            """, ct, transaction, ("$project", subject.Project)) as string;
        var host = await ScalarAsync(connection, "SELECT host_id FROM runners WHERE id = $id AND instance_id = $instance;",
            ct, transaction, ("$id", request.ExecutorId), ("$instance", request.InstanceId)) as string;
        if (project is null || host is null) return subject;
        await ExecuteAsync(connection, """
            INSERT INTO model_call_package_claims(lease_id, attempt_id, package_id, project_id, executor_id,
                principal_id, instance_id, host_id, fence, acquired_at, expires_at)
            VALUES ($lease, $attempt, $package, $project, $executor, $principal, $instance, $host, $fence, $at, $expires);
            """, ct, transaction, ("$lease", lease.LeaseId), ("$attempt", lease.AttemptId),
            ("$package", subject.PackageId), ("$project", project), ("$executor", request.ExecutorId),
            ("$principal", principalId), ("$instance", request.InstanceId), ("$host", host),
            ("$fence", lease.Fence), ("$at", Iso(now)), ("$expires", Iso(lease.ExpiresAt)));
        return subject with { ModelCallProjectId = project, ModelCallHostId = host };
    }

    private async Task<CodexCallAuthority> AuthorizePackageCodexCaptureAsync(
        TaskServerPrincipal principal, CodexCallLaunch launch, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT c.package_id, c.host_id, c.acquired_at, c.expires_at, p.membership_digest, p.plan_json, p.state_json
              FROM model_call_package_claims c JOIN review_package_subjects p ON p.id = c.package_id
             WHERE c.attempt_id = $attempt AND c.project_id = $project AND c.executor_id = $runner
               AND c.principal_id = $principal AND c.fence = $fence AND c.lease_id = $lease AND c.instance_id = $instance;
            """, null, ("$attempt", launch.RunId), ("$project", launch.ProjectId), ("$runner", principal.RunnerId),
            ("$principal", principal.PrincipalId), ("$fence", launch.Fence), ("$lease", launch.LeaseId),
            ("$instance", launch.InstanceId));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct) || launch.ReviewDeliverySha is not { } delivery)
            throw new StudioAuthorizationException("model-call-package-denied", "The recorded package claim does not authorize this capture.");

        var plan = JsonSerializer.Deserialize<ReviewPackagePlanDto>(row.GetString(5), ReviewJson)!;
        var step = plan.Commands.FirstOrDefault(command => command.StepId == launch.ReviewStepId
            && ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && string.Equals(command.CliType, "codex", StringComparison.OrdinalIgnoreCase));
        if (step is null)
            throw new StudioAuthorizationException("model-call-review-step-denied", "The package claim has no matching Codex step.");

        var packageId = row.GetString(0);
        var hostId = row.GetString(1);
        var from = ModelCallTime(row.GetString(2));
        var expires = ModelCallTime(row.GetString(3));
        var state = JsonSerializer.Deserialize<ReviewPackageAttemptState>(row.GetString(6), ReviewJson)!;
        var until = state.AttemptId == launch.RunId && state.ReportedAt is { } reported
            ? new DateTimeOffset(reported).ToUnixTimeMilliseconds()
            : expires;
        var attemptNumber = checked((int)launch.Fence);
        var retryOf = attemptNumber > 1 ? $"{packageId}-a{attemptNumber - 1}" : null;
        var provenance = new ModelCallProvenance(
            new(retryOf is null ? ModelCallCause.Initial : ModelCallCause.TechnicalRetry, retryOf),
            step.StepId, step.Aspect, Round: 0, ReviewAttemptNumber: attemptNumber,
            DeliverySha: delivery, RetryOf: retryOf, RetryReason: retryOf is null ? null : "package-lease-expired",
            ReviewPackageId: packageId, MembershipDigest: row.GetString(4));
        await row.DisposeAsync();
        // Package work is shared. Its scope is the package identity even when
        // a verdict later attributes individual findings to members.
        return new(await RequireProjectAsync(launch.ProjectId, ct), packageId, packageId, hostId,
            principal.RunnerId!, from, until, provenance);
    }

    private async Task<ReviewModelCallSettlement?> ReadPackageModelCallSettlementAsync(
        string projectId, string attemptId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT p.id, p.state_json, p.report_json, c.host_id
              FROM model_call_package_claims c JOIN review_package_subjects p ON p.id = c.package_id
             WHERE c.project_id = $project AND c.attempt_id = $attempt AND p.report_json IS NOT NULL;
            """, ("$project", projectId), ("$attempt", attemptId));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        var state = JsonSerializer.Deserialize<ReviewPackageAttemptState>(row.GetString(1), ReviewJson)!;
        if (state.AttemptId != attemptId || state.ReportId is not { } reportId) return null;
        var packageId = row.GetString(0);
        var report = JsonSerializer.Deserialize<ReviewPackageReportRequest>(row.GetString(2), ReviewJson)!;
        var controls = report.Commands.Select(step => new ReviewModelCallControl(step.StepId, step.Aspect,
            "verification", "candidate", step.StartedAt, step.FinishedAt, "coverage-receipt",
            step.InputTokens > 0 || step.OutputTokens > 0 || step.CacheReadTokens > 0 || step.CacheCreationTokens > 0
                ? [new(step.Model, step.InputTokens, step.OutputTokens, step.CacheReadTokens, step.CacheCreationTokens, step.InputIncludesCached)]
                : null, step.ExitCode)).ToArray();
        return new(attemptId, packageId, packageId, reportId, state.Fence, report.CandidateSha,
            row.GetString(3), report.Outcome, controls, [], null, [], [], false);
    }
}
