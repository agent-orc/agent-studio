using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    private static bool IsAttachmentDigest(string? value)
        => value is { Length: 64 } && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private async Task<bool> IsCodingAttachmentHostAsync(SqliteConnection connection, SqliteTransaction transaction,
        string physicalHost, string runnerId, CodingRoleAttachmentTarget target, CancellationToken ct)
    {
        var observedHost = await ScalarAsync(connection, """
            SELECT r.host_id FROM runners r
            WHERE r.id = $observed AND r.status = 'active'
              AND NOT EXISTS (SELECT 1 FROM studio_host_lifecycle l WHERE l.host_id IN (r.host_id, $host)
                              AND l.permanently_deleted_at IS NOT NULL)
              AND (EXISTS (SELECT 1 FROM json_each(r.capabilities_json) WHERE value = $review)
                   OR EXISTS (SELECT 1 FROM principals p WHERE p.runner_id = r.id AND p.role = $gate
                              AND p.revoked_at IS NULL));
            """, ct, transaction, ("$observed", target.ObservedRunnerId), ("$host", physicalHost),
            ("$review", ReviewCapabilities.ReviewExecutor), ("$gate", RunnerCredentialRoles.Gate)) as string;
        if (observedHost is null || await ResolvePhysicalHostIdAsync(connection, transaction, observedHost, ct) != physicalHost
            || (await ReadPhysicalCapacityAsync(connection, transaction, physicalHost, ct))?.PhysicalReservation?.Resources is null)
            return false;

        var enrolment = await ReadHostEnrolmentAsync(connection, transaction, physicalHost, ct);
        if (enrolment is not null && (enrolment.Status != HostEnrolmentStatuses.Enrolled
            || enrolment.Roles.Any(role => role.Role == HostRoles.Coding && role.PrincipalId != runnerId)))
            return false;

        return await ScalarAsync(connection, """
            WITH hosts(id) AS (
                VALUES ($host) UNION ALL SELECT host_id FROM physical_host_siblings WHERE physical_host_id = $host
            )
            SELECT 1 FROM runners r
             WHERE r.id <> $runner AND r.host_id IN hosts AND r.status = 'active'
               AND EXISTS (SELECT 1 FROM json_each(r.capabilities_json) WHERE value = $executor)
            UNION ALL
            SELECT 1 FROM principals p
             WHERE p.runner_id <> $runner AND p.bound_host_id IN hosts AND p.revoked_at IS NULL AND p.role = $role
            LIMIT 1;
            """, ct, transaction, ("$host", physicalHost), ("$runner", runnerId),
            ("$executor", ReviewCapabilities.CodingExecutor), ("$role", RunnerCredentialRoles.Coding)) is null;
    }

    private async Task AddCodingAttachmentToHostEnrolmentAsync(SqliteConnection connection, SqliteTransaction transaction,
        string physicalHost, string runnerId, DateTime now, CancellationToken ct)
    {
        var current = await ReadHostEnrolmentAsync(connection, transaction, physicalHost, ct);
        if (current is null || current.Roles.Any(role => role.Role == HostRoles.Coding)) return;
        var envelope = current.Envelope with { CodingSlots = 1 };
        await ExecuteAsync(connection, """
            INSERT INTO host_enrolment_principals(principal_id, host_id, role)
            VALUES ($runner, $host, $role);
            UPDATE host_enrolments
               SET envelope_json = $envelope, generation = generation + 1, updated_at = $now
             WHERE host_id = $host;
            """, ct, transaction, ("$host", physicalHost), ("$runner", runnerId), ("$role", HostRoles.Coding),
            ("$envelope", JsonSerializer.Serialize(envelope)), ("$now", Iso(now)));
    }

    // Both the one-time code and the host's independently generated resume key
    // are required to reproduce the credential. The server persists only hashes.
    private static string AttachmentCredential(string enrolmentId, string code, string resumeKey)
    {
        var secret = HMACSHA256.HashData(Convert.FromHexString(resumeKey), Encoding.UTF8.GetBytes(code.Trim()));
        return $"ats_{enrolmentId[4..]}.{Convert.ToHexStringLower(secret)}";
    }

    private static async Task<IssuedPrincipalCredential?> ResumeCodingAttachmentAsync(SqliteConnection connection,
        SqliteTransaction transaction, PrincipalDto? principal, string credential, DateTime now, CancellationToken ct)
    {
        if (principal is not { RevokedAt: null, Role: RunnerCredentialRoles.Coding }) return null;
        TryCredentialId(credential, out var credentialId);
        await using var command = Command(connection, """
            SELECT secret_hash, created_at, expires_at FROM principal_credentials
            WHERE credential_id = $id AND principal_id = $principal AND revoked_at IS NULL
              AND (expires_at IS NULL OR expires_at > $now);
            """, transaction, ("$id", credentialId), ("$principal", principal.PrincipalId), ("$now", Iso(now)));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !FixedTimeHashEquals(credential, reader.GetString(0))) return null;
        return new IssuedPrincipalCredential(principal, credential, Parse(reader.GetString(1)),
            ExpiresAt: reader.IsDBNull(2) ? null : Parse(reader.GetString(2)));
    }
}
