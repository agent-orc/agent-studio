using System.Globalization;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    public async Task<HostPlacementAdvertisement?> GetHostPlacementAsync(string hostId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        return await ReadHostPlacementAsync(connection, null, hostId, ct);
    }

    public async Task<HostPlacementAdvertisement> UpsertHostPlacementAsync(
        string hostId, UpsertHostPlacementRequest request, string actorId, CancellationToken ct)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(request.RunnerId)
            || string.IsNullOrWhiteSpace(request.InstanceId) || request.ExpectedVersion < 0)
            throw new ArgumentException("Host, runner, instance and nonnegative expected version are required.");
        if (request.OperatingSystem is not ("linux" or "windows")
            || request.Architecture is not ("x64" or "arm64")
            || request.Roles.Count is < 1 or > 4
            || request.Roles.Any(role => role is not ("coding" or "review" or "gate" or "post"))
            || request.RunnerObserved && (request.Roles.Count != 1 || request.Roles[0] != "coding")
            || request.Executors.Count is < 1 or > 4
            || request.Executors.Any(executor => executor is not ("container" or "process"))
            || request.ToolchainDigests.Count > 32 || request.ProviderBindings.Count > 32
            || request.RepositoryIds.Count > 256 || request.WarmRepositoryIds.Count > 256
            || request.WarmRepositoryIds.Except(request.RepositoryIds, StringComparer.Ordinal).Any()
            || new[] { request.ToolchainDigests, request.ProviderBindings, request.RepositoryIds }
                .Any(items => items.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 160)))
            throw new ArgumentException("Host placement advertisement has invalid or untested capabilities.");
        HostPlacementAdvertisement? updated = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            var pilotPlacement = hostId == Pilot.ExecutorHostId && request.RunnerId == Pilot.ExecutorId
                && request.Roles.All(role => role == "post");
            await ValidateRunnerAsync(connection, transaction, request.RunnerId, request.InstanceId, ct, pilotPlacement);
            var registeredHost = Convert.ToString(await ScalarAsync(connection,
                "SELECT host_id FROM runners WHERE id = $runner;", ct, transaction,
                ("$runner", request.RunnerId)), CultureInfo.InvariantCulture);
            if (registeredHost != hostId)
                throw new TaskServerConflictException("host-identity-mismatch", "Runner belongs to a different physical host.");
            foreach (var repositoryId in request.RepositoryIds)
            {
                var projectExists = await ScalarAsync(connection,
                    "SELECT 1 FROM projects WHERE id = $project;", ct, transaction,
                    ("$project", repositoryId));
                if (projectExists is null)
                    throw new ArgumentException("Advertised repository project was not found.");
                var hasRegisteredRepository = await ScalarAsync(connection,
                    "SELECT 1 FROM project_repositories WHERE project_id = $project LIMIT 1;",
                    ct, transaction, ("$project", repositoryId)) is not null;
                if (hasRegisteredRepository && await ScalarAsync(connection, """
                    SELECT 1 FROM project_repository_probes
                     WHERE project_id = $project AND runner_id = $runner AND admitted = 1
                       AND (verdict = $write OR $reviewOnly = 1) AND observed_at > $fresh;
                    """, ct, transaction, ("$project", repositoryId),
                    ("$runner", request.RunnerId), ("$write", ProjectRepositoryProbeVerdicts.Admitted),
                    ("$reviewOnly", request.Roles.All(role => role == HostRoles.Review) ? 1 : 0),
                    ("$fresh", Iso(UtcNow - ProjectRepositoryPolicy.ProbeLifetime))) is null)
                    throw new TaskServerConflictException("repository-proof-required",
                        "Registered repository access requires an admitted runner probe.");
            }
            var current = await ReadStoredHostPlacementAsync(connection, transaction, hostId, ct);
            var now = UtcNow;
            var proposed = new HostPlacementAdvertisement(hostId, request.RunnerId, request.InstanceId,
                request.Roles.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                request.OperatingSystem, request.Architecture,
                request.Executors.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                request.ToolchainDigests.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                request.ProviderBindings.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                request.RepositoryIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                request.WarmRepositoryIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                request.ExpectedVersion + 1, now, request.RunnerObserved);
            var payload = JsonSerializer.Serialize(proposed);
            if (request.RunnerObserved && current is not null && current.Version == proposed.Version
                && JsonSerializer.Serialize(proposed with { UpdatedAt = current.UpdatedAt })
                    == JsonSerializer.Serialize(current))
            {
                updated = await WithCurrentCacheEvidenceAsync(connection, transaction, current, ct);
                return;
            }
            if ((current?.Version ?? 0) != request.ExpectedVersion)
                throw new TaskServerConflictException("resource-version-mismatch", "Host placement advertisement changed.");
            if ((await WithCurrentCacheEvidenceAsync(connection, transaction, proposed, ct))
                .WarmRepositoryIds.Count != proposed.WarmRepositoryIds.Count)
                throw new TaskServerConflictException("repository-proof-required",
                    "Warm repository cache requires a fresh probe from the registered instance.");

            updated = proposed;
            await ExecuteAsync(connection, """
                INSERT INTO host_placement_advertisements(host_id, runner_id, instance_id, payload_json, version, updated_at)
                VALUES ($host, $runner, $instance, $payload, $version, $now)
                ON CONFLICT(host_id) DO UPDATE SET
                    runner_id = excluded.runner_id, instance_id = excluded.instance_id,
                    payload_json = excluded.payload_json, version = excluded.version, updated_at = excluded.updated_at;
                """, ct, transaction,
                ("$host", hostId), ("$runner", request.RunnerId), ("$instance", request.InstanceId),
                ("$payload", payload), ("$version", updated.Version),
                ("$now", Iso(now)));
            await AuditAsync(connection, transaction, actorId, "host-placement.advertised", "host",
                hostId, JsonSerializer.Serialize(new { updated.Version, updated.Roles,
                    updated.OperatingSystem, updated.Architecture }), ct);
        }, ct);
        return updated!;
    }

    private static async Task<HostPlacementAdvertisement?> ReadStoredHostPlacementAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string hostId, CancellationToken ct)
    {
        var json = Convert.ToString(await ScalarAsync(connection,
            "SELECT payload_json FROM host_placement_advertisements WHERE host_id = $host;",
            ct, transaction, ("$host", hostId)), CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(json)
            ? null : JsonSerializer.Deserialize<HostPlacementAdvertisement>(json);
    }

    private async Task<HostPlacementAdvertisement?> ReadHostPlacementAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string hostId, CancellationToken ct)
    {
        var stored = await ReadStoredHostPlacementAsync(connection, transaction, hostId, ct);
        return stored is null ? null : await WithCurrentCacheEvidenceAsync(connection, transaction, stored, ct);
    }

    private async Task<HostPlacementAdvertisement> WithCurrentCacheEvidenceAsync(
        SqliteConnection connection, SqliteTransaction? transaction, HostPlacementAdvertisement host, CancellationToken ct)
    {
        if (host.WarmRepositoryIds.Count == 0) return host;
        var now = UtcNow;
        if (host.RunnerObserved && now - host.UpdatedAt >= HostPlacementProtocol.ObservationLifetime)
            return host with { WarmRepositoryIds = [] };

        var warm = new List<string>();
        await using var command = Command(connection, """
            SELECT requested.value
              FROM json_each($warm) requested
              LEFT JOIN project_repositories repo ON repo.project_id = requested.value
              LEFT JOIN project_repository_probes p ON p.project_id = repo.project_id AND p.runner_id = $runner
              LEFT JOIN runners r ON r.id = p.runner_id AND r.instance_id = p.instance_id
             WHERE (repo.project_id IS NULL AND $legacy = 1)
                OR (r.host_id = $host AND r.instance_id = $instance AND r.status = 'active'
                    AND p.admitted = 1 AND (p.verdict = $write OR $reviewOnly = 1)
                    AND p.observed_at > $cutoff AND p.observed_at <= $advertised)
             ORDER BY requested.value;
            """, transaction, ("$runner", host.RunnerId), ("$host", host.HostId), ("$instance", host.InstanceId),
            ("$cutoff", Iso(now - HostPlacementProtocol.RepositoryProofLifetime)),
            ("$advertised", Iso(host.UpdatedAt)), ("$warm", JsonSerializer.Serialize(host.WarmRepositoryIds)),
            ("$legacy", host.RunnerObserved ? 0 : 1), ("$write", ProjectRepositoryProbeVerdicts.Admitted),
            ("$reviewOnly", host.Roles.All(role => role == HostRoles.Review) ? 1 : 0));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) warm.Add(reader.GetString(0));
        return host with { WarmRepositoryIds = warm };
    }

    private bool IsCodingPlacementHost(string hostId)
    {
        var hosts = _options.DynamicPlacementCanaryHostIds;
        return WorkPlacementModesDto.HasCodingPlacementCohort(_options.DynamicPlacementCanaryProjectId, hosts)
            && hosts.Contains(hostId, StringComparer.Ordinal);
    }

    private bool IsCodingPlacementCohort(string hostId, string projectId)
        => IsCodingPlacementHost(hostId) && projectId == _options.DynamicPlacementCanaryProjectId;

    private static Task SaveCodingPollAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runnerId, string instanceId, int availableSlots, IReadOnlyList<string>? required,
        long? appliedVersion, bool physicalLaunchReady, DateTime now, CancellationToken ct, long? reportSequence = null)
        => ExecuteAsync(connection, """
            INSERT INTO coding_placement_polls(runner_id, instance_id, observed_at, available_slots,
                required_json, allocation_version, physical_launch_ready, report_sequence)
            VALUES ($runner, $instance, $now, $slots, $required, $allocation, $launch, $report)
            ON CONFLICT(runner_id) DO UPDATE SET instance_id = excluded.instance_id,
                observed_at = excluded.observed_at, available_slots = excluded.available_slots,
                required_json = excluded.required_json, allocation_version = excluded.allocation_version,
                physical_launch_ready = excluded.physical_launch_ready, report_sequence = excluded.report_sequence;
            """, ct, transaction, ("$runner", runnerId), ("$instance", instanceId),
            ("$now", Iso(now)), ("$slots", availableSlots),
            ("$required", JsonSerializer.Serialize(required ?? [])),
            ("$allocation", appliedVersion), ("$launch", physicalLaunchReady), ("$report", reportSequence));

    private sealed record CodingPoll(DateTime ObservedAt, int AvailableSlots,
        string[] Required, long? AppliedVersion, bool PhysicalLaunchReady, long? ReportSequence);

    private static async Task<CodingPoll?> ReadCodingPollAsync(SqliteConnection connection,
        SqliteTransaction transaction, string hostId, string runnerId, string instanceId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT p.observed_at, p.available_slots, p.required_json, p.allocation_version, p.physical_launch_ready, p.report_sequence
              FROM coding_placement_polls p JOIN runners r ON r.id = p.runner_id AND r.instance_id = p.instance_id
             WHERE r.id = $runner AND r.instance_id = $instance AND r.host_id = $host AND r.status = 'active';
            """, transaction, ("$host", hostId), ("$runner", runnerId), ("$instance", instanceId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new CodingPoll(Parse(reader.GetString(0)), reader.GetInt32(1),
            JsonSerializer.Deserialize<string[]>(reader.GetString(2)) ?? [],
            reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetInt64(5)) : null;
    }

    private static Task ConsumeCodingPollSlotAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runnerId, CancellationToken ct)
        => ExecuteAsync(connection, """
            UPDATE coding_placement_polls SET available_slots = available_slots - 1
             WHERE runner_id = $runner AND available_slots > 0;
            """, ct, transaction, ("$runner", runnerId));

    private static async Task<bool> IsEnrolledCodingRoleAsync(SqliteConnection connection,
        SqliteTransaction transaction, string hostId, string runnerId, CancellationToken ct)
        => await ReadHostEnrolmentAsync(connection, transaction, hostId, ct) is
            { Status: HostEnrolmentStatuses.Enrolled } enrollment
            && enrollment.Roles.Any(role => role.Role == HostRoles.Coding && role.PrincipalId == runnerId)
            && await ScalarAsync(connection, """
                SELECT 1 FROM principals WHERE principal_id = $id AND revoked_at IS NOT NULL;
                """, ct, transaction, ("$id", runnerId)) is null;

    private async Task<(HostPlacementDecision Decision, CodingPlacementEvidence? Evidence)> EvaluateHostPlacementAsync(
        SqliteConnection connection, SqliteTransaction transaction, string hostId, string runnerId, string instanceId,
        IReadOnlyList<string>? hostRequirements, string taskId, string projectId, ProjectPlacementDto? projectPlacement,
        bool allocationAcknowledged, CancellationToken ct, string? baselineRefusal = null)
    {
        var current = await ReadHostPlacementAsync(connection, transaction, hostId, ct);
        if (current?.RunnerId != runnerId || current?.InstanceId != instanceId) current = null;
        var now = UtcNow;
        var projectRequirements = projectPlacement?.RequiredCapabilities ?? [];
        var scoped = IsCodingPlacementCohort(hostId, projectId);
        if (!scoped)
        {
            var legacyRequirements = (hostRequirements ?? []).Concat(projectRequirements).ToArray();
            return (HostPlacementPolicy.Decide(current, HostRoles.Coding, projectId, legacyRequirements,
                now, allocationAcknowledged, true), null);
        }

        var readyAt = await ScalarAsync(connection, "SELECT placement_ready_at FROM tasks WHERE id = $task;",
            ct, transaction, ("$task", taskId)) is string timestamp ? Parse(timestamp) : (DateTime?)null;
        var window = TimeSpan.FromSeconds(Math.Clamp(_options.DynamicPlacementWarmPreferenceSeconds, 0, 30));
        var requirements = (hostRequirements ?? []).Select(NormalizeCapability)
            .Concat(projectRequirements).ToArray();
        var decision = HostPlacementPolicy.Decide(current, HostRoles.Coding, projectId, requirements,
            now, allocationAcknowledged, true, validateCodingAdvertisement: true);
        var refusal = baselineRefusal;
        if (!await IsEnrolledCodingRoleAsync(connection, transaction, hostId, runnerId, ct))
            refusal ??= "coding-role-not-enrolled";
        else if (_modelRouteAdmission is null)
            refusal ??= "account-routing-unavailable";
        else if (projectPlacement is null)
            refusal ??= "project-placement-required";
        var warmLocally = current?.WarmRepositoryIds.Contains(projectId, StringComparer.Ordinal) == true;
        string? peerId = null, peerReason = null;
        if (refusal is null && HostPlacementPolicy.CanPreferWarmPeer(decision, warmLocally, readyAt, now, window))
        {
            peerId = _options.DynamicPlacementCanaryHostIds.Single(id => id != hostId);
            peerReason = await WarmPeerRefusalAsync(connection, transaction, peerId, taskId, projectId,
                projectRequirements, now, ct);
        }
        return HostPlacementPolicy.CompleteCodingPlacement(decision, refusal, warmLocally, readyAt,
            WorkPlacementModesDto.EnforcesCodingPlacement(_options.DynamicPlacementMode, _options.DynamicPlacementCanaryHostIds, hostId),
            peerId, peerReason);
    }

    private async Task<string?> WarmPeerRefusalAsync(SqliteConnection connection, SqliteTransaction transaction,
        string hostId, string taskId, string projectId, IReadOnlyList<string> projectRequirements, DateTime now, CancellationToken ct)
    {
        var host = await ReadHostPlacementAsync(connection, transaction, hostId, ct);
        if (host is null) return "host-advertisement-missing";
        if (!HostPlacementPolicy.IsFresh(host.UpdatedAt, now, HostPlacementPolicy.AdvertisementLifetime))
            return "host-advertisement-stale";
        if (!host.WarmRepositoryIds.Contains(projectId, StringComparer.Ordinal)) return "repository-cold";
        if (!await IsEnrolledCodingRoleAsync(connection, transaction, hostId, host.RunnerId, ct))
            return "coding-role-not-enrolled";
        var poll = await ReadCodingPollAsync(connection, transaction, hostId, host.RunnerId, host.InstanceId, ct);
        if (poll is null || !HostPlacementPolicy.IsFresh(poll.ObservedAt, now, HostPlacementPolicy.CodingPollLifetime))
            return "coding-poll-stale";
        var (_, refusal) = await EvaluatePlacementPollAsync(connection, transaction,
            hostId, host.RunnerId, projectId, poll, ct);
        if (refusal is not null) return refusal;
        var requirements = poll.Required.Select(NormalizeCapability).Concat(projectRequirements).ToArray();
        var placement = HostPlacementPolicy.Decide(host, HostRoles.Coding, projectId, requirements,
            now, true, true, validateCodingAdvertisement: true);
        if (!placement.Eligible) return string.Join(",", placement.Rejected);

        string? routeReason = null;
        var modelRefusal = await ModelAcceptanceRefusalAsync(connection, transaction, taskId,
            host.RunnerId, ct, result => routeReason = result.Rule, requirePrimaryProvider: true);
        return modelRefusal is null ? null : routeReason ?? "host-model-unavailable";
    }

    private async Task<(ProjectPlacementDto? Placement, string? Refusal)> EvaluatePlacementPollAsync(
        SqliteConnection connection, SqliteTransaction transaction, string hostId, string runnerId,
        string projectId, CodingPoll poll, CancellationToken ct)
    {
        if (poll.AvailableSlots <= 0) return (null, "host-slots-unavailable");
        var policy = await ReadHostProjectPolicyAsync(connection, transaction, hostId, ct);
        if (policy is null ? RequiresHostProjectPolicy :
            !policy.AllowAllProjects && !policy.AllowedProjectIds.Contains(projectId, StringComparer.Ordinal))
            return (null, "host-project-policy-refused");

        var capacity = await ReadPhysicalCapacityAsync(connection, transaction, hostId, ct);
        if (capacity is null) return (null, "host-capacity-missing");
        if (poll.AppliedVersion != capacity.AllocationVersion) return (null, "allocation-version-mismatch");
        var occupied = await ReadHostReservationsAsync(connection, transaction, capacity.HostId,
            capacity.PhysicalReservation is not null, ct);
        var reservation = await EvaluateHostReservationAsync(connection, transaction, hostId, runnerId,
            ReservationRole.Coding, poll.AppliedVersion, capacity, occupied, ct, physicalLaunchReady: poll.PhysicalLaunchReady);
        if (!reservation.Admission.Admitted) return (null, reservation.Admission.Reason);
        if (!await AuthorCheckHostHasRoomAsync(connection, transaction, hostId, ct, reserved: 1))
            return (null, "host-capacity-full");

        var capability = await EvaluateCapabilityAdmissionAsync(connection, transaction, runnerId,
            hostId, poll.Required, ct, healthyOnly: true);
        if (!capability.Eligible) return (null, capability.Reason);
        var project = await EvaluateCodingProjectAsync(connection, transaction, projectId, hostId,
            runnerId, poll.Required, capability, capacity, true,
            await ReadCodingCpuPercentAsync(connection, transaction, runnerId, ct), null, ct, healthyOnly: true);
        return (project.Placement, project.Admission is null ? project.Reason : null);
    }

    private static async Task ApplyCodingPlacementMigrationAsync(SqliteConnection connection, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, "tasks", "placement_ready_at", "TEXT", ct);
        await EnsureColumnAsync(connection, "placement_shadow_receipts", "coding_evaluation_json", "TEXT", ct);
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS coding_placement_polls(
                runner_id TEXT PRIMARY KEY REFERENCES runners(id) ON DELETE CASCADE,
                instance_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                available_slots INTEGER NOT NULL,
                required_json TEXT NOT NULL,
                allocation_version INTEGER,
                physical_launch_ready INTEGER NOT NULL,
                report_sequence INTEGER
            );
            CREATE TRIGGER IF NOT EXISTS placement_ready_insert AFTER INSERT ON tasks
            WHEN NEW.state = '2-ready'
            BEGIN
                UPDATE tasks SET placement_ready_at = NEW.updated_at WHERE id = NEW.id;
            END;
            CREATE TRIGGER IF NOT EXISTS placement_ready_move AFTER UPDATE OF state ON tasks
            WHEN NEW.state <> OLD.state
            BEGIN
                UPDATE tasks SET placement_ready_at = CASE WHEN NEW.state = '2-ready' THEN NEW.updated_at END
                WHERE id = NEW.id;
            END;
            """, ct);
    }

    private async Task<List<(HostPlacementAdvertisement Host, long? AppliedVersion)>> ReadPlacementCandidatesAsync(
        SqliteConnection connection, SqliteTransaction transaction, string? exceptHost, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT h.payload_json, r.runtime_capacity_applied_version
              FROM host_placement_advertisements h
              JOIN runners r ON r.id = h.runner_id AND r.instance_id = h.instance_id AND r.host_id = h.host_id
              LEFT JOIN physical_host_siblings sibling ON sibling.host_id = h.host_id
              JOIN runtime_capacity_settings c ON c.host_id = COALESCE(sibling.physical_host_id, h.host_id)
             WHERE ($host IS NULL OR h.host_id <> $host) AND r.status = 'active'
             LIMIT 100;
            """, transaction, ("$host", exceptHost));
        var hosts = new List<(HostPlacementAdvertisement Host, long? AppliedVersion)>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var host = JsonSerializer.Deserialize<HostPlacementAdvertisement>(reader.GetString(0));
                if (host is not null) hosts.Add((host, reader.IsDBNull(1) ? null : reader.GetInt64(1)));
            }
        }
        for (var i = 0; i < hosts.Count; i++)
            hosts[i] = (await WithCurrentCacheEvidenceAsync(connection, transaction, hosts[i].Host, ct), hosts[i].AppliedVersion);
        return hosts;
    }

    public async Task<IReadOnlyList<PlacementShadowReceipt>> ListPlacementShadowReceiptsAsync(
        string? taskId, int limit, CancellationToken ct, string? projectId = null, string? projectName = null)
        => (await ReadPlacementShadowReceiptsAsync(taskId, limit, ct, projectId, projectName, null, null, null)).Receipts;

    internal async Task<(string? ProjectId, IReadOnlyList<PlacementShadowReceipt> Receipts)> ReadPlacementShadowReceiptsAsync(
        string? taskId, int limit, CancellationToken ct, string? projectId, string? projectName,
        IReadOnlyList<string>? runnerIds, DateTime? observedSince, DateTime? observedThrough)
    {
        await using var connection = await OpenReadyAsync(ct);
        if (projectId is not null)
        {
            projectId = await ScalarAsync(connection, """
                SELECT id FROM projects
                 WHERE id = $project OR name = $projectName COLLATE NOCASE
                 ORDER BY CASE WHEN id = $project THEN 0 ELSE 1 END
                 LIMIT 1;
                """, ct, null, ("$project", projectId), ("$projectName", projectName)) as string;
            if (projectId is null) return (null, []);
        }
        await using var command = Command(connection, """
            SELECT p.id, p.task_id, p.runner_id, p.host_id, p.actual_status, p.shadow_status,
                   p.matched_json, p.rejected_json, p.allocation_version, p.grant_half_cores,
                   p.lease_id, p.fence, p.authority_epoch, p.observed_at, t.project_id, p.coding_evaluation_json
              FROM placement_shadow_receipts p
              LEFT JOIN tasks t ON t.id = p.task_id
             WHERE ($task IS NULL OR p.task_id = $task)
               AND ($project IS NULL OR t.project_id = $project)
               AND ($since IS NULL OR p.observed_at >= $since)
               AND ($through IS NULL OR p.observed_at <= $through)
               AND ($runners IS NULL OR EXISTS (
                   SELECT 1 FROM runners r
                    WHERE r.id = p.runner_id AND r.host_id = p.host_id
                      AND r.registered_at <= p.observed_at
                      AND r.id IN (SELECT value FROM json_each($runners))))
             ORDER BY p.id DESC LIMIT $limit;
            """, ("$task", taskId), ("$project", projectId),
            ("$since", observedSince is { } since ? Iso(since) : null),
            ("$through", observedThrough is { } through ? Iso(through) : null),
            ("$runners", runnerIds is { Count: > 0 } ? JsonSerializer.Serialize(runnerIds) : null),
            ("$limit", Math.Clamp(limit, 1, 500)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<PlacementShadowReceipt>();
        while (await reader.ReadAsync(ct))
            result.Add(new PlacementShadowReceipt(reader.GetInt64(0), reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? [],
                JsonSerializer.Deserialize<string[]>(reader.GetString(7)) ?? [],
                reader.GetInt64(8), reader.GetInt32(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11), reader.GetInt64(12),
                Parse(reader.GetString(13)), reader.IsDBNull(14) ? null : reader.GetString(14),
                reader.IsDBNull(15) ? null : JsonSerializer.Deserialize<CodingPlacementEvidence>(reader.GetString(15))));
        return (projectId, result);
    }

    private static Task RecordPlacementShadowAsync(
        SqliteConnection connection, SqliteTransaction transaction, string taskId,
        string runnerId, string hostId, string actualStatus, HostPlacementDecision shadow,
        long allocationVersion, int grantHalfCores, string? leaseId, long? fence,
        DateTime now, CancellationToken ct, CodingPlacementEvidence? evidence = null)
        => ExecuteAsync(connection, """
            INSERT INTO placement_shadow_receipts(task_id, runner_id, host_id, actual_status,
                shadow_status, matched_json, rejected_json, allocation_version, grant_half_cores,
                lease_id, fence, authority_epoch, observed_at, coding_evaluation_json)
            VALUES ($task, $runner, $host, $actual, $shadow, $matched, $rejected,
                $allocation, $grant, $lease, $fence, $epoch, $now, $evidence);
            """, ct, transaction, ("$task", taskId), ("$runner", runnerId), ("$host", hostId),
            ("$actual", actualStatus), ("$shadow", shadow.Status),
            ("$matched", JsonSerializer.Serialize(shadow.Matched)),
            ("$rejected", JsonSerializer.Serialize(shadow.Rejected)),
            ("$allocation", allocationVersion), ("$grant", grantHalfCores),
            ("$lease", leaseId), ("$fence", fence), ("$epoch", fence ?? 0),
            ("$now", Iso(now)), ("$evidence", evidence is null ? null : JsonSerializer.Serialize(evidence)));
}
