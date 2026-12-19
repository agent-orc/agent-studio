using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    private static readonly string[] BackfillSources =
        ["bus", "card", TeamMemberDataNames.LegacyKind, "team-member", "one-shot", "chat", "review", "selection", "session", "pipeline", "legacy-report"];

    internal async Task<ModelCallBackfillAck> StageBackfillAsync(
        ProjectDto project, ModelCallBackfillBatch batch, CancellationToken ct)
    {
        if (batch.Facts is not { Count: > 0 and <= 1_000 })
            throw new ArgumentException("Supply 1 to 1,000 backfill facts.");
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var fact in batch.Facts)
        {
            if (fact is null || !BackfillSources.Contains(fact.Source) || !IsHash(fact.SourceKey)
                || fact.AtMs < 0 || fact.AtMs > now || (fact.Model is not null && !Matches(fact.Model, "[a-z0-9][a-z0-9._-]*"))
                || (fact.PartitionKey is not null && !IsHash(fact.PartitionKey))
                || fact.Unit is not ("run" or "turn" or "session" or "receipt" or "response" or "aspect" or "selection" or "process-span" or "report")
                || fact.Evidence is not ("unlinked" or "covering" or "complete" or "partial" or "disjoint" or "routing" or "comparison")
                || (fact.Evidence is "covering" or "complete" or "partial" or "disjoint" && fact.PartitionKey is null)
                || (fact.Evidence is "complete" or "partial" && (fact.Source, fact.Unit) is not ("session", "response"))
                || (fact.Evidence is "covering" or "disjoint" && fact.Unit is "response" or "selection" or "process-span" or "report")
                || (fact.Source == "legacy-report") != (fact.Evidence == "comparison" && fact.Unit == "report")
                || (fact.Source == "selection") != (fact.Evidence == "routing" && fact.Unit == "selection")
                || (fact.Unit is "selection" or "process-span"
                    && (fact.Fresh ?? fact.Cached ?? fact.CacheWrite ?? fact.Output ?? fact.ReportedTotal) is not null)
                || new[] { fact.Fresh, fact.Cached, fact.CacheWrite, fact.Output, fact.ReportedTotal }.Any(n => n is < 0 or > 100_000_000_000))
                throw new ArgumentException("A backfill fact contains an invalid source, usage counter or join claim.");
        }

        await writer.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            using var transaction = connection.BeginTransaction();
            var cutoff = await ReadSealedBeforeAsync(connection, transaction, ct, project);
            await using var upsert = Command(connection, transaction, """
                INSERT INTO model_call_backfill VALUES
                ($workspace, $project, $source, $key, $at, $model, $partition, $evidence, $unit, $fresh, $cached, $write, $output, $total, $hash)
                ON CONFLICT(workspace_id, project_id, source, source_key) DO NOTHING;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId));
            await using var read = Command(connection, transaction, """
                SELECT payload_hash FROM model_call_backfill
                WHERE workspace_id = $workspace AND project_id = $project AND source = $source AND source_key = $key;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId));
            foreach (var name in new[] { "$source", "$key", "$at", "$model", "$partition", "$evidence", "$unit",
                         "$fresh", "$cached", "$write", "$output", "$total", "$hash" })
                upsert.Parameters.AddWithValue(name, DBNull.Value);
            read.Parameters.AddWithValue("$source", DBNull.Value);
            read.Parameters.AddWithValue("$key", DBNull.Value);
            upsert.Prepare();
            read.Prepare();

            int inserted = 0, replayed = 0, expired = 0;
            foreach (var supplied in batch.Facts)
            {
                ct.ThrowIfCancellationRequested();
                var fact = supplied with { Source = TeamMemberDataNames.CurrentToken(supplied.Source) };
                if (fact.AtMs < cutoff)
                {
                    expired++;
                    continue;
                }
                // Payload hashes recorded before AGT-4986 cover the earlier source name.
                var hash = Digest(fact with { Source = TeamMemberDataNames.LegacyToken(fact.Source) });
                Set("$source", fact.Source);
                Set("$key", fact.SourceKey);
                Set("$at", fact.AtMs);
                Set("$model", fact.Model);
                Set("$partition", fact.PartitionKey);
                Set("$evidence", fact.Evidence);
                Set("$unit", fact.Unit);
                Set("$fresh", fact.Fresh);
                Set("$cached", fact.Cached);
                Set("$write", fact.CacheWrite);
                Set("$output", fact.Output);
                Set("$total", fact.ReportedTotal);
                Set("$hash", hash);
                if (await upsert.ExecuteNonQueryAsync(ct) == 1)
                {
                    inserted++;
                    continue;
                }
                read.Parameters["$source"].Value = fact.Source;
                read.Parameters["$key"].Value = fact.SourceKey;
                if (await read.ExecuteScalarAsync(ct) is not string saved || saved != hash)
                    throw Conflict("A source key identifies different backfill evidence.");
                replayed++;
            }
            transaction.Commit();
            return new(inserted, replayed, expired);

            void Set(string name, object? value) => upsert.Parameters[name].Value = value ?? DBNull.Value;
        }
        finally { writer.Release(); }
    }

    internal async Task<ModelCallBackfillAudit> AuditBackfillAsync(ProjectDto project, long from, long until, CancellationToken ct)
    {
        ValidateWindow(from, until, null, null, null);
        await readers.WaitAsync(ct);
        try
        {
            var sources = BackfillSources.ToDictionary(source => source,
                source => new ModelCallAuditSource(source, 0, null, null, 0, 0, 0, null, null, null, null, null, 0));
            var partitions = new List<ModelCallAuditPartition>();
            var gaps = new List<ModelCallPriceGap>();
            await using var connection = await OpenReadAsync(ct);
            if (connection is null) return new(from, until, 0, sources.Values.ToArray(), partitions, gaps);
            using var transaction = connection.BeginTransaction(deferred: true);
            SqliteCommand Read(string sql) => Command(connection, transaction, sql,
                ("$workspace", project.WorkspaceId), ("$project", project.ProjectId),
                ("$from", from), ("$until", until), ("$card", null), ("$run", null));

            await using (var command = Read($"""
                SELECT source, COUNT(*), MIN(at_ms), MAX(at_ms), COUNT(*) - COUNT(partition_key), COUNT(*) - COUNT(model),
                       SUM(CASE WHEN unit NOT IN ('selection', 'process-span') AND
                           (fresh IS NULL OR cached IS NULL OR cache_write IS NULL OR output IS NULL) THEN 1 ELSE 0 END),
                       SUM(fresh), SUM(cached), SUM(cache_write), SUM(output), SUM(reported_total), COUNT(DISTINCT at_ms / {DayMs})
                {AuditWindow}
                GROUP BY source ORDER BY source;
                """))
            await using (var row = await command.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                    sources[row.GetString(0)] = new(row.GetString(0), row.GetInt64(1), Long(row, 2), Long(row, 3),
                        row.GetInt64(4), row.GetInt64(5), row.GetInt64(6), Long(row, 7), Long(row, 8), Long(row, 9), Long(row, 10), Long(row, 11), row.GetInt64(12));

            await using (var command = Read(PartitionAudit))
            await using (var row = await command.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                    partitions.Add(new(row.GetString(0), row.GetInt64(1), Long(row, 2), Long(row, 3), Long(row, 4), Long(row, 5)));

            await using (var command = Read($"""
                SELECT r.model, {PriceStatus}, COUNT(*), COALESCE(SUM({KnownTokens}), 0), SUM({PriceNanos})
                {ScopedCalls} {WindowFilter}
                GROUP BY r.model, {PriceStatus} ORDER BY r.model, {PriceStatus};
                """))
            await using (var row = await command.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                    gaps.Add(new(String(row, 0), row.GetString(1), row.GetInt64(2), row.GetInt64(3), Usd(row, 4)));

            return new(from, until, await ReadSealedBeforeAsync(connection, transaction, ct, project),
                sources.Values.ToArray(), partitions, gaps);
        }
        finally { readers.Release(); }
    }

    private const string AuditWindow = """
        FROM model_call_backfill
        WHERE workspace_id = $workspace AND project_id = $project AND at_ms >= $from AND at_ms < $until
        """;

    // One covering receipt and one exact response ownership claim per response are required.
    // Unknown or negative components keep the whole receipt outside the additive residual.
    private const string PartitionAudit = $"""
        WITH candidates AS (
            SELECT DISTINCT partition_key {AuditWindow}
              AND partition_key IS NOT NULL AND evidence IN ('covering', 'disjoint', 'complete', 'partial')
        ), parts AS (
            SELECT facts.partition_key,
                   SUM(at_ms < $from OR at_ms >= $until) AS outside_window,
                   COUNT(CASE WHEN evidence = 'covering' THEN 1 END) AS covering,
                   COUNT(CASE WHEN evidence = 'disjoint' THEN 1 END) AS disjoint,
                   COUNT(CASE WHEN evidence = 'complete' THEN 1 END) AS complete,
                   COUNT(CASE WHEN evidence = 'partial' THEN 1 END) AS partial,
                   SUM(CASE WHEN model IS NULL OR fresh IS NULL OR cached IS NULL OR cache_write IS NULL OR output IS NULL
                            THEN 1 ELSE 0 END) AS incomplete,
                   COUNT(DISTINCT model) AS models,
                   SUM(CASE WHEN evidence IN ('covering', 'disjoint') THEN fresh ELSE -fresh END) AS fresh,
                   SUM(CASE WHEN evidence IN ('covering', 'disjoint') THEN cached ELSE -cached END) AS cached,
                   SUM(CASE WHEN evidence IN ('covering', 'disjoint') THEN cache_write ELSE -cache_write END) AS cache_write,
                   SUM(CASE WHEN evidence IN ('covering', 'disjoint') THEN output ELSE -output END) AS output
            FROM candidates
            JOIN model_call_backfill facts ON facts.workspace_id = $workspace AND facts.project_id = $project
              AND facts.partition_key = candidates.partition_key
            WHERE evidence IN ('covering', 'disjoint', 'complete', 'partial')
            GROUP BY facts.partition_key
        ), audit AS (
            SELECT *, CASE
                WHEN outside_window != 0 THEN 'window-crosses-partition'
                WHEN incomplete != 0 OR models != 1 THEN 'unknown-components-or-model'
                WHEN covering = 0 AND disjoint = 1 AND complete + partial = 0 THEN 'disjoint-unpriced'
                WHEN covering != 1 OR disjoint != 0 OR complete + partial = 0 OR (complete > 0 AND partial > 0)
                    THEN 'unresolved-overlap'
                WHEN MIN(fresh, cached, cache_write, output) < 0 THEN 'counter-mismatch'
                WHEN complete > 0 AND MAX(fresh, cached, cache_write, output) = 0 THEN 'complete-match'
                WHEN complete > 0 THEN 'counter-mismatch'
                ELSE 'partial-residual-unpriced' END AS comparison
            FROM parts
        )
        SELECT comparison, COUNT(*),
               SUM(CASE WHEN comparison IN ('partial-residual-unpriced', 'disjoint-unpriced') THEN fresh END),
               SUM(CASE WHEN comparison IN ('partial-residual-unpriced', 'disjoint-unpriced') THEN cached END),
               SUM(CASE WHEN comparison IN ('partial-residual-unpriced', 'disjoint-unpriced') THEN cache_write END),
               SUM(CASE WHEN comparison IN ('partial-residual-unpriced', 'disjoint-unpriced') THEN output END)
        FROM audit GROUP BY comparison ORDER BY comparison;
        """;
}
