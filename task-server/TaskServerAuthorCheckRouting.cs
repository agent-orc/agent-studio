using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private async Task RecordAuthorCheckPollAsync(SqliteConnection connection, SqliteTransaction tx,
        PostWorkClaimRequest request, string hostId, bool available, CancellationToken ct)
    {
        var pilot = Pilot;
        if (!pilot.MeasuredRoutingEnabled || request.ExecutorId != pilot.ExecutorId || hostId != pilot.ExecutorHostId)
            return;
        await ExecuteAsync(connection, """
            INSERT INTO author_check_executor_poll(host_id, request_json, observed_at)
                VALUES ($host, $request, $now)
            ON CONFLICT(host_id) DO UPDATE SET request_json = excluded.request_json, observed_at = excluded.observed_at;
            """, ct, tx, ("$host", hostId), ("$now", Iso(UtcNow)), ("$request", JsonSerializer.Serialize(
                request with { AcceptAuthorCheck = available && request.AcceptAuthorCheck }, PostWorkJson)));
    }

    public async Task<AuthorCheckRoute> RouteAuthorCheckAsync(AuthorCheckRouteRequest request, string principalId, CancellationToken ct)
    {
        var route = new AuthorCheckRoute("disabled");
        if (!AuthorityReady || _mode != TaskServerMode.Normal || request.Name is not ("build" or "test") || request.RequestId == Guid.Empty
            || !AuthorCheckProtocol.IsHex(request.DefinitionDigest, 64))
            return route;

        await InWriteTransactionAsync(async (connection, tx) =>
        {
            var pilot = Pilot;
            if (request.Parent.RunId != pilot.RunId || pilot.Profile(request.Name) is not { PlanRevision: { } revision } profile
                || revision != request.DefinitionDigest)
                return;
            var parent = await CheckParentAsync(connection, tx, request.Parent, principalId, pilot, ct);
            if (request.RetryRequestId is { } retryId)
            {
                var checkId = await ScalarAsync(connection, """
                    SELECT ar.check_id FROM author_check_requests ar JOIN author_checks a ON a.id = ar.check_id
                    LEFT JOIN post_work_attempts w ON w.id = a.attempt_id
                     WHERE ar.run_id = $run AND ar.request_id = $retry
                       AND (w.state IS NULL OR w.state != 'live');
                    """, ct, tx, ("$run", request.Parent.RunId), ("$retry", retryId.ToString("N"))) as string;
                var original = checkId is null ? null : await ReadCheckAsync(connection, tx, checkId, ct);
                if (original?.Receipt?.Status is not ("unavailable" or "timed-out" or "canceled")
                    || original.Submission.Parent != request.Parent || original.Submission.Name != request.Name
                    || original.Profile.PlanRevision != revision
                    || original.Submission.Selection is not { TestClass: null, TimeoutSeconds: null })
                {
                    route = new("retry-unconfirmed");
                    return;
                }
            }
            var planDigest = AuthorCheckProtocol.PlanDigest(revision, request.Name);
            var profileDigest = AuthorCheckProtocol.ProfileDigest(profile);
            var plan = AuthorCheckPlanResolver.Resolve(pilot.ProjectDefinitionPath!, profile, request.Name,
                new(planDigest, profileDigest));
            var sourceBand = await ReadAuthorCheckLoadBandAsync(connection, tx, pilot.SourceHostId, ct);
            var destinationBand = await ReadAuthorCheckLoadBandAsync(connection, tx, pilot.ExecutorHostId, ct);
            var reason = "explicit-local";
            if (!request.LocalOnly)
            {
                reason = !pilot.MeasuredRoutingEnabled ? "measured-routing-disabled"
                    : !AuthorCheckRoutingPolicy.RecentEvidence(pilot.ProtectedLatencyVerifiedAt, UtcNow) ? "protected-latency-unconfirmed"
                    : !AuthorCheckRoutingPolicy.EligiblePlan(plan, profile.Solution) ? "ineligible-plan"
                    : sourceBand is null || destinationBand is null ? "load-unknown"
                    : !AuthorCheckRoutingPolicy.ValidCacheBand(request.CacheBand) ? "cache-unknown"
                    : AuthorCheckRoutingPolicy.TimingDecision(pilot.TimingPairs, UtcNow, planDigest, profileDigest,
                        sourceBand, destinationBand, request.CacheBand!);
                if (reason == "remote" && !await AuthorCheckRouteHasCapacityAsync(connection, tx, pilot, profile, parent.TaskId, ct))
                    reason = "capacity-unavailable";
            }
            route = reason == "remote"
                ? new(reason, Profile: profile with { CommandCapability = PortableScriptCapabilities.NamedAuthorCheck })
                : new(reason, LocalPlan: plan);
            await AuditAsync(connection, tx, principalId, "author-check.routed", AuthorCheckProtocol.Kind,
                request.RequestId.ToString("N"), JsonSerializer.Serialize(new
                {
                    request.Parent.RunId, request.Name, planDigest, profileDigest, sourceBand, destinationBand,
                    CacheBand = AuthorCheckRoutingPolicy.ValidCacheBand(request.CacheBand) ? request.CacheBand : null,
                    reason,
                }, PostWorkJson), ct);
        }, ct);
        return route;
    }

    private async Task<string?> ReadAuthorCheckLoadBandAsync(SqliteConnection connection, SqliteTransaction tx, string hostId,
        CancellationToken ct)
    {
        var now = UtcNow;
        var physicalId = await ResolvePhysicalHostIdAsync(connection, tx, hostId, ct);
        var json = await ScalarAsync(connection, """
            SELECT t.payload_json FROM runner_telemetry_latest t JOIN runners r ON r.id = t.runner_id
             WHERE r.status = 'active' AND (r.host_id = $host OR r.host_id IN (
                     SELECT host_id FROM physical_host_siblings WHERE physical_host_id = $host))
               AND t.observed_at <= $now AND t.observed_at > $fresh
               AND json_extract(t.payload_json, '$.Load1') >= 0 AND json_extract(t.payload_json, '$.CpuCores') > 0
             ORDER BY t.observed_at DESC, r.id LIMIT 1;
            """, ct, tx, ("$host", physicalId), ("$now", Iso(now)), ("$fresh", Iso(now.AddMinutes(-2)))) as string;
        return json is not null && JsonSerializer.Deserialize<HostTelemetrySnapshotDto>(json) is { } sample
            && sample.ObservedAt <= now && sample.ObservedAt > now.AddMinutes(-2)
            ? AuthorCheckRoutingPolicy.LoadBand(sample.Load1, sample.CpuCores) : null;
    }

    private async Task<bool> AuthorCheckRouteHasCapacityAsync(SqliteConnection connection, SqliteTransaction tx,
        AuthorCheckPilotOptions pilot, AuthorCheckProfile profile, string cardId, CancellationToken ct)
    {
        var hostId = pilot.ExecutorHostId;
        var now = UtcNow;
        var poll = await ScalarAsync(connection, """
            SELECT p.request_json FROM author_check_executor_poll p JOIN runners r ON r.host_id = p.host_id
             WHERE p.host_id = $host AND r.id = $executor AND r.status = 'active' AND p.observed_at > $fresh
               AND p.observed_at <= $now AND r.instance_id = json_extract(p.request_json, '$.instanceId');
            """, ct, tx, ("$host", hostId), ("$executor", pilot.ExecutorId),
            ("$fresh", Iso(now - AuthorCheckPolicy.CapacityFreshness)), ("$now", Iso(now))) as string;
        if (poll is null || JsonSerializer.Deserialize<PostWorkClaimRequest>(poll, PostWorkJson) is not
            { AcceptAuthorCheck: true, AcceptAuthorCheckPlans: true } request)
            return false;

        var capacity = await ReadPhysicalCapacityAsync(connection, tx, hostId, ct);
        var host = await ReadHostPlacementAsync(connection, tx, hostId, ct);
        var admission = await ReadAuthorCheckAdmissionAsync(connection, tx, request, hostId, host, capacity, pilot, ct);
        if (admission is null) return false;
        if (admission.Reservations is { } occupied && !(await EvaluateHostReservationAsync(connection, tx, hostId,
            request.ExecutorId, ReservationRole.AuthorCheck, request.RuntimeCapacityAppliedVersion, capacity, occupied,
            ct, profile.HalfCores, physicalLaunchReady: request.PhysicalLaunchReady)).Admission.Admitted)
            return false;

        // A route is advisory. Submission and claim still enforce quotas and
        // priority atomically after capture and transfer.
        var unavailable = await ScalarAsync(connection, """
            SELECT EXISTS (SELECT 1 FROM author_checks WHERE receipt_json IS NULL)
                OR (SELECT count(*) FROM author_checks a JOIN post_work_subjects p ON p.id = a.id
                     WHERE p.task_id = $card AND a.enqueued_at > $hour) >= $cardLimit
                OR (SELECT count(*) FROM author_checks a JOIN post_work_subjects p ON p.id = a.id
                     WHERE p.project_id = $project AND a.enqueued_at > $hour) >= $projectLimit
                OR EXISTS (SELECT 1 FROM author_check_input_traffic
                    WHERE project_id = $project AND observed_at > $minute GROUP BY kind
                    HAVING count(*) >= CASE kind WHEN 'upload' THEN $upload ELSE $submit END);
            """, ct, tx, ("$card", cardId), ("$project", pilot.ProjectId), ("$hour", Iso(now.AddHours(-1))),
            ("$minute", Iso(now.AddMinutes(-1))), ("$cardLimit", AuthorCheckPolicy.CardHourlyLimit),
            ("$projectLimit", AuthorCheckPolicy.ProjectHourlyLimit), ("$upload", AuthorCheckPolicy.UploadMinuteLimit),
            ("$submit", AuthorCheckPolicy.SubmissionMinuteLimit));
        return !Convert.ToBoolean(unavailable);
    }
}
