using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

/// <summary>
/// H9 (AGT-4405, D4 A): composes the coding-role claim barrier, the host
/// enrolment update and the principal revocation into one resumable removal
/// operation. Cleanup receipts from the existing host and issuer adapters are
/// tracked separately; an unreachable host stays cleanup-pending.
/// </summary>
public sealed partial class TaskServerStore
{
    private static async Task ApplyCodingRoleRemovalMigrationAsync(SqliteConnection connection, CancellationToken ct)
        => await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS coding_role_removals(
                operation_id TEXT PRIMARY KEY,
                host_id TEXT NOT NULL,
                runner_id TEXT NOT NULL UNIQUE,
                mode TEXT NOT NULL,
                state TEXT NOT NULL,
                reason TEXT NOT NULL,
                drain_requested_by TEXT NOT NULL,
                drain_requested_at TEXT NOT NULL,
                drain_deadline_at TEXT NOT NULL,
                revoked_by TEXT,
                revoked_at TEXT,
                completed_at TEXT,
                fenced_runs_json TEXT NOT NULL DEFAULT '[]'
            );
            CREATE INDEX IF NOT EXISTS ix_coding_role_removals_host
                ON coding_role_removals(host_id, drain_requested_at);
            CREATE TABLE IF NOT EXISTS coding_role_removal_receipts(
                operation_id TEXT NOT NULL REFERENCES coding_role_removals(operation_id),
                kind TEXT NOT NULL,
                outcome TEXT NOT NULL,
                detail TEXT,
                recorded_by TEXT,
                recorded_at TEXT,
                PRIMARY KEY(operation_id, kind)
            );
            """, ct);

    /// <summary>
    /// Stops new coding claims for the host's enrolled coding role. An owner or
    /// a delegated operator may start it; a repeat returns the open operation.
    /// </summary>
    public async Task<CodingRoleRemovalDto> StartCodingRoleDrainAsync(
        string hostId, StartCodingRoleDrainRequest request, string actorId, CancellationToken ct,
        string? studioSessionToken = null)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(request?.Reason)) throw new ArgumentException("A drain reason is required.");
        if (CodingRoleRemovalPolicy.ValidateDrainDeadline(request.DeadlineMinutes) is { } invalid)
            throw new ArgumentException(invalid);
        string? operationId = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            actorId = await AuthorizeCodingRoleRemovalAsync(connection, transaction, studioSessionToken,
                ownerRequired: false, actorId, ct);
            var runnerId = await EnrolledCodingRunnerAsync(connection, transaction, hostId, ct);
            operationId = runnerId is null
                ? await OpenCodingRoleRemovalAsync(connection, transaction, hostId, ct)
                  ?? await LatestCodingRoleRemovalAsync(connection, transaction, hostId, ct)
                : await ScalarAsync(connection, "SELECT operation_id FROM coding_role_removals WHERE runner_id = $runner;",
                    ct, transaction, ("$runner", runnerId)) as string;
            if (operationId is not null) return;
            if (runnerId is null)
                throw new TaskServerConflictException("coding-role-not-enrolled",
                    $"Host '{hostId}' has no enrolled coding role to drain.");
            operationId = await InsertCodingRoleRemovalAsync(connection, transaction, hostId, runnerId,
                CodingRoleRemovalModes.Graceful, request.Reason.Trim(), actorId,
                TimeSpan.FromMinutes(request.DeadlineMinutes ?? CodingRoleRemovalPolicy.DefaultDrainDeadline.TotalMinutes), ct);
            await AuditAsync(connection, transaction, actorId, "host.coding-role.drain-requested", "host", hostId,
                JsonSerializer.Serialize(new { operationId, runnerId, reason = request.Reason.Trim(), request.DeadlineMinutes }), ct);
        }, ct);
        return (await GetCodingRoleRemovalByIdAsync(operationId!, ct))!;
    }

    /// <summary>
    /// Owner-only. Graceful revocation requires a settled drain; emergency
    /// revocation fences the remaining attempts first. Enrolment update and
    /// principal revocation commit in one transaction; a retry is a no-op.
    /// </summary>
    public async Task<CodingRoleRemovalDto> RevokeCodingRoleAsync(
        string hostId, RevokeCodingRoleRequest request, string actorId, CancellationToken ct,
        string? studioSessionToken = null)
    {
        RequireWritable();
        if (string.IsNullOrWhiteSpace(request?.Reason)) throw new ArgumentException("A revocation reason is required.");
        if (!CodingRoleRemovalModes.IsValid(request.Mode)) throw new ArgumentException("Mode must be graceful or emergency.");
        string? operationId = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            actorId = await AuthorizeCodingRoleRemovalAsync(connection, transaction, studioSessionToken,
                ownerRequired: true, actorId, ct);
            var enrolled = await EnrolledCodingRunnerAsync(connection, transaction, hostId, ct);
            operationId = enrolled is null
                ? await OpenCodingRoleRemovalAsync(connection, transaction, hostId, ct)
                  ?? await LatestCodingRoleRemovalAsync(connection, transaction, hostId, ct)
                : await ScalarAsync(connection, "SELECT operation_id FROM coding_role_removals WHERE runner_id = $runner;",
                    ct, transaction, ("$runner", enrolled)) as string;
            var current = operationId is null ? null : await ReadCodingRoleRemovalRowAsync(connection, transaction, operationId, ct);
            var runnerId = current?.RunnerId ?? enrolled;
            if (runnerId is null)
                throw new TaskServerConflictException("coding-role-not-enrolled",
                    $"Host '{hostId}' has no enrolled coding role to revoke.");
            var facts = await ReadCodingRoleRemovalFactsAsync(connection, transaction, runnerId, ct);
            var decision = CodingRoleRemovalPolicy.DecideRevocation(current?.State, request.Mode, facts);
            if (decision.Action == CodingRoleRevocationAction.AlreadyRevoked) return;
            if (decision.Action == CodingRoleRevocationAction.Refused)
                throw new TaskServerConflictException(decision.Code!, decision.Message!);

            var now = UtcNow;
            operationId ??= await InsertCodingRoleRemovalAsync(connection, transaction, hostId, runnerId,
                request.Mode, request.Reason.Trim(), actorId, TimeSpan.Zero, ct);
            var fenced = decision.Action == CodingRoleRevocationAction.FenceAndRevoke
                ? await FenceCodingRoleAttemptsAsync(connection, transaction, runnerId, ct)
                : [];
            var principalId = await RevokeCodingRolePrincipalAsync(connection, transaction, hostId, runnerId, actorId, now, ct);
            await ExecuteAsync(connection, """
                UPDATE coding_role_removals
                   SET mode = $mode, state = $state, revoked_by = $actor, revoked_at = $now,
                       fenced_runs_json = $fenced
                 WHERE operation_id = $id;
                INSERT INTO coding_role_removal_receipts(operation_id, kind, outcome, detail, recorded_by, recorded_at)
                VALUES ($id, $taskServer, $recorded, $principal, $actor, $now)
                ON CONFLICT(operation_id, kind) DO NOTHING;
                """, ct, transaction, ("$id", operationId), ("$mode", request.Mode),
                ("$state", CodingRoleRemovalStates.CleanupPending), ("$actor", actorId), ("$now", Iso(now)),
                ("$fenced", JsonSerializer.Serialize(fenced)),
                ("$taskServer", CodingRoleRemovalReceiptKinds.TaskServerRevocation),
                ("$recorded", CodingRoleRemovalReceiptOutcomes.Recorded),
                ("$principal", principalId is null ? "no runner credential was issued" : $"revoked {principalId}"));
            foreach (var kind in CodingRoleRemovalReceiptKinds.Cleanup)
                await ExecuteAsync(connection, """
                    INSERT INTO coding_role_removal_receipts(operation_id, kind, outcome)
                    VALUES ($id, $kind, $pending)
                    ON CONFLICT(operation_id, kind) DO NOTHING;
                    """, ct, transaction, ("$id", operationId), ("$kind", kind),
                    ("$pending", CodingRoleRemovalReceiptOutcomes.Pending));
            await AuditAsync(connection, transaction, actorId, "host.coding-role.revoked", "host", hostId,
                JsonSerializer.Serialize(new { operationId, runnerId, principalId, request.Mode,
                    reason = request.Reason.Trim(), fencedRuns = fenced }), ct);
        }, ct);
        return (await GetCodingRoleRemovalByIdAsync(operationId!, ct))!;
    }

    /// <summary>
    /// Owner-only. Records the outcome of one cleanup adapter. Repeating the
    /// same outcome is a no-op; unreachable keeps the receipt open.
    /// </summary>
    public async Task<CodingRoleRemovalDto> RecordCodingRoleRemovalReceiptAsync(
        string hostId, RecordCodingRoleRemovalReceiptRequest request, string actorId, CancellationToken ct,
        string? studioSessionToken = null)
    {
        RequireWritable();
        ArgumentNullException.ThrowIfNull(request);
        string? operationId = null;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            actorId = await AuthorizeCodingRoleRemovalAsync(connection, transaction, studioSessionToken,
                ownerRequired: true, actorId, ct);
            operationId = await OpenCodingRoleRemovalAsync(connection, transaction, hostId, ct)
                ?? await LatestCodingRoleRemovalAsync(connection, transaction, hostId, ct)
                ?? throw new KeyNotFoundException($"Host '{hostId}' has no coding-role removal.");
            var current = (await ReadCodingRoleRemovalRowAsync(connection, transaction, operationId, ct))!;
            var receipts = await ReadCodingRoleRemovalReceiptsAsync(connection, transaction, operationId, ct);
            var existing = receipts.FirstOrDefault(receipt => receipt.Kind == request.Kind)?.Outcome;
            var outstanding = await OutstandingAttemptCredentialsAsync(connection, transaction, current.RunnerId, ct);
            if (CodingRoleRemovalPolicy.ValidateReceipt(current.State, request.Kind, request.Outcome, existing, outstanding)
                is { } refusal)
                throw refusal.Code is "invalid-receipt-kind" or "invalid-receipt-outcome" or "host-deletion-required"
                    ? new ArgumentException(refusal.Message)
                    : new TaskServerConflictException(refusal.Code, refusal.Message);
            if (existing == request.Outcome) return;
            var now = Iso(UtcNow);
            await ExecuteAsync(connection, """
                UPDATE coding_role_removal_receipts
                   SET outcome = $outcome, detail = $detail, recorded_by = $actor, recorded_at = $now
                 WHERE operation_id = $id AND kind = $kind;
                """, ct, transaction, ("$id", operationId), ("$kind", request.Kind), ("$outcome", request.Outcome),
                ("$detail", string.IsNullOrWhiteSpace(request.Detail) ? null : request.Detail.Trim()),
                ("$actor", actorId), ("$now", now));
            var outcomes = (await ReadCodingRoleRemovalReceiptsAsync(connection, transaction, operationId, ct))
                .ToDictionary(receipt => receipt.Kind, receipt => receipt.Outcome, StringComparer.Ordinal);
            var state = CodingRoleRemovalPolicy.StateAfterReceipts(outcomes);
            await ExecuteAsync(connection, """
                UPDATE coding_role_removals
                   SET state = $state,
                       completed_at = CASE WHEN $state = $completed THEN $now ELSE NULL END
                 WHERE operation_id = $id;
                """, ct, transaction, ("$id", operationId), ("$state", state),
                ("$completed", CodingRoleRemovalStates.Completed), ("$now", now));
            await AuditAsync(connection, transaction, actorId, "host.coding-role.cleanup-recorded", "host", hostId,
                JsonSerializer.Serialize(new { operationId, request.Kind, request.Outcome, state }), ct);
        }, ct);
        return (await GetCodingRoleRemovalByIdAsync(operationId!, ct))!;
    }

    /// <summary>The open removal of a host, or its latest tombstone.</summary>
    public async Task<CodingRoleRemovalDto?> GetCodingRoleRemovalAsync(string hostId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        var operationId = await OpenCodingRoleRemovalAsync(connection, null, hostId, ct)
            ?? await LatestCodingRoleRemovalAsync(connection, null, hostId, ct);
        return operationId is null ? null : await ReadCodingRoleRemovalAsync(connection, operationId, ct);
    }

    private async Task<CodingRoleRemovalDto?> GetCodingRoleRemovalByIdAsync(string operationId, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        return await ReadCodingRoleRemovalAsync(connection, operationId, ct);
    }

    private static async Task<string?> CodingRoleRemovalStateAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string runnerId, CancellationToken ct)
        => await ScalarAsync(connection, "SELECT state FROM coding_role_removals WHERE runner_id = $runner;",
            ct, transaction, ("$runner", runnerId)) as string;

    /// <summary>A removed coding identity never returns; replacements use a new identity.</summary>
    private static async Task RequireCodingIdentityNotRemovedAsync(SqliteConnection connection,
        SqliteTransaction transaction, string runnerId, CancellationToken ct)
    {
        if (await CodingRoleRemovalStateAsync(connection, transaction, runnerId, ct) is { } state
            && state != CodingRoleRemovalStates.Draining)
            throw new TaskServerConflictException("coding-role-removed",
                $"Coding identity '{runnerId}' was removed; enrol a new coding identity.");
    }

    private async Task<string> AuthorizeCodingRoleRemovalAsync(SqliteConnection connection,
        SqliteTransaction transaction, string? sessionToken, bool ownerRequired, string actorId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            // A management principal acts within delegated operator authority only.
            if (!ownerRequired) return actorId;
            throw new StudioAuthenticationException("authentication-required",
                "An installation owner session is required to revoke a coding role or record its cleanup.");
        }
        var session = await ResolveStudioSessionAsync(connection, transaction, sessionToken, ct, touch: false)
            ?? throw new StudioAuthenticationException("authentication-required", "A studio session is required.");
        if (session.EnrollmentOnly || session.User.MustChangePassword)
            throw new StudioAuthorizationException("owner-session-restricted", "Complete sign-in before changing a coding role.");
        if (ownerRequired && !StudioRolePolicy.MayAdministerIdentity(session.User.Role))
            throw new StudioAuthorizationException("owner-role-required",
                "Only an installation owner may revoke a coding role or record its cleanup.");
        if (!ownerRequired && session.User.Role is not (StudioUserRoles.Owner or StudioUserRoles.Operator))
            throw new StudioAuthorizationException("operator-role-required", "Only an owner or operator may drain a coding role.");
        return session.User.Id;
    }

    private static async Task<string?> EnrolledCodingRunnerAsync(SqliteConnection connection,
        SqliteTransaction transaction, string hostId, CancellationToken ct)
        => await ScalarAsync(connection, """
            SELECT p.principal_id FROM host_enrolment_principals p
              JOIN host_enrolments e ON e.host_id = p.host_id
             WHERE p.host_id = $host AND p.role = $role AND e.status = $enrolled;
            """, ct, transaction, ("$host", hostId), ("$role", HostRoles.Coding),
            ("$enrolled", HostEnrolmentStatuses.Enrolled)) as string;

    private static async Task<string?> OpenCodingRoleRemovalAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string hostId, CancellationToken ct)
        => await ScalarAsync(connection, """
            SELECT operation_id FROM coding_role_removals
             WHERE host_id = $host AND state <> $completed
             ORDER BY drain_requested_at DESC LIMIT 1;
            """, ct, transaction, ("$host", hostId), ("$completed", CodingRoleRemovalStates.Completed)) as string;

    private static async Task<string?> LatestCodingRoleRemovalAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string hostId, CancellationToken ct)
        => await ScalarAsync(connection, """
            SELECT operation_id FROM coding_role_removals
             WHERE host_id = $host ORDER BY drain_requested_at DESC LIMIT 1;
            """, ct, transaction, ("$host", hostId)) as string;

    private async Task<string> InsertCodingRoleRemovalAsync(SqliteConnection connection, SqliteTransaction transaction,
        string hostId, string runnerId, string mode, string reason, string actorId, TimeSpan deadline, CancellationToken ct)
    {
        var operationId = $"crr_{Guid.NewGuid():N}";
        var now = UtcNow;
        await ExecuteAsync(connection, """
            INSERT INTO coding_role_removals(
                operation_id, host_id, runner_id, mode, state, reason,
                drain_requested_by, drain_requested_at, drain_deadline_at)
            VALUES ($id, $host, $runner, $mode, $draining, $reason, $actor, $now, $deadline);
            """, ct, transaction, ("$id", operationId), ("$host", hostId), ("$runner", runnerId), ("$mode", mode),
            ("$draining", CodingRoleRemovalStates.Draining), ("$reason", reason), ("$actor", actorId),
            ("$now", Iso(now)), ("$deadline", Iso(now + deadline)));
        return operationId;
    }

    private static async Task<CodingRoleRemovalFacts> ReadCodingRoleRemovalFactsAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string runnerId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT
                (SELECT count(*) FROM leases WHERE runner_id = $runner AND status = 'active'),
                (SELECT count(*) FROM leases WHERE runner_id = $runner AND status = 'process-unknown')
              + (SELECT count(*) FROM runs r
                  WHERE r.runner_id = $runner AND r.status = 'process-unknown'
                    AND NOT EXISTS (SELECT 1 FROM leases l WHERE l.run_id = r.id AND l.status = 'process-unknown')),
                (SELECT count(*) FROM result_finalizations f JOIN runs r ON r.id = f.run_id
                  WHERE r.runner_id = $runner AND f.status = $retryable)
              + (SELECT count(*) FROM post_work_attempts WHERE executor_id = $runner AND state = 'live');
            """, transaction, ("$runner", runnerId), ("$retryable", nameof(ResultFinalizationStatus.Retryable)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new CodingRoleRemovalFacts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    /// <summary>Attempt credentials of this role that the existing issuer sweep has not yet retired.</summary>
    private static async Task<int> OutstandingAttemptCredentialsAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string runnerId, CancellationToken ct)
        => Convert.ToInt32(await ScalarAsync(connection, """
            SELECT count(*) FROM attempt_credential_issuances i JOIN runs r ON r.id = i.run_id
             WHERE r.runner_id = $runner
               AND (i.revoked_at IS NULL OR i.revocation_status IS NULL
                    OR i.revocation_status IN ('revocation-pending', 'explicit-revocation-pending')
                    OR i.revocation_status LIKE '%-root-delete-pending'
                    OR i.deletion_status = 'root-delete-pending');
            """, ct, transaction, ("$runner", runnerId)) ?? 0);

    /// <summary>Emergency path: fence every attempt the coding runner still holds.</summary>
    private async Task<IReadOnlyList<string>> FenceCodingRoleAttemptsAsync(SqliteConnection connection,
        SqliteTransaction transaction, string runnerId, CancellationToken ct)
    {
        var leases = new List<(string RunId, string TaskId, long Fence, string Status, string TaskState)>();
        await using (var command = Command(connection, """
            SELECT l.run_id, l.task_id, l.fence, l.status, t.state
              FROM leases l JOIN tasks t ON t.id = l.task_id
             WHERE l.runner_id = $runner AND l.status IN ('active', 'process-unknown')
             ORDER BY l.acquired_at;
            """, transaction, ("$runner", runnerId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                leases.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4)));
        foreach (var lease in leases)
        {
            // Only a task still held by this run returns to Ready; a card moved by a human stays where it is.
            await FenceRunAuthorityAsync(connection, transaction, lease.RunId, lease.TaskId,
                lease.TaskState == "3-progress" ? "2-ready" : lease.TaskState, ct);
            await AppendLifecycleEventAsync(connection, transaction, lease.RunId, lease.TaskId, lease.Fence,
                LifecycleEventKinds.RunnerUnavailable,
                new
                {
                    runnerId,
                    previousStatus = lease.Status,
                    observation = "The coding role was revoked in emergency mode. The attempt is fenced without containment proof; "
                        + "salvage only through an authorized reachable path.",
                }, ct);
        }
        await ExecuteAsync(connection, """
            UPDATE runs SET status = 'interrupted', finished_at = COALESCE(finished_at, $now)
             WHERE runner_id = $runner AND status IN ('running', 'stop-requested', 'process-unknown');
            """, ct, transaction, ("$runner", runnerId), ("$now", Iso(UtcNow)));
        return leases.Select(lease => lease.RunId).ToArray();
    }

    /// <summary>
    /// Removes only the coding binding from the host enrolment and revokes only
    /// the coding principal. Review and gate siblings keep their rows.
    /// </summary>
    private async Task<string?> RevokeCodingRolePrincipalAsync(SqliteConnection connection, SqliteTransaction transaction,
        string hostId, string runnerId, string actorId, DateTime now, CancellationToken ct)
    {
        var enrolment = await ReadHostEnrolmentAsync(connection, transaction, hostId, ct);
        if (enrolment is not null && enrolment.Roles.Any(role => role.Role == HostRoles.Coding && role.PrincipalId == runnerId))
        {
            var envelope = enrolment.Envelope with { CodingSlots = 0 };
            await ExecuteAsync(connection, """
                DELETE FROM host_enrolment_principals
                 WHERE host_id = $host AND principal_id = $runner AND role = $role;
                UPDATE host_enrolments
                   SET envelope_json = $envelope, generation = generation + 1, updated_at = $now
                 WHERE host_id = $host;
                """, ct, transaction, ("$host", hostId), ("$runner", runnerId), ("$role", HostRoles.Coding),
                ("$envelope", JsonSerializer.Serialize(envelope)), ("$now", Iso(now)));
            await AuditAsync(connection, transaction, actorId, "host.enrolment-updated", "host", hostId,
                JsonSerializer.Serialize(new { hostId, generation = enrolment.Generation + 1, removedRole = HostRoles.Coding,
                    runnerId, envelope }), ct);
        }
        string? principalId = null, role = null;
        await using (var command = Command(connection,
            "SELECT principal_id, role FROM principals WHERE runner_id = $runner;", transaction, ("$runner", runnerId)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
            {
                principalId = reader.GetString(0);
                role = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        if (principalId is null) return null;
        if (role is not (null or RunnerCredentialRoles.Coding))
            throw new TaskServerConflictException("sibling-credential-protected",
                $"Principal '{principalId}' holds the {role} role; a coding removal never revokes a sibling credential.");
        await RevokePrincipalInTransactionAsync(connection, transaction, principalId, actorId, now, ct);
        return principalId;
    }

    private sealed record CodingRoleRemovalRow(
        string OperationId, string HostId, string RunnerId, string Mode, string State, string Reason,
        string DrainRequestedBy, DateTime DrainRequestedAt, DateTime DrainDeadlineAt, string? RevokedBy,
        DateTime? RevokedAt, DateTime? CompletedAt, IReadOnlyList<string> FencedRuns);

    private static async Task<CodingRoleRemovalRow?> ReadCodingRoleRemovalRowAsync(SqliteConnection connection,
        SqliteTransaction? transaction, string operationId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT operation_id, host_id, runner_id, mode, state, reason, drain_requested_by, drain_requested_at,
                   drain_deadline_at, revoked_by, revoked_at, completed_at, fenced_runs_json
              FROM coding_role_removals WHERE operation_id = $id;
            """, transaction, ("$id", operationId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new CodingRoleRemovalRow(reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
            Parse(reader.GetString(7)), Parse(reader.GetString(8)),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : Parse(reader.GetString(10)),
            reader.IsDBNull(11) ? null : Parse(reader.GetString(11)),
            JsonSerializer.Deserialize<string[]>(reader.GetString(12)) ?? []);
    }

    private static async Task<IReadOnlyList<CodingRoleRemovalReceiptDto>> ReadCodingRoleRemovalReceiptsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string operationId, CancellationToken ct)
    {
        var receipts = new List<CodingRoleRemovalReceiptDto>();
        await using var command = Command(connection, """
            SELECT kind, outcome, detail, recorded_by, recorded_at
              FROM coding_role_removal_receipts WHERE operation_id = $id ORDER BY kind;
            """, transaction, ("$id", operationId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            receipts.Add(new CodingRoleRemovalReceiptDto(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : Parse(reader.GetString(4))));
        return receipts;
    }

    private async Task<CodingRoleRemovalDto?> ReadCodingRoleRemovalAsync(SqliteConnection connection,
        string operationId, CancellationToken ct)
    {
        if (await ReadCodingRoleRemovalRowAsync(connection, null, operationId, ct) is not { } row) return null;
        var facts = await ReadCodingRoleRemovalFactsAsync(connection, null, row.RunnerId, ct);
        return new CodingRoleRemovalDto(row.OperationId, row.HostId, row.RunnerId, row.Mode, row.State, row.Reason,
            row.DrainRequestedBy, row.DrainRequestedAt, row.DrainDeadlineAt,
            row.State == CodingRoleRemovalStates.Draining
                && CodingRoleRemovalPolicy.DrainDeadlinePassed(row.DrainDeadlineAt, UtcNow),
            row.RevokedBy, row.RevokedAt, row.CompletedAt, facts.LiveAttempts, facts.ProcessUnknownAttempts,
            facts.UnsettledResults, await OutstandingAttemptCredentialsAsync(connection, null, row.RunnerId, ct),
            row.FencedRuns, await ReadCodingRoleRemovalReceiptsAsync(connection, null, row.OperationId, ct));
    }
}
