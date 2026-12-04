using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static async Task<string> ResolvePhysicalHostIdAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string hostId, CancellationToken ct)
        => await ScalarAsync(connection, """
            SELECT physical_host_id FROM physical_host_siblings WHERE host_id = $host;
            """, ct, transaction, ("$host", hostId)) as string ?? hostId;

    private static async Task<RuntimeCapacitySettingsDto?> ReadPhysicalCapacityAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string hostId, CancellationToken ct)
        => await ReadRuntimeCapacitySettingsAsync(connection, transaction,
            await ResolvePhysicalHostIdAsync(connection, transaction, hostId, ct), ct);

    private static RuntimeCapacitySettingsDto? CapacityForRoleHost(RuntimeCapacitySettingsDto? capacity, string hostId)
        => capacity?.PhysicalReservation is null
            ? capacity
            : capacity with { HostId = hostId, PhysicalHostId = capacity.HostId };

    private async Task<HostReservationOccupancy> ReadHostReservationsAsync(SqliteConnection connection,
        SqliteTransaction transaction, string hostId, bool physical, CancellationToken ct, bool includeSiblings = true)
    {
        await using var command = Command(connection, """
            WITH hosts(id) AS (
                VALUES ($host)
                UNION ALL SELECT host_id FROM physical_host_siblings
                           WHERE $includeSiblings AND physical_host_id = $host
            ), occupancy(role, half_cores, legacy_grant, active_merge, attempt_id, active_author_check) AS (
                SELECT 'coding', COALESCE(run.reservation_half_cores, $coding), 0, 0, run.id, 0
                  FROM leases l JOIN runs run ON run.id = l.run_id JOIN runners r ON r.id = l.runner_id
                 WHERE COALESCE(run.coding_host_id, r.host_id) IN hosts
                   AND l.status IN ('active', 'process-unknown')
                UNION ALL
                SELECT CASE WHEN a.status <> 'leased' OR a.expires_at <= $now THEN 'review-unknown' ELSE 'review' END,
                       COALESCE(a.reservation_half_cores, $review), 0, 0, a.id, 0
                  FROM review_attempts a
                 WHERE a.host_id IN hosts AND (a.status IN ('leased', 'process-unknown')
                    OR ($physical AND a.status = 'reported' AND a.cleaned_at IS NULL
                        AND EXISTS (SELECT 1 FROM physical_launch_grants WHERE attempt_id = a.id)))
                UNION ALL
                SELECT CASE WHEN a.state = 'live' THEN 'post' ELSE 'post-unknown' END,
                       COALESCE(NULLIF(a.grant_half_cores, 0), $post), 0, 0, a.id,
                       a.state = 'live' AND EXISTS (SELECT 1 FROM author_checks c WHERE c.attempt_id = a.id)
                  FROM post_work_attempts a
                 WHERE a.host_id IN hosts AND (a.state = 'live' OR (a.contained_at IS NULL AND (a.state = 'revoked'
                    -- For author checks, a lost attempt with a receipt has passed the containment release policy.
                    OR (a.state = 'lost' AND NOT EXISTS (
                        SELECT 1 FROM author_checks c
                         WHERE c.id = a.subject_id AND c.attempt_id = a.id AND c.receipt_json IS NOT NULL
                    ))
                    OR ($physical AND a.state = 'reported' AND json_extract(a.report_json, '$.cleanupStatus') = 'dirty'))))
                UNION ALL
                SELECT CASE WHEN a.state IN ('claimed','materializing','running','reporting','cleaning')
                            THEN 'gate' ELSE 'gate-unknown' END,
                       COALESCE(NULLIF(a.grant_half_cores, 0), $gate), a.grant_half_cores > 0,
                       s.subject_kind = 'merge' AND a.expires_at > $now
                       AND a.state IN ('claimed','materializing','running','reporting','cleaning'), a.id, 0
                  FROM gate_attempts a JOIN gate_subjects s ON s.id = a.subject_id
                 WHERE a.host_id IN hosts AND a.cleaned_at IS NULL
                   AND a.state IN ('claimed','materializing','running','reporting','cleaning',
                                   'infra-retry','infra-failed','timed-out','cancelled','passed','product-failed')
            )
            SELECT count(*) FILTER (WHERE role = 'coding'),
                   count(*) FILTER (WHERE role = 'review' OR ($physical AND role = 'review-unknown')),
                   count(*) FILTER (WHERE role = 'post' OR ($physical AND role = 'post-unknown')),
                   count(*) FILTER (WHERE role = 'gate' OR ($physical AND role = 'gate-unknown')),
                   count(*) FILTER (WHERE role = 'gate' AND legacy_grant),
                   COALESCE(sum(occupancy.half_cores), 0),
                   count(*) FILTER (WHERE active_merge) > 0,
                   COALESCE(sum(g.memory_bytes), 0), COALESCE(sum(g.tasks_max), 0),
                   count(*) FILTER (WHERE g.attempt_id IS NULL),
                   count(*) FILTER (WHERE active_author_check) > 0
              FROM occupancy LEFT JOIN physical_launch_grants g ON g.attempt_id = occupancy.attempt_id;
            """, transaction, ("$host", hostId), ("$now", Iso(UtcNow)), ("$includeSiblings", includeSiblings),
            ("$coding", PhysicalHostReservationPolicy.LegacyCodingHalfCores),
            ("$review", PhysicalHostReservationPolicy.LegacyReviewHalfCores),
            ("$post", PhysicalHostReservationPolicy.LegacyPostHalfCores),
            ("$gate", PhysicalHostReservationPolicy.LegacyUnweightedGateHalfCores),
            ("$physical", physical ? 1 : 0));
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
            reader.GetInt32(4), reader.GetInt64(5), reader.GetBoolean(6),
            reader.GetInt64(7), reader.GetInt64(8), reader.GetInt32(9), reader.GetBoolean(10));
    }

    private static async Task ValidatePhysicalReservationUpdateAsync(SqliteConnection connection,
        SqliteTransaction transaction, string hostId, PhysicalReservationProfile? previous,
        PhysicalReservationProfile? profile, CancellationToken ct)
    {
        var parent = await ResolvePhysicalHostIdAsync(connection, transaction, hostId, ct);
        if (parent != hostId)
            throw new TaskServerConflictException("physical-host-sibling", $"Update capacity on physical host '{parent}'.");
        if (profile is null) return;
        if (profile.CpuHalfCores is < 1 or > 8192 || profile.BridgeGateHalfCores < 0
            || profile.BridgeGateHalfCores > profile.CpuHalfCores
            || new[] { profile.CodingHalfCores, profile.ReviewHalfCores, profile.PostHalfCores, profile.GateHalfCores }
                .Any(charge => charge is < 1 or > 512)
            || profile.SiblingHostIds is null || profile.SiblingHostIds.Count > 64
            || profile.SiblingHostIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 160 || id.Trim() != id
                || id == hostId)
            || profile.SiblingHostIds.Distinct(StringComparer.Ordinal).Count() != profile.SiblingHostIds.Count)
            throw new ArgumentException("Physical reservation has an invalid ceiling, role charge or sibling host id.");
        if (profile.Resources is { } resources
            && (resources.MemoryBytes is < 1 or > (1L << 50)
                || resources.TasksMax is < 1 or > 1_000_000
                || resources.MemoryBytesPerHalfCore < 4096
                || resources.MemoryBytesPerHalfCore > resources.MemoryBytes
                || resources.MemoryBytesPerHalfCore % 4096 != 0
                || resources.TasksPerHalfCore is < 1 or > 1_000_000
                || resources.BridgeGateMemoryBytes < 0 || resources.BridgeGateMemoryBytes > resources.MemoryBytes
                || resources.BridgeGateTasksMax < 0 || resources.BridgeGateTasksMax > resources.TasksMax
                || (profile.BridgeGateHalfCores > 0
                    && (resources.BridgeGateMemoryBytes == 0 || resources.BridgeGateTasksMax == 0))))
            throw new ArgumentException("Physical launch limits have an invalid memory, tasks or bridge reserve.");
        if (previous?.Resources is not null && profile.Resources is null)
            throw new TaskServerConflictException("physical-launch-limits-required", "Retain launch limits on an enforced allocation.");
        if (previous is not null && previous.SiblingHostIds.Except(profile.SiblingHostIds, StringComparer.Ordinal).Any())
            throw new TaskServerConflictException("physical-host-sibling-bound", "Existing sibling bindings must be retained.");
        foreach (var sibling in profile.SiblingHostIds.Except(previous?.SiblingHostIds ?? [], StringComparer.Ordinal))
        {
            if (await ResolvePhysicalHostIdAsync(connection, transaction, sibling, ct) != sibling
                || (await ReadRuntimeCapacitySettingsAsync(connection, transaction, sibling, ct))?.PhysicalReservation is not null)
                throw new TaskServerConflictException("physical-host-sibling-bound",
                    $"Host '{sibling}' already belongs to a physical allocation.");
        }
    }

    private static async Task SavePhysicalHostSiblingsAsync(SqliteConnection connection,
        SqliteTransaction transaction, string hostId, PhysicalReservationProfile? profile, CancellationToken ct)
    {
        if (profile is null) return;
        await ExecuteAsync(connection, """
            INSERT INTO physical_host_siblings(host_id, physical_host_id)
            SELECT value, $host FROM json_each($siblings) WHERE 1
            ON CONFLICT(host_id) DO NOTHING;
            """, ct, transaction, ("$host", hostId), ("$siblings", JsonSerializer.Serialize(profile.SiblingHostIds)));
    }

    private async Task<PhysicalHostReservationDecision> EvaluateReviewReservationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string hostId, string runnerId,
        long? appliedVersion, CancellationToken ct, bool physicalLaunchReady = false)
    {
        var capacity = await ReadPhysicalCapacityAsync(connection, transaction, hostId, ct);
        var occupied = await ReadHostReservationsAsync(connection, transaction, capacity?.HostId ?? hostId,
            capacity?.PhysicalReservation is not null, ct);
        return await EvaluateHostReservationAsync(connection, transaction, hostId, runnerId,
            ReservationRole.Review, appliedVersion, capacity, occupied, ct, physicalLaunchReady: physicalLaunchReady);
    }

    private async Task<PhysicalHostReservationDecision> EvaluateHostReservationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string hostId, string runnerId,
        ReservationRole role, long? appliedVersion, RuntimeCapacitySettingsDto? capacity,
        HostReservationOccupancy occupied, CancellationToken ct, int? requestedHalfCores = null,
        string? gateSubjectKind = null, bool physicalLaunchReady = false)
    {
        HostEnrolmentDto? enrolment = null;
        string? owner = null;
        var localOccupancy = occupied;
        if (role is ReservationRole.Coding or ReservationRole.Review)
        {
            enrolment = await ReadHostEnrolmentAsync(connection, transaction, hostId, ct);
            if (enrolment is not null && capacity?.PhysicalReservation is not null && hostId != capacity.HostId)
                localOccupancy = await ReadHostReservationsAsync(connection, transaction, hostId, true, ct,
                    includeSiblings: false);
            if (enrolment is null)
                owner = await ScalarAsync(connection, """
                    SELECT host_id FROM host_enrolment_principals WHERE principal_id = $principal;
                    """, ct, transaction, ("$principal", runnerId)) as string;
        }
        var root = capacity?.PhysicalReservation is not null
            ? hostId == capacity.HostId && (role is ReservationRole.Coding or ReservationRole.Review)
                ? enrolment : await ReadHostEnrolmentAsync(connection, transaction, capacity.HostId, ct)
            : null;
        return PhysicalHostReservationPolicy.Decide(capacity, appliedVersion, role, occupied, enrolment, root,
            localOccupancy, runnerId, owner, hostId, requestedHalfCores, gateSubjectKind, physicalLaunchReady);
    }

    private static Task SavePhysicalLaunchGrantAsync(SqliteConnection connection, SqliteTransaction transaction,
        string attemptId, PhysicalHostGrant? grant, CancellationToken ct)
        => grant?.Limits is not { } limits ? Task.CompletedTask : ExecuteAsync(connection, """
            INSERT INTO physical_launch_grants(attempt_id, host_id, allocation_version, half_cores, memory_bytes, tasks_max)
            VALUES ($id, $host, $version, $cpu, $memory, $tasks);
            """, ct, transaction, ("$id", attemptId), ("$host", grant.HostId),
            ("$version", grant.AllocationVersion), ("$cpu", grant.HalfCores), ("$memory", limits.MemoryBytes),
            ("$tasks", limits.TasksMax));

    private static async Task<PhysicalHostGrant?> ReadPhysicalLaunchGrantAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string attemptId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT host_id, allocation_version, half_cores, memory_bytes, tasks_max
            FROM physical_launch_grants WHERE attempt_id = $id;
            """, transaction, ("$id", attemptId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2),
                new(reader.GetInt64(3), reader.GetInt32(4))) : null;
    }

    private static async Task ApplyPhysicalReservationMigrationAsync(SqliteConnection connection, CancellationToken ct)
    {
        await EnsureColumnAsync(connection, "runtime_capacity_settings", "physical_reservation_json", "TEXT", ct);
        await EnsureColumnAsync(connection, "post_work_attempts", "contained_at", "TEXT", ct);
        await EnsureColumnAsync(connection, "runs", "reservation_half_cores", "INTEGER", ct);
        await EnsureColumnAsync(connection, "runs", "reservation_version", "INTEGER", ct);
        await EnsureColumnAsync(connection, "review_attempts", "reservation_half_cores", "INTEGER", ct);
        await EnsureColumnAsync(connection, "review_attempts", "reservation_version", "INTEGER", ct);
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS physical_launch_grants(
                attempt_id TEXT PRIMARY KEY,
                host_id TEXT NOT NULL,
                allocation_version INTEGER NOT NULL,
                half_cores INTEGER NOT NULL,
                memory_bytes INTEGER NOT NULL,
                tasks_max INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS physical_host_siblings(
                host_id TEXT PRIMARY KEY,
                physical_host_id TEXT NOT NULL REFERENCES runtime_capacity_settings(host_id)
            );
            CREATE INDEX IF NOT EXISTS ix_physical_host_siblings_parent
                ON physical_host_siblings(physical_host_id);
            """, ct);
    }
}
