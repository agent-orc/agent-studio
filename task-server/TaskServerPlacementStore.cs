using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    public async Task<ProjectPlacementDto?> GetProjectPlacementAsync(string projectId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        return await ReadProjectPlacementAsync(connection, null, projectId, ct);
    }

    public async Task<IReadOnlyList<ProjectPlacementAdmissionDto>> ListProjectPlacementAdmissionsAsync(
        string projectId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT runner_id, reason, observed_at
              FROM project_placement_admissions
             WHERE project_id = $project
             ORDER BY observed_at DESC, runner_id;
            """, ("$project", projectId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<ProjectPlacementAdmissionDto>();
        while (await reader.ReadAsync(ct))
            result.Add(new ProjectPlacementAdmissionDto(
                projectId, reader.GetString(0), reader.GetString(1), Parse(reader.GetString(2))));
        return result;
    }

    public async Task<ProjectPlacementDto> UpdateProjectPlacementAsync(
        string projectId,
        UpdateProjectPlacementRequest request,
        string actorId,
        CancellationToken ct)
    {
        RequireWritable();
        ProjectPlacementDto? updated = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            updated = await SetProjectPlacementAsync(connection, transaction, projectId, request, actorId, ct);
        }, ct);
        return updated!;
    }

    private async Task<ProjectPlacementDto> SetProjectPlacementAsync(
        SqliteConnection connection, SqliteTransaction transaction, string projectId,
        UpdateProjectPlacementRequest request, string actorId, CancellationToken ct)
    {
        if (request.ExpectedVersion < 0 || request.MaxParallelism is < 1 or > 256)
            throw new ArgumentException("Placement expectedVersion must be nonnegative and maxParallelism must be between 1 and 256.");
        if (request.RequiredCapabilities?.Count > 16)
            throw new ArgumentException("Placement may require at most 16 capabilities.");
        var required = (request.RequiredCapabilities ?? [])
            .Select(NormalizeCapability)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (required.Any(key => key.Length is < 3 or > 80 || !key.Contains(':')
                                || key.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ':' and not '-' and not '.')))
            throw new ArgumentException("Placement capability keys must use a bounded category:name form.");
        if (projectId == _options.DynamicPlacementCanaryProjectId
            && required.FirstOrDefault(key => !HostPlacementPolicy.IsSupportedRequirement(key)) is { } unsupported)
            throw new ArgumentException($"Unsupported placement requirement '{unsupported}'.");
        var pin = string.IsNullOrWhiteSpace(request.PinnedRunnerId)
            ? null : request.PinnedRunnerId.Trim();
        var projectExists = await ScalarAsync(connection,
            "SELECT 1 FROM projects WHERE id = $project;", ct, transaction, ("$project", projectId));
        if (projectExists is null)
            throw new KeyNotFoundException("Project was not found.");
        if (pin is not null)
        {
            var registeredCapabilities = await ScalarAsync(connection, """
                SELECT capabilities_json FROM runners
                 WHERE id = $runner AND status = 'active';
                """, ct, transaction, ("$runner", pin)) as string;
            if (registeredCapabilities is null
                || !(JsonSerializer.Deserialize<string[]>(registeredCapabilities) ?? [])
                    .Contains(ReviewCapabilities.CodingExecutor, StringComparer.Ordinal))
                throw new ArgumentException("Pinned runner must be an active coding registration.");
        }
        var existing = await ReadProjectPlacementAsync(connection, transaction, projectId, ct);
        var currentVersion = existing?.Version ?? 0;
        if (currentVersion != request.ExpectedVersion)
            throw new TaskServerConflictException(
                "resource-version-mismatch",
                $"Expected project placement version {request.ExpectedVersion}, current version is {currentVersion}.");
        var version = currentVersion + 1;
        var now = UtcNow;
        await ExecuteAsync(connection, """
            INSERT INTO project_placements(project_id, required_capabilities_json, pinned_runner_id,
                                           max_parallelism, version, updated_at)
            VALUES ($project, $required, $pin, $parallelism, $version, $now)
            ON CONFLICT(project_id) DO UPDATE SET
                required_capabilities_json = excluded.required_capabilities_json,
                pinned_runner_id = excluded.pinned_runner_id,
                max_parallelism = excluded.max_parallelism,
                version = excluded.version,
                updated_at = excluded.updated_at;
            DELETE FROM project_placement_admissions WHERE project_id = $project;
            """, ct, transaction,
            ("$project", projectId), ("$required", JsonSerializer.Serialize(required)),
            ("$pin", pin), ("$parallelism", request.MaxParallelism),
            ("$version", version), ("$now", Iso(now)));
        var updated = new ProjectPlacementDto(projectId, required, pin, request.MaxParallelism, version, now);
        await AuditAsync(connection, transaction, actorId, "project-placement.updated", "project",
            projectId, JsonSerializer.Serialize(updated), ct);
        return updated;
    }

    private static async Task<ProjectPlacementDto?> ReadProjectPlacementAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string projectId,
        CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT required_capabilities_json, pinned_runner_id, max_parallelism, version, updated_at
              FROM project_placements WHERE project_id = $project;
            """, transaction, ("$project", projectId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ProjectPlacementDto(
            projectId,
            JsonSerializer.Deserialize<string[]>(reader.GetString(0)) ?? [],
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetInt32(2),
            reader.GetInt64(3),
            Parse(reader.GetString(4)));
    }

    private async Task<double?> ReadCodingCpuPercentAsync(SqliteConnection connection,
        SqliteTransaction transaction, string runnerId, CancellationToken ct)
    {
        var telemetryJson = Convert.ToString(await ScalarAsync(connection, """
            SELECT payload_json FROM runner_telemetry_latest
             WHERE runner_id = $runner AND observed_at > $fresh;
            """, ct, transaction,
            ("$runner", runnerId),
            ("$fresh", Iso(UtcNow.AddMinutes(-2)))), CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(telemetryJson)
            ? null
            : JsonSerializer.Deserialize<HostTelemetrySnapshotDto>(telemetryJson)?.CpuPercent;
    }

    private async Task<ClaimPlacementVerdict> EvaluateCodingProjectAsync(SqliteConnection connection,
        SqliteTransaction transaction, string projectId, string hostId, string runnerId,
        IReadOnlyList<string>? hostRequirements, CapabilityAdmission hostAdmission,
        RuntimeCapacitySettingsDto runtimeCapacity, bool capacityAcknowledged, double? cpuPercent,
        Dictionary<string, string>? quotaProjectNames, CancellationToken ct, bool healthyOnly = false)
    {
        if (QuotaAdmissionOn)
        {
            var projectName = await ScalarAsync(connection,
                "SELECT name FROM projects WHERE id = $project;", ct, transaction,
                ("$project", projectId)) as string;
            var quota = CachedWorkspaceQuota(projectName, "Project " + projectId);
            if (!quota.Allowed)
                return new ClaimPlacementVerdict(projectId,
                    quota.Message ?? "Workspace quota reached.", null, null);
            if (projectName is not null && quotaProjectNames is not null)
                quotaProjectNames[projectId] = projectName;
        }
        var registered = Convert.ToInt64(await ScalarAsync(connection, """
            SELECT count(*) FROM project_repositories WHERE project_id = $project;
            """, ct, transaction, ("$project", projectId))) > 0;
        var probeVerdict = registered
            ? Convert.ToString(await ScalarAsync(connection, """
                SELECT verdict FROM project_repository_probes
                 WHERE project_id = $project AND runner_id = $runner AND observed_at > $fresh;
                """, ct, transaction, ("$project", projectId), ("$runner", runnerId),
                ("$fresh", Iso(UtcNow - ProjectRepositoryPolicy.ProbeLifetime))))
            : null;
        var probeRefusal = ProjectRepositoryPolicy.ClaimRefusal(registered, probeVerdict);
        if (probeRefusal is not null)
            return new ClaimPlacementVerdict(projectId, probeRefusal, null, null);
        var placement = await ReadProjectPlacementAsync(connection, transaction, projectId, ct);
        if (placement is null)
            return new ClaimPlacementVerdict(
                projectId, ProjectPlacementReasons.LegacyRouting, null, hostAdmission);
        var occupied = await CountProjectLeasesAsync(connection, transaction, projectId, ct);
        var refusal = ProjectPlacementAdmissionPolicy.Refusal(
            placement,
            runnerId,
            occupied,
            await ReadEffectiveProjectParallelismAsync(connection, transaction, placement, ct),
            capacityAcknowledged,
            cpuPercent,
            runtimeCapacity.TargetLoadPercent);
        if (refusal is not null)
            return new ClaimPlacementVerdict(projectId, refusal, placement, null);
        var required = (hostRequirements ?? [])
            .Concat(placement.RequiredCapabilities)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var candidateAdmission = await EvaluateCapabilityAdmissionAsync(
            connection, transaction, runnerId,
            hostId, required, ct, healthyOnly);
        return candidateAdmission.Eligible
            ? new ClaimPlacementVerdict(
                projectId, ProjectPlacementReasons.Matched, placement, candidateAdmission)
            : new ClaimPlacementVerdict(
                projectId,
                "placement-capability-unavailable: " + candidateAdmission.Message,
                placement,
                null);
    }

    private async Task RecordProjectPlacementAdmissionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        string runnerId,
        string reason,
        CancellationToken ct)
        => await ExecuteAsync(connection, """
            INSERT INTO project_placement_admissions(project_id, runner_id, reason, observed_at)
            VALUES ($project, $runner, $reason, $now)
            ON CONFLICT(project_id, runner_id) DO UPDATE SET
                reason = excluded.reason,
                observed_at = excluded.observed_at;
            """, ct, transaction,
            ("$project", projectId), ("$runner", runnerId),
            ("$reason", reason), ("$now", Iso(UtcNow)));

    /// <summary>
    /// Streams ready, unleased tasks the host may serve, in claim order. The
    /// reader stays open only until the caller stops at an admissible task.
    /// With <paramref name="requirePolicy"/> a host without a policy serves none.
    /// </summary>
    private async IAsyncEnumerable<TaskDto> ReadClaimableTasksAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string hostId,
        bool requirePolicy,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT t.id, t.project_id, t.task_key, t.title, t.state, t.version, t.created_at, t.updated_at, t.body,
                   t.archive_state, t.archived_at, t.summary
              FROM tasks t
             WHERE t.state = '2-ready'
               AND NOT EXISTS (
                   SELECT 1 FROM leases l
                    WHERE l.task_id = t.id AND l.status IN ('active', 'process-unknown'))
               AND (
                   ($requirePolicy = 0 AND NOT EXISTS (
                       SELECT 1 FROM host_project_policies policy
                        WHERE policy.host_id = $host))
                   OR EXISTS (
                       SELECT 1 FROM host_project_policies policy
                        WHERE policy.host_id = $host
                          AND policy.allow_all_projects = 1)
                   OR EXISTS (
                       SELECT 1 FROM host_allowed_projects allowed
                        WHERE allowed.host_id = $host
                          AND allowed.project_id = t.project_id))
             ORDER BY t.created_at, t.task_key;
            """, transaction, ("$host", hostId), ("$requirePolicy", requirePolicy ? 1 : 0));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var task = ReadTask(reader);
            if (!await CodingPreparationWaitsAsync(connection, transaction, task.TaskId, hostId, ct))
                yield return task;
        }
    }

    /// <summary>
    /// Drops a ready task only while the route this claim would hand the runner
    /// is held on this host. A refused primary model does not hide a card whose
    /// claim resolves to a mechanical, operator-selected or provider-refusal
    /// route, and a refused fallback does not hide a runnable primary.
    /// </summary>
    private async IAsyncEnumerable<TaskDto> ExceptHeldModelRoutesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IAsyncEnumerable<TaskDto> readyInClaimOrder,
        string runnerId,
        DateTime now,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var task in readyInClaimOrder.WithCancellation(ct))
        {
            var held = await ReadHeldModelRoutesAsync(connection, transaction, task.TaskId, runnerId, now, ct);
            if (held.Count > 0
                && await ReadEffectiveModelRouteAsync(connection, transaction, task.TaskId, runnerId, ct) is { Model: { } model } route
                && held.Contains((route.Provider.Trim().ToLowerInvariant(), model.Trim().ToLowerInvariant())))
                continue;
            yield return task;
        }
    }

    /// <summary>
    /// The task's model holds on this runner that no accepted probe observed
    /// after the refusal has cleared. Provider and model are lower case.
    /// </summary>
    private static async Task<HashSet<(string Provider, string Model)>> ReadHeldModelRoutesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string taskId,
        string runnerId,
        DateTime now,
        CancellationToken ct)
    {
        var held = new HashSet<(string Provider, string Model)>();
        await using var command = Command(connection, """
            SELECT DISTINCT lower(json_extract(held.payload_json, '$.provider')),
                            lower(json_extract(held.payload_json, '$.model'))
              FROM events held
             WHERE held.kind = 'execution.model-capability-held'
               AND held.task_id = $task
               AND json_extract(held.payload_json, '$.runnerId') = $runner
               AND NOT EXISTS (
                   SELECT 1 FROM runner_capabilities recovery
                    WHERE recovery.runner_id = $runner
                      AND recovery.capability_key =
                          'model-acceptance:' || json_extract(held.payload_json, '$.provider')
                          || ':' || json_extract(held.payload_json, '$.model')
                      AND recovery.advertised_status = 'ready'
                      AND recovery.credential_observed_at > held.occurred_at
                      AND recovery.fresh_until > $now);
            """, transaction, ("$task", taskId), ("$runner", runnerId), ("$now", Iso(now)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                held.Add((reader.GetString(0), reader.GetString(1)));
        return held;
    }

    /// <summary>
    /// One project's claim verdict for one poll. A legacy project (no placement
    /// row) is admitted on the host-level capability admission.
    /// </summary>
    private sealed record ClaimPlacementVerdict(
        string ProjectId,
        string Reason,
        ProjectPlacementDto? Placement,
        CapabilityAdmission? Admission);

    /// <summary>The smaller of the placement and the Studio project parallelism.</summary>
    private static async Task<int> ReadEffectiveProjectParallelismAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProjectPlacementDto placement,
        CancellationToken ct)
    {
        var configured = Convert.ToInt32(await ScalarAsync(connection, """
            SELECT COALESCE(max_parallelism, 1)
              FROM studio_project_settings WHERE project_id = $project;
            """, ct, transaction, ("$project", placement.ProjectId)) ?? 1,
            CultureInfo.InvariantCulture);
        return Math.Min(placement.MaxParallelism, Math.Clamp(configured, 1, 256));
    }

    /// <summary>
    /// F8: the pinned-runner and project-concurrency refusal of the claim path
    /// for the permit path. A project without a placement row keeps legacy
    /// routing, as on the claim path.
    /// </summary>
    private static async Task<string?> PermitPlacementRefusalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        string runnerId,
        CancellationToken ct)
    {
        var placement = await ReadProjectPlacementAsync(connection, transaction, projectId, ct);
        if (placement is null) return null;
        return ProjectPlacementAdmissionPolicy.PlacementRefusal(
            placement,
            runnerId,
            await CountProjectLeasesAsync(connection, transaction, projectId, ct),
            await ReadEffectiveProjectParallelismAsync(connection, transaction, placement, ct));
    }

    private static async Task<int> CountProjectLeasesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        CancellationToken ct)
        => Convert.ToInt32(await ScalarAsync(connection, """
            SELECT COUNT(*) FROM leases l
              JOIN tasks t ON t.id = l.task_id
             WHERE t.project_id = $project
               AND l.status IN ('active', 'process-unknown');
            """, ct, transaction, ("$project", projectId)) ?? 0, CultureInfo.InvariantCulture);
}

internal static class ProjectPlacementReasons
{
    public const string Matched = "matched";
    /// <summary>The project has no placement row and keeps legacy host routing.</summary>
    public const string LegacyRouting = "legacy-routing";
    public const string NoAdmissibleTask = "no-admissible-task";
}

internal static class ProjectPlacementSelection
{
    /// <summary>
    /// Walks ready tasks in claim order, evaluates each project at most once and
    /// stops reading at the first task whose project is admitted.
    /// </summary>
    public static async Task<(TaskDto? Task, TVerdict? Verdict)> SelectAsync<TVerdict>(
        IAsyncEnumerable<TaskDto> readyInClaimOrder,
        Func<string, Task<TVerdict>> evaluateProject,
        Func<TVerdict, bool> admits,
        Func<TaskDto, TVerdict, Task<bool>>? admitsTask = null)
        where TVerdict : class
    {
        var evaluated = new Dictionary<string, TVerdict>(StringComparer.Ordinal);
        await foreach (var candidate in readyInClaimOrder)
        {
            if (!evaluated.TryGetValue(candidate.ProjectId, out var verdict))
                evaluated[candidate.ProjectId] = verdict = await evaluateProject(candidate.ProjectId);
            if (admits(verdict) && (admitsTask is null || await admitsTask(candidate, verdict)))
                return (candidate, verdict);
        }
        return (null, null);
    }
}

internal static class ProjectPlacementAdmissionPolicy
{
    /// <summary>
    /// The project refusals every admission path shares: the claim, the
    /// host-permit listing and the permit acceptance (F8).
    /// </summary>
    public static string? PlacementRefusal(
        ProjectPlacementDto placement,
        string runnerId,
        int occupiedProjectSlots,
        int effectiveProjectParallelism)
    {
        if (placement.PinnedRunnerId is not null
            && !string.Equals(placement.PinnedRunnerId, runnerId, StringComparison.Ordinal))
            return "pinned-runner-mismatch";
        if (occupiedProjectSlots >= effectiveProjectParallelism)
            return "project-concurrency-full";
        return null;
    }

    public static string? Refusal(
        ProjectPlacementDto placement,
        string runnerId,
        int occupiedProjectSlots,
        int effectiveProjectParallelism,
        bool capacityAcknowledged,
        double? cpuPercent,
        int targetLoadPercent)
    {
        if (PlacementRefusal(placement, runnerId, occupiedProjectSlots, effectiveProjectParallelism) is { } refusal)
            return refusal;
        if (!capacityAcknowledged)
            return "capacity-version-unacknowledged";
        if (cpuPercent is >= 0 and <= 100 && cpuPercent > targetLoadPercent)
            return "host-load-above-target";
        return null;
    }
}
