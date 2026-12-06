using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal sealed record CodexCallAuthority(
    ProjectDto Project, string TaskId, string Card, string HostId, string RunnerId, long FromMs, long? UntilMs, ModelCallProvenance? Provenance = null);

public sealed partial class TaskServerStore
{
    internal async Task<CodexCallAuthority> AuthorizeCodexCaptureAsync(
        TaskServerPrincipal principal, CodexCallLaunch launch, CancellationToken ct)
    {
        // This path reads historical authority, including closed leases. It never renews a lease.
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT t.id, t.task_key, r.coding_host_id, l.acquired_at, r.finished_at
              FROM runs r JOIN leases l ON l.run_id = r.id JOIN tasks t ON t.id = r.task_id
             WHERE r.id = $run AND t.project_id = $project AND r.runner_id = $runner
               AND r.claim_principal_id = $principal AND r.fence = $fence AND l.fence = $fence
               AND l.runner_id = $runner AND l.lease_id = $lease AND l.instance_id = $instance;
            """, null, ("$run", launch.RunId), ("$project", launch.ProjectId), ("$runner", principal.RunnerId),
            ("$principal", principal.PrincipalId), ("$fence", launch.Fence), ("$lease", launch.LeaseId),
            ("$instance", launch.InstanceId));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct) || row.IsDBNull(2))
            throw new StudioAuthorizationException("model-call-claim-denied", "The recorded coding claim does not authorize this capture.");
        var task = row.GetString(0);
        var card = row.GetString(1);
        var host = row.GetString(2);
        var from = new DateTimeOffset(Parse(row.GetString(3))).ToUnixTimeMilliseconds();
        long? until = row.IsDBNull(4) ? null : new DateTimeOffset(Parse(row.GetString(4))).ToUnixTimeMilliseconds();
        await row.DisposeAsync();
        var (trigger, conflict) = await ReadCodingModelCallTriggerAsync(connection, null, launch.RunId, ct);
        if (launch.ConflictResolution && conflict is null
            && await ReadClaimedMechanicalDeltaAsync(connection, null, task, launch.RunId, ct) is { } delta)
            conflict = ConflictTrigger(delta);
        var cause = launch.ConflictResolution ? conflict ?? new(ModelCallCause.Unknown) : trigger;
        var provenance = cause is null && !launch.TechnicalRetry ? null : new ModelCallProvenance(
            launch.TechnicalRetry ? new(ModelCallCause.TechnicalRetry) : cause!,
            StepId: launch.ConflictResolution ? "integration-conflict" : "coding",
            Round: trigger?.Round, DeliverySha: cause?.DeliverySha,
            RetryOf: launch.TechnicalRetry ? launch.RunId : null,
            ParentTrigger: launch.TechnicalRetry ? cause : launch.ConflictResolution ? trigger : null,
            RetryReason: launch.TechnicalRetry ? "interrupted-worker" : null,
            CoTrigger: launch.TechnicalRetry && launch.ConflictResolution ? trigger : null);
        return new(await RequireProjectAsync(launch.ProjectId, ct), task, card, host,
            principal.RunnerId!, from, until, provenance);
    }
}
