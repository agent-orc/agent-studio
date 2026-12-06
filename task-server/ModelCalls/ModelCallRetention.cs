using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    private const long DayMs = 86_400_000;
    private const int ExpiryBatch = 2_000;

    private static async Task<long> ReadSealedBeforeAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken ct, ProjectDto? project = null)
    {
        await using var read = Command(connection, transaction, """
            SELECT MAX(before_ms, COALESCE((SELECT before_ms FROM model_call_project_erasure
              WHERE workspace_id = $workspace AND project_id = $project), 0))
            FROM model_call_seal WHERE singleton = 1;
            """, ("$workspace", project?.WorkspaceId), ("$project", project?.ProjectId));
        return (long)(await read.ExecuteScalarAsync(ct))!;
    }

    private static async Task<bool> IsSealedAliasAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProjectDto project, string? alias, CancellationToken ct)
    {
        if (alias is null) return false;
        await using var read = Command(connection, transaction, """
            SELECT 1 FROM model_call_alias_seal WHERE workspace_id = $workspace AND project_id = $project AND alias = $alias;
            """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$alias", alias));
        return await read.ExecuteScalarAsync(ct) is not null;
    }

    internal async Task<bool> ExpireAsync(int days, CancellationToken ct)
    {
        if (days is < 30 or > 365) throw new ArgumentOutOfRangeException(nameof(days));
        if (!File.Exists(Path.Combine(options.Value.ResolveDataDirectory(), "model-calls.sqlite"))) return false;

        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            var cutoff = Math.Max(await ReadSealedBeforeAsync(connection, transaction, ct), (now / DayMs - days) * DayMs);
            await using (var stage = Command(connection, transaction, """
                UPDATE model_call_seal SET before_ms = $cutoff WHERE singleton = 1;
                CREATE TEMP TABLE expiry_calls AS
                    SELECT id, workspace_id, project_id, fingerprint FROM model_call
                     WHERE happened_at_ms < $cutoff ORDER BY happened_at_ms, id LIMIT $batch;
                CREATE UNIQUE INDEX temp.expiry_call_ids ON expiry_calls(id);
                """, ("$cutoff", cutoff), ("$batch", ExpiryBatch)))
                await stage.ExecuteNonQueryAsync(ct);

            await using (var fold = Command(connection, transaction, RollupFold))
                await fold.ExecuteNonQueryAsync(ct);
            await using var erase = Command(connection, transaction, ExpiryDelete,
                ("$cutoff", cutoff), ("$now", now), ("$aliasUntil", now + 30 * DayMs), ("$batch", ExpiryBatch));
            var removed = (long)(await erase.ExecuteScalarAsync(ct))!;
            transaction.Commit();
            return removed != 0;
        }
        finally { writer.Release(); }
    }

    // A linked live response owns the rollup contribution. A sealed alias prevents later promotion of a second copy.
    // The existing window-relative Explorer deduplication remains independent of this additive projection.
    private static readonly string RollupFold = $"""
        CREATE TEMP TABLE expiry_fold AS
        SELECT c.workspace_id, c.project_id, c.task_id, c.happened_at_ms / {DayMs} * {DayMs} AS day_ms,
               CASE WHEN c.run >= {ReviewRunOffset} AND c.run < {SessionRun} THEN 'review'
                    WHEN c.card = 'PROJECT-SHARED' THEN 'shared' ELSE 'unknown' END AS card_class,
               CASE WHEN live.call_id IS NOT NULL THEN 'runner' ELSE 'unknown' END AS host_role,
               COALESCE(r.model, 'unknown') AS model, COALESCE(r.reasoning_level, 'unknown') AS level,
               COALESCE(json_extract(provenance.provenance_json, '$.StepId'), 'unknown') AS step,
               COALESCE(CAST(json_extract(provenance.provenance_json, '$.Trigger.Cause') AS TEXT), 'unknown') AS cause,
               r.kind, {PriceStatus} AS coverage, COALESCE({KnownTokens}, 0) AS known,
               r.total_tokens IS NULL AS missing, ({PriceNanos}) IS NOT NULL AS priced,
               CASE WHEN ({PriceNanos}) IS NULL THEN COALESCE({KnownTokens}, 0) ELSE 0 END AS unpriced,
               COALESCE({PriceNanos}, 0) AS nanos
          FROM expiry_calls expired
          CROSS JOIN model_call c ON c.id = expired.id
          JOIN model_call_revision r ON r.call_id = c.id AND r.revision = c.current_revision
          {CurrentPrices}
          LEFT JOIN codex_live_call live ON live.call_id = c.id
          LEFT JOIN codex_live_call owner ON owner.historical_id = c.id
          LEFT JOIN model_call_provenance provenance ON provenance.stream_id = live.stream_id
         WHERE owner.call_id IS NULL
           AND c.shadowed_in_rollup = 0;
        INSERT INTO model_call_daily
        SELECT workspace_id, project_id, day_ms, card_class, host_role, model, level, step, cause, kind, coverage,
               COUNT(*), SUM(known), SUM(missing), SUM(priced), SUM(unpriced), SUM(nanos)
          FROM expiry_fold GROUP BY 1,2,3,4,5,6,7,8,9,10,11
        ON CONFLICT DO UPDATE SET
            responses = responses + excluded.responses, known_tokens = known_tokens + excluded.known_tokens,
            missing_usage = missing_usage + excluded.missing_usage, priced_responses = priced_responses + excluded.priced_responses,
            unpriced_tokens = unpriced_tokens + excluded.unpriced_tokens, usd_nanos = usd_nanos + excluded.usd_nanos;
        INSERT INTO model_call_card_lifecycle
        SELECT workspace_id, project_id, task_id, COUNT(*), SUM(known), SUM(missing), SUM(priced), SUM(unpriced), SUM(nanos)
          FROM expiry_fold WHERE task_id <> '' GROUP BY 1,2,3
        ON CONFLICT DO UPDATE SET
            responses = responses + excluded.responses, known_tokens = known_tokens + excluded.known_tokens,
            missing_usage = missing_usage + excluded.missing_usage, priced_responses = priced_responses + excluded.priced_responses,
            unpriced_tokens = unpriced_tokens + excluded.unpriced_tokens, usd_nanos = usd_nanos + excluded.usd_nanos;
        DROP TABLE expiry_fold;
        """;

    private const string DeleteCalls = """
        UPDATE codex_live_call SET historical_id = NULL WHERE historical_id IN (SELECT id FROM expiry_calls);
        DELETE FROM codex_live_call WHERE call_id IN (SELECT id FROM expiry_calls);
        DELETE FROM model_call_alias WHERE call_id IN (SELECT id FROM expiry_calls);
        DELETE FROM model_call_wait_evidence WHERE call_id IN (SELECT id FROM expiry_calls);
        DELETE FROM model_call_price_repair WHERE call_id IN (SELECT id FROM expiry_calls);
        DELETE FROM one_shot_call_source WHERE call_id IN (SELECT id FROM expiry_calls);
        DELETE FROM model_call_revision WHERE call_id IN (SELECT id FROM expiry_calls);
        DELETE FROM model_call WHERE id IN (SELECT id FROM expiry_calls);
        """;

    private const string DeleteSources = """
        DELETE FROM codex_call_conflict WHERE stream_id IN (SELECT id FROM expiry_streams);
        DELETE FROM codex_call_delivery WHERE stream_id IN (SELECT id FROM expiry_streams);
        DELETE FROM model_call_provenance WHERE stream_id IN (SELECT id FROM expiry_streams);
        DELETE FROM model_call_review_run WHERE attempt_id IN (
            SELECT stream.run_id FROM expiry_streams expired JOIN codex_call_stream stream ON stream.id = expired.id
             WHERE NOT EXISTS (SELECT 1 FROM codex_call_stream keep WHERE keep.workspace_id = stream.workspace_id
                 AND keep.project_id = stream.project_id AND keep.run_id = stream.run_id
                 AND keep.id NOT IN (SELECT id FROM expiry_streams))
        );
        DELETE FROM codex_call_stream WHERE id IN (SELECT id FROM expiry_streams);
        DELETE FROM one_shot_call_conflict WHERE execution_id IN (SELECT id FROM expiry_invocations);
        DELETE FROM one_shot_execution WHERE id IN (SELECT id FROM expiry_invocations);
        DELETE FROM model_call_import
         WHERE (workspace_id, project_id, fingerprint) IN (SELECT workspace_id, project_id, fingerprint FROM expiry_calls)
           AND NOT EXISTS (SELECT 1 FROM model_call c WHERE c.workspace_id = model_call_import.workspace_id
                            AND c.project_id = model_call_import.project_id AND c.fingerprint = model_call_import.fingerprint)
           AND NOT EXISTS (SELECT 1 FROM codex_call_stream WHERE id = fingerprint)
           AND NOT EXISTS (SELECT 1 FROM one_shot_execution WHERE id = fingerprint);
        DELETE FROM model_call_import WHERE fingerprint IN (SELECT id FROM expiry_streams UNION SELECT id FROM expiry_invocations)
           AND NOT EXISTS (SELECT 1 FROM model_call c WHERE c.workspace_id = model_call_import.workspace_id
                            AND c.project_id = model_call_import.project_id AND c.fingerprint = model_call_import.fingerprint);
        """;

    private static readonly string ExpiryDelete = $"""
        INSERT INTO model_call_alias_seal
        SELECT a.workspace_id, a.project_id, a.response_alias, $aliasUntil
          FROM expiry_calls x JOIN model_call_alias a ON a.call_id = x.id
        UNION
        SELECT x.workspace_id, x.project_id, live.response_alias, $aliasUntil
          FROM expiry_calls x JOIN codex_live_call live ON live.call_id = x.id WHERE live.response_alias IS NOT NULL
        ON CONFLICT DO UPDATE SET expires_ms = MAX(expires_ms, excluded.expires_ms);
        UPDATE model_call SET shadowed_in_rollup = 1 WHERE id IN (
            SELECT live.historical_id FROM expiry_calls x JOIN codex_live_call live ON live.call_id = x.id
             WHERE live.historical_id IS NOT NULL
        );
        """ + DeleteCalls + $"""

        CREATE TEMP TABLE expiry_streams AS
            SELECT id FROM codex_call_stream
             WHERE observed_ms < $cutoff AND started_ms < $cutoff
               AND NOT EXISTS (SELECT 1 FROM codex_live_call WHERE stream_id = codex_call_stream.id)
             LIMIT $batch;
        CREATE TEMP TABLE expiry_invocations AS
            SELECT id FROM one_shot_execution
             WHERE finished_ms < $cutoff
               AND NOT EXISTS (SELECT 1 FROM one_shot_call_source WHERE execution_id = one_shot_execution.id)
             LIMIT $batch;
        INSERT INTO model_call_stream_seal
        SELECT stream.id, workspace_id, project_id, manifest_hash, through_sequence, $aliasUntil
          FROM expiry_streams expired CROSS JOIN codex_call_stream stream ON stream.id = expired.id
         WHERE through_sequence > 0
        ON CONFLICT DO UPDATE SET through_sequence = MAX(through_sequence, excluded.through_sequence),
            expires_ms = MAX(expires_ms, excluded.expires_ms);
        INSERT INTO model_call_daily_coverage
        SELECT workspace_id, project_id, finished_ms / {DayMs} * {DayMs}, 'invocation', granularity, COUNT(*)
          FROM expiry_invocations expired CROSS JOIN one_shot_execution execution ON execution.id = expired.id
         GROUP BY 1,2,3,4,5
        ON CONFLICT DO UPDATE SET facts = facts + excluded.facts;
        INSERT INTO model_call_daily_coverage
        SELECT workspace_id, project_id, MAX(observed_ms, started_ms) / {DayMs} * {DayMs}, 'codex-stream',
               CASE WHEN gap_from_ms IS NOT NULL OR rejected_frames > 0 OR quarantined > 0 THEN 'gap' ELSE state END,
               COUNT(*)
          FROM expiry_streams expired CROSS JOIN codex_call_stream stream ON stream.id = expired.id
         GROUP BY 1,2,3,4,5
        ON CONFLICT DO UPDATE SET facts = facts + excluded.facts;
        """ + DeleteSources + """
        DELETE FROM model_call_alias_seal WHERE expires_ms <= $now;
        DELETE FROM model_call_stream_seal WHERE expires_ms <= $now;
        DELETE FROM model_call_backfill WHERE (workspace_id, project_id, source, source_key) IN (
            SELECT workspace_id, project_id, source, source_key FROM model_call_backfill WHERE at_ms < $cutoff LIMIT $batch
        );
        SELECT changes() + (SELECT COUNT(*) FROM expiry_calls) + (SELECT COUNT(*) FROM expiry_streams)
                         + (SELECT COUNT(*) FROM expiry_invocations);
        DROP TABLE expiry_calls;
        DROP TABLE expiry_streams;
        DROP TABLE expiry_invocations;
        """;
}
