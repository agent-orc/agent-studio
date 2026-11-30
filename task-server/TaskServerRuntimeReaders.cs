using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

public sealed partial class TaskServerStore
{
    internal static Task ApplyRuntimeReaderMigrationAsync(SqliteConnection connection, CancellationToken ct)
        => ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS runtime_reader_instances (
                runner_id TEXT NOT NULL,
                instance_id TEXT NOT NULL,
                release_identity_json TEXT,
                capabilities_json TEXT NOT NULL,
                PRIMARY KEY (runner_id, instance_id)
            );
            """, ct);

    private static Task RememberReplacedRuntimeReaderAsync(SqliteConnection connection, SqliteTransaction transaction,
        string runnerId, string nextInstance, CancellationToken ct)
        => ExecuteAsync(connection, """
            INSERT OR IGNORE INTO runtime_reader_instances(runner_id, instance_id, release_identity_json, capabilities_json)
            SELECT id, instance_id, release_identity_json, capabilities_json FROM runners
             WHERE id = $id AND instance_id <> $next;
            """, ct, transaction, ("$id", runnerId), ("$next", nextInstance));

    public async Task<RuntimeReaderCohort> ReadRuntimeReadersAsync(CancellationToken ct)
    {
        var release = TaskServerBuildIdentity.Current;
        var readers = new List<RuntimeReaderIdentity>
        {
            new(RuntimeReaderRoles.TaskServer, _serverId, release.Release, release.GitSha, null,
                Status().Protocol.Capabilities ?? []),
        };
        await using var connection = await OpenReadyAsync(ct);
        // One SQLite read snapshot for eligibility and every unresolved worker, including
        // a worker whose daemon registration was replaced during a drain.
        await using var command = Command(connection, """
            WITH participating (runner_id, instance_id, role) AS (
                SELECT id, instance_id, 'runner' FROM runners r
                 WHERE status = 'active' AND NOT EXISTS
                     (SELECT 1 FROM json_each(r.capabilities_json) WHERE value IN ('integration-executor', 'gate-executor'))
                UNION
                SELECT runner_id, instance_id, 'runner' FROM leases WHERE status IN ('active', 'process-unknown')
                UNION
                SELECT executor_id, instance_id, 'runner' FROM review_attempts
                 WHERE status IN ('leased', 'process-unknown', 'reported', 'cleanup-failed')
                UNION
                SELECT id, instance_id, 'gate' FROM runners r
                 WHERE status = 'active' AND EXISTS
                     (SELECT 1 FROM json_each(r.capabilities_json) WHERE value = 'gate-executor')
                UNION
                SELECT executor_id, instance_id, 'gate' FROM gate_attempts
                 WHERE cleaned_at IS NULL AND state IN
                     ('claimed', 'materializing', 'running', 'reporting', 'cleaning', 'infra-retry')
            )
            SELECT p.runner_id, p.instance_id, p.role,
                   COALESCE(r.release_identity_json, old.release_identity_json),
                   COALESCE(r.capabilities_json, old.capabilities_json, '[]'),
                   COALESCE((SELECT json_group_array(json_array(capability_key, advertised_status, health_state,
                                       version, fresh_until > $now)) FROM runner_capabilities c
                              WHERE c.runner_id = p.runner_id AND c.advertised_instance_id = p.instance_id), '[]')
              FROM participating p
              LEFT JOIN runners r ON r.id = p.runner_id AND r.instance_id = p.instance_id
              LEFT JOIN runtime_reader_instances old ON old.runner_id = p.runner_id AND old.instance_id = p.instance_id
             WHERE p.runner_id IS NOT NULL AND p.instance_id IS NOT NULL;
            """, ("$now", Iso(UtcNow)));
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            var identity = ReadReleaseIdentity(rows, 3);
            var capabilities = JsonSerializer.Deserialize<string[]>(rows.GetString(4)) ?? [];
            var advertised = JsonSerializer.Deserialize<JsonElement[]>(rows.GetString(5)) ?? [];
            readers.Add(new(rows.GetString(2), rows.GetString(0) + "/" + rows.GetString(1),
                identity?.ReleaseId, identity?.Commit, identity?.ImageRef,
                [.. capabilities, .. advertised.Select(value => value.GetRawText())]));
        }
        return new(readers);
    }
}
