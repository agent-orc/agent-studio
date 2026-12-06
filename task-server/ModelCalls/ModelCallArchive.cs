using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    private static async Task<long> ReadFoldedBeforeAsync(SqliteConnection connection, SqliteTransaction transaction,
        CancellationToken ct)
    {
        await using var read = Command(connection, transaction, $"""
            SELECT MIN(before_ms, COALESCE((SELECT happened_at_ms / {DayMs} * {DayMs}
                       FROM model_call ORDER BY happened_at_ms, id LIMIT 1), before_ms),
                   COALESCE((SELECT finished_ms / {DayMs} * {DayMs}
                       FROM one_shot_execution ORDER BY finished_ms, id LIMIT 1), before_ms),
                   COALESCE((SELECT MIN(MAX(observed_ms, started_ms)) / {DayMs} * {DayMs}
                       FROM codex_call_stream WHERE observed_ms < before_ms AND started_ms < before_ms), before_ms))
            FROM model_call_seal WHERE singleton = 1;
            """);
        return (long)(await read.ExecuteScalarAsync(ct))!;
    }

    internal async Task<ModelCallArchive> ReadArchiveAsync(ProjectDto project, long day, CancellationToken ct)
    {
        ValidateDay(day);
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return new(null, [], [], []);
            using var transaction = connection.BeginTransaction(deferred: true);
            var folded = await ReadFoldedBeforeAsync(connection, transaction, ct);
            if (day >= folded) return new(folded, [], [], []);

            SqliteCommand Read(string sql) => Command(connection, transaction, sql,
                ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$day", day));

            var buckets = new List<ModelCallDailyRollup>();
            await using (var read = Read("""
                SELECT card_class, host_role, model, level, step, cause, kind, coverage,
                       responses, known_tokens, missing_usage, priced_responses, unpriced_tokens, usd_nanos
                FROM model_call_daily
                WHERE workspace_id = $workspace AND project_id = $project AND day_ms = $day
                ORDER BY card_class, host_role, model, level, step, cause, kind, coverage;
                """))
            await using (var row = await read.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                    buckets.Add(new(new(day, row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                            row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7)),
                        new(row.GetInt64(8), row.GetInt64(9), row.GetInt64(10), row.GetInt64(11), row.GetInt64(12),
                            row.GetInt64(11) == 0 ? null : Usd(row, 13))));

            var repairs = new List<ModelCallRollupPriceAudit>();
            await using (var read = Read("""
                SELECT repair_id, bucket_hash, catalog_revision, previous_priced, previous_unpriced_tokens,
                       previous_usd_nanos, priced, unpriced_tokens, usd_nanos
                FROM model_call_rollup_repair WHERE workspace_id = $workspace AND project_id = $project AND day_ms = $day
                ORDER BY revision;
                """))
            await using (var row = await read.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                    repairs.Add(new(day, row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3),
                        row.GetInt64(4), row.GetInt64(5), row.GetInt64(6), row.GetInt64(7), row.GetInt64(8)));

            var coverage = new List<ModelCallDailyCoverage>();
            await using (var read = Read("""
                SELECT family, granularity, facts FROM model_call_daily_coverage
                WHERE workspace_id = $workspace AND project_id = $project AND day_ms = $day ORDER BY family, granularity;
                """))
            await using (var row = await read.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                    coverage.Add(new(row.GetString(0), row.GetString(1), row.GetInt64(2)));

            return new(folded, buckets, repairs, coverage);
        }
        finally { readers.Release(); }
    }

    internal async Task<ModelCallRollupTotals?> ReadArchivedCardAsync(ProjectDto project, string taskId, CancellationToken ct)
    {
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return null;
            await using var read = Command(connection, null, """
                SELECT responses, known_tokens, missing_usage, priced_responses, unpriced_tokens, usd_nanos
                FROM model_call_card_lifecycle
                WHERE workspace_id = $workspace AND project_id = $project AND task_id = $task;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$task", taskId));
            await using var row = await read.ExecuteReaderAsync(ct);
            return await row.ReadAsync(ct) ? new(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2),
                row.GetInt64(3), row.GetInt64(4), row.GetInt64(3) == 0 ? null : Usd(row, 5)) : null;
        }
        finally { readers.Release(); }
    }

    internal async Task<ModelCallRollupPriceAudit> RepairArchivePriceAsync(
        ProjectDto project, ModelCallRollupPriceRepair repair, CancellationToken ct)
    {
        var bucket = repair.Bucket ?? throw new ArgumentException("Supply an archive bucket.");
        ValidateDay(bucket.DayMs);
        if (!IsHash(repair.RepairId) || !Matches(repair.CatalogRevision, "[A-Za-z0-9._:-]+")
            || new[] { repair.ExpectedPricedResponses, repair.ExpectedUnpricedTokens, repair.ExpectedUsdNanos,
                repair.PricedResponses, repair.UnpricedTokens, repair.UsdNanos }.Any(n => n < 0))
            throw new ArgumentException("Supply a repair fingerprint, catalog revision and nonnegative price totals.");

        var audit = new ModelCallRollupPriceAudit(bucket.DayMs, repair.RepairId, Digest(bucket), repair.CatalogRevision,
            repair.ExpectedPricedResponses, repair.ExpectedUnpricedTokens, repair.ExpectedUsdNanos,
            repair.PricedResponses, repair.UnpricedTokens, repair.UsdNanos);
        var hash = Digest(audit);

        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            if (bucket.DayMs >= await ReadFoldedBeforeAsync(connection, transaction, ct))
                throw Conflict("The selected day has not finished folding into the archive.");

            SqliteCommand Write(string sql, params (string, object?)[] extra) => Command(connection, transaction, sql,
                [("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$day", bucket.DayMs), .. extra]);

            await using (var existing = Write("""
                SELECT repair_hash FROM model_call_rollup_repair
                WHERE workspace_id = $workspace AND project_id = $project AND day_ms = $day AND repair_id = $repair;
                """, ("$repair", audit.RepairId)))
            {
                if (await existing.ExecuteScalarAsync(ct) is string saved)
                    return saved == hash ? audit : throw Conflict("The rollup repair fingerprint has different evidence.");
            }

            await using (var update = Write("""
                UPDATE model_call_daily SET priced_responses = $priced, unpriced_tokens = $unpriced, usd_nanos = $usd
                WHERE workspace_id = $workspace AND project_id = $project AND day_ms = $day
                  AND card_class = $cardClass AND host_role = $role AND model = $model AND level = $level
                  AND step = $step AND cause = $cause AND kind = $kind AND coverage = $coverage
                  AND priced_responses = $oldPriced AND unpriced_tokens = $oldUnpriced AND usd_nanos = $oldUsd
                  AND responses >= $priced AND known_tokens >= $unpriced
                  AND ($priced > 0 OR $usd = 0) AND ($priced < responses OR $unpriced = 0);
                """, ("$cardClass", bucket.CardClass), ("$role", bucket.HostRole), ("$model", bucket.Model),
                ("$level", bucket.Level), ("$step", bucket.Step), ("$cause", bucket.Cause), ("$kind", bucket.Kind),
                ("$coverage", bucket.Coverage), ("$priced", audit.PricedResponses), ("$unpriced", audit.UnpricedTokens),
                ("$usd", audit.UsdNanos), ("$oldPriced", audit.PreviousPricedResponses),
                ("$oldUnpriced", audit.PreviousUnpricedTokens), ("$oldUsd", audit.PreviousUsdNanos)))
            {
                if (await update.ExecuteNonQueryAsync(ct) != 1)
                    throw Conflict("The archive bucket or expected price totals no longer match.");
            }

            await using var append = Write("""
                INSERT INTO model_call_rollup_repair(workspace_id, project_id, day_ms, repair_id, bucket_hash,
                      catalog_revision, previous_priced, previous_unpriced_tokens, previous_usd_nanos,
                      priced, unpriced_tokens, usd_nanos, repair_hash)
                VALUES ($workspace, $project, $day, $id, $bucket, $catalog, $oldPriced, $oldUnpriced, $oldUsd,
                       $priced, $unpriced, $usd, $hash);
                """, ("$id", audit.RepairId), ("$bucket", audit.BucketHash), ("$catalog", audit.CatalogRevision),
                ("$oldPriced", audit.PreviousPricedResponses), ("$oldUnpriced", audit.PreviousUnpricedTokens),
                ("$oldUsd", audit.PreviousUsdNanos), ("$priced", audit.PricedResponses), ("$unpriced", audit.UnpricedTokens),
                ("$usd", audit.UsdNanos), ("$hash", hash));
            await append.ExecuteNonQueryAsync(ct);
            transaction.Commit();
            return audit;
        }
        finally { writer.Release(); }
    }

    private static void ValidateDay(long day)
    {
        if (day < 0 || day > MaxUtcMs || day % DayMs != 0)
            throw new ArgumentException("An exact UTC day boundary is required.");
    }
}
