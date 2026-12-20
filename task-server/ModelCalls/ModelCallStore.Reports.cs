using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal sealed partial class ModelCallStore
{
    private static readonly string[] ReportDimensions = ["cardClass", "step", "host", "model", "level", "cause", "kind"];

    internal async Task<ModelCallReportPolicy> ReadReportPolicyAsync(ProjectDto project, CancellationToken ct)
    {
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            return await ReadReportPolicyAsync(project, connection, null, ct);
        }
        finally { readers.Release(); }
    }

    private async Task<ModelCallReportPolicy> ReadReportPolicyAsync(ProjectDto project, SqliteConnection? connection,
        SqliteTransaction? transaction, CancellationToken ct)
    {
        long erased = 0;
        if (connection is not null)
        {
            await using var command = Command(connection, transaction, """
                SELECT before_ms FROM model_call_project_erasure WHERE workspace_id = $workspace AND project_id = $project;
                """, ("$workspace", project.WorkspaceId), ("$project", project.ProjectId));
            erased = (long?)await command.ExecuteScalarAsync(ct) ?? 0;
        }
        return new(project.WorkspaceId, erased, options.Value.ModelCallDetailRetentionDays);
    }

    internal async Task<ModelCallReportQuery> QueryReportAsync(ProjectDto project, long from, long until,
        string? snapshot, TaskServerStore tasks, CancellationToken ct)
    {
        await readers.WaitAsync(ct);
        try
        {
            await using var connection = await OpenReadAsync(ct);
            using var interrupt = connection?.Handle is { } handle
                ? ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(handle)) : default;
            using var transaction = connection?.BeginTransaction(deferred: true);
            var policy = await ReadReportPolicyAsync(project, connection, transaction, ct);
            var scope = new ExplorerScope { Snapshot = snapshot };
            if (connection is null || transaction is null)
                return new(project.ProjectId, policy,
                    new(EmptyTotals with { WorkCalls = null }, [], null, [], null, Explorer: EmptyExplorer(scope, from, until)),
                    new(ReportDimensions.Select(dimension => new ModelCallReportBreakdown(dimension, [], null)).ToArray(),
                        [], [], [], 0, 0, 0, 0, 0, 0, 0, 0));

            var calls = ExplorerCalls(scope);
            SqliteCommand Read(string sql) => Command(connection, transaction, sql,
                ("$workspace", project.WorkspaceId), ("$project", project.ProjectId), ("$from", from),
                ("$until", until), ("$card", null), ("$run", null));
            var coverage = await ReadExplorerCoverageAsync(connection, transaction, project, scope, from, until,
                calls, Read, false, ct);
            var totals = await ReadWindowTotalsAsync(Read, calls, ct);
            var breakdowns = new List<ModelCallReportBreakdown>();
            var ranking = $"SUM({PriceNanos})";
            foreach (var dimension in ReportDimensions)
            {
                ct.ThrowIfCancellationRequested();
                var (groups, other) = await ReadGroupsAsync(Read, calls, ExplorerDimensions[dimension], ranking,
                    totals, GroupLimit, ct);
                breakdowns.Add(new(dimension, groups, other));
            }

            var (cards, _) = await ReadGroupsAsync(Read,
                $"{calls} AND c.card != '{SharedOneShotCard}' AND c.card NOT GLOB 'rpkg_*' AND ({PriceNanos}) IS NOT NULL", "c.card",
                ranking, totals, 10, ct);
            // Rank priced cards, then show all observed usage for each ranked card.
            var topCards = new List<ModelCallReportCard>();
            foreach (var card in cards)
            {
                var cardCalls = $"{calls} AND c.card = $topCard";
                SqliteCommand ReadCard(string sql)
                {
                    var command = Read(sql);
                    command.Parameters.AddWithValue("$topCard", card.Key);
                    return command;
                }

                var cardTotal = await ReadWindowTotalsAsync(ReadCard, cardCalls, ct);
                var (steps, _) = await ReadGroupsAsync(ReadCard, cardCalls, ExplorerDimensions["step"],
                    ranking, cardTotal, 3, ct);
                await using var oneShots = ReadCard($"SELECT COUNT(*) {ReportOneShots} AND card = $topCard;");
                topCards.Add(new(card.Key, cardTotal, steps, (long)(await oneShots.ExecuteScalarAsync(ct))!));
            }

            var sources = await ReadReportSourcesAsync(Read, ct);
            var rounds = await ReadReportRoundsAsync(Read, calls, project, tasks, ct);
            var receipts = await ReadOneShotCountsAsync(Read, ct);
            var shotCards = new List<ModelCallReportOneShotCard>();
            await using (var breakdown = Read($"""
                SELECT card, COUNT(*) {ReportOneShots} AND card IS NOT NULL
                GROUP BY card ORDER BY 2 DESC, card LIMIT {GroupLimit};
                """))
            await using (var row = await breakdown.ExecuteReaderAsync(ct))
                while (await row.ReadAsync(ct))
                    shotCards.Add(new(row.GetString(0), row.GetInt64(1)));
            await using var extras = Read($"""
                SELECT COALESCE(SUM(r.reasoning), 0),
                       COALESCE(SUM(json_extract(r.pricing_facts, '$.CacheWrite.Tokens')), 0),
                       COUNT(r.reasoning), COUNT(json_extract(r.pricing_facts, '$.CacheWrite.Tokens')),
                       (SELECT COUNT(*) {ReportOneShots}),
                       (SELECT COUNT(DISTINCT card) {ReportOneShots}),
                       (SELECT COUNT(*) {ReportOneShots} AND card IS NULL),
                       (SELECT COUNT(*) FROM coverage_receipt
                         WHERE workspace_id = $workspace AND project_id = $project AND until_ms > $from AND from_ms < $until),
                       COUNT(DISTINCT CASE WHEN json_extract({Provenance}, '$.Trigger.Cause') = 'TechnicalRetry'
                                           THEN (c.card || ':' || c.run) END)
                {calls};
                """);
            await using var values = await extras.ExecuteReaderAsync(ct);
            await values.ReadAsync(ct);
            return new(project.ProjectId, policy, new(totals, [], null, [], null, OneShotCoverage: receipts, Explorer: coverage),
                new(breakdowns, topCards, sources, rounds, values.GetInt64(8), values.GetInt64(4), values.GetInt64(5),
                    values.GetInt64(7), values.GetInt64(0), values.GetInt64(1), values.GetInt64(2), values.GetInt64(3),
                    shotCards, values.GetInt64(6)));
        }
        finally { readers.Release(); }
    }

    private const string ReportOneShots = """
        FROM one_shot_execution
        WHERE workspace_id = $workspace AND project_id = $project AND finished_ms >= $from AND finished_ms < $until
        """;

    private static async Task<List<ModelCallReportSource>> ReadReportSourcesAsync(
        Func<string, SqliteCommand> read, CancellationToken ct)
    {
        await using var command = read("""
            SELECT host_id, COUNT(*), COUNT(CASE WHEN state = 'open' AND observed_ms < $until THEN 1 END),
                   COUNT(CASE WHEN (gap_from_ms < $until AND COALESCE(gap_until_ms, $until) > $from)
                                   OR state = 'interrupted' THEN 1 END),
                   SUM(rejected_frames), SUM(quarantined), MAX(last_source_ms), MAX(received_ms),
                   MAX(CASE WHEN state = 'open' THEN MAX(0, $until - MAX(observed_ms, started_ms)) ELSE 0 END)
              FROM codex_call_stream
             WHERE workspace_id = $workspace AND project_id = $project AND started_ms < $until
               AND (observed_ms >= $from OR state = 'open' OR COALESCE(gap_until_ms, gap_from_ms) >= $from)
             GROUP BY host_id ORDER BY host_id;
            """);
        var sources = new List<ModelCallReportSource>();
        await using var row = await command.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
            sources.Add(new(row.GetString(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3),
                row.GetInt64(4), row.GetInt64(5), Long(row, 6), row.GetInt64(7), row.GetInt64(8)));
        return sources;
    }

    private static async Task<IReadOnlyList<ModelCallReportRound>> ReadReportRoundsAsync(
        Func<string, SqliteCommand> read, string calls, ProjectDto project, TaskServerStore tasks, CancellationToken ct)
    {
        var trigger = $"CASE WHEN json_extract({Provenance}, '$.Trigger.Cause') = 'TechnicalRetry' " +
                      $"THEN json_extract({Provenance}, '$.ParentTrigger') ELSE json_extract({Provenance}, '$.Trigger') END";
        var decision = $"json_extract({trigger}, '$.DecisionId')";
        var round = $"json_extract({trigger}, '$.Round')";
        await using var command = read($"""
            SELECT CASE WHEN MIN({trigger}) = MAX({trigger}) THEN MIN({trigger}) END, {Totals}
            {calls}
            AND json_extract({trigger}, '$.Cause') IN ('BlockingFinding', 'Concern')
            AND {decision} IS NOT NULL AND {round} > 0
            GROUP BY c.task_id, {decision}, {round} ORDER BY c.task_id, {decision}, {round};
            """);
        var evidence = new List<(ModelCallTrigger? Trigger, ModelCallTotals Usage)>();
        await using (var row = await command.ExecuteReaderAsync(ct))
            while (await row.ReadAsync(ct))
                evidence.Add((String(row, 0) is { } triggerJson
                    ? System.Text.Json.JsonSerializer.Deserialize<ModelCallTrigger>(triggerJson) : null, ReadTotals(row, 1)));

        var buckets = new Dictionary<(string Aspect, string Attribution), (long Rounds, ModelCallTotals Totals)>();
        var discoveries = new Dictionary<string, IReadOnlyList<ReviewModelCallDiscovery>>(StringComparer.Ordinal);
        foreach (var (cause, usage) in evidence)
        {
            var finding = cause?.ChargedFindingId;
            var attribution = finding is not null ? "primary" : cause?.SharedFindingCost == true ? "shared" : "unattributed";
            var aspect = "unknown";
            if (finding is not null && cause?.ReviewAttemptId is { } attemptId)
            {
                if (!discoveries.TryGetValue(attemptId, out var findings))
                {
                    var settlement = await tasks.ReadReviewModelCallSettlementAsync(project.ProjectId, attemptId, ct);
                    discoveries.Add(attemptId, findings = settlement?.Discoveries ?? []);
                }
                var matched = findings.Where(item => item.FindingId == finding).Select(item => item.Aspect)
                    .Distinct(StringComparer.Ordinal).Take(2).ToArray();
                if (matched is [var observed]) aspect = observed;
            }
            var key = (aspect, attribution);
            var prior = buckets.GetValueOrDefault(key, (0, EmptyTotals));
            buckets[key] = (prior.Item1 + 1, ModelCallTotals.Add(prior.Item2, usage));
        }
        return buckets.OrderBy(item => item.Key.Aspect, StringComparer.Ordinal)
            .ThenBy(item => item.Key.Attribution, StringComparer.Ordinal)
            .Select(item => new ModelCallReportRound(item.Key.Aspect, item.Key.Attribution,
                item.Value.Rounds, item.Value.Totals)).ToArray();
    }
}
